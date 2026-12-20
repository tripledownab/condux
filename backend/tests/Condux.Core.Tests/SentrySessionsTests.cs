using System.Text;
using Condux.Core.Ingest;
using Condux.Core.Sessions;
using Xunit;

namespace Condux.Core.Tests;

/// <summary>
/// Release-health items read from a Sentry envelope (ADR-0056): what each update adds, by Sentry relay's
/// counting rules, and how the envelope reader finds them beside an event. The single-session shape is
/// sentry-android's (an init update at launch, a crashed one with the crash), the aggregate shape a server
/// SDK's.
/// </summary>
public class SentrySessionsTests
{
    private const string Salt = "0123456789abcdef0123456789abcdef";
    private const string Release = "com.example.shop@1.6.1+365";

    private static SessionItem Session(string json) => new(SessionItem.Session, Encoding.UTF8.GetBytes(json));

    private static string Update(string status, bool init = false, int errors = 0, string did = "\"5a8f0b67-1b3c-4a53-9d40-3b33d6f2b0aa\"") =>
        $$$"""{"sid":"0f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e","did":{{{did}}},"init":{{{(init ? "true" : "false")}}},"started":"2026-12-09T13:17:10.123Z","timestamp":"2026-12-09T13:17:16.298Z","status":"{{{status}}}","errors":{{{errors}}},"attrs":{"release":"{{{Release}}}","environment":"development"}}""";

    private static string? UpdateIdOf(string json) => Assert.Single(SentrySessions.ToTallies([Session(json)], Salt)).UpdateId;

    // The consumer skips an update it has seen by this id, so an exact repeat must match and every field
    // that tells one update from another must change it; a crashed update sent again from sentry-android's
    // cache is byte for byte the first.
    [Fact]
    public void An_exact_repeat_of_an_update_has_its_id_and_any_other_update_does_not()
    {
        var crashed = Update("crashed", errors: 1).Replace("\"status\"", "\"seq\":1796907161641,\"status\"");
        var id = UpdateIdOf(crashed);

        Assert.NotNull(id);
        Assert.True(Guid.TryParse(id, out _));
        Assert.Equal(id, UpdateIdOf(crashed));
        Assert.Equal(id, UpdateIdOf(crashed.Replace("\"did\":", "\"user_agent\":\"x\",\"did\":")));
        Assert.NotEqual(id, UpdateIdOf(crashed.Replace("1796907161641", "1796907161642")));
        Assert.NotEqual(id, UpdateIdOf(crashed.Replace("13:17:16.298Z", "13:17:17.298Z")));
        Assert.NotEqual(id, UpdateIdOf(crashed.Replace("\"crashed\"", "\"abnormal\"")));
        Assert.NotEqual(id, UpdateIdOf(crashed.Replace("\"errors\":1", "\"errors\":2")));
        Assert.NotEqual(id, UpdateIdOf(crashed.Replace("\"init\":false", "\"init\":true")));
        Assert.NotEqual(id, UpdateIdOf(crashed.Replace("0f4d3b2c-", "1f4d3b2c-")));
    }

    // With no session id the relay cannot tell one update from another, so nothing may be skipped.
    [Fact]
    public void An_update_without_a_session_id_and_an_aggregate_carry_no_update_id()
    {
        Assert.Null(UpdateIdOf(Update("ok", init: true).Replace("\"sid\":\"0f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e\",", "")));
        var aggregate = new SessionItem(SessionItem.Sessions, Encoding.UTF8.GetBytes(
            $$$"""{"attrs":{"release":"{{{Release}}}"},"aggregates":[{"started":"2026-12-09T13:17:00Z","exited":2}]}"""));
        Assert.Null(Assert.Single(SentrySessions.ToTallies([aggregate], Salt)).UpdateId);
    }

    [Fact]
    public void A_launch_counts_one_started_session_and_its_user()
    {
        var tally = Assert.Single(SentrySessions.ToTallies([Session(Update("ok", init: true))], Salt));

        Assert.Equal(Release, tally.Release);
        Assert.Equal("development", tally.Environment);
        Assert.Equal(DateTimeOffset.Parse("2026-12-09T13:17:10.123Z").ToUnixTimeMilliseconds(), tally.StartedUnixMs);
        Assert.Equal((1, 0, 0, 0), (tally.Started, tally.Crashed, tally.Abnormal, tally.Unhandled));
        Assert.Equal("", tally.ErroredSessionId);
        Assert.Equal(32, tally.UserKey.Length);
        Assert.DoesNotContain("5a8f0b67", tally.UserKey);
        Assert.False(tally.UserCrashed);
    }

    [Fact]
    public void A_later_update_is_not_counted_as_another_session()
    {
        var tally = Assert.Single(SentrySessions.ToTallies([Session(Update("exited"))], Salt));

        Assert.Equal(0, tally.Started);
        Assert.Equal("", tally.ErroredSessionId);
    }

    [Fact]
    public void A_crash_counts_crashed_errored_and_a_crashed_user()
    {
        var tally = Assert.Single(SentrySessions.ToTallies([Session(Update("crashed", errors: 1))], Salt));

        Assert.Equal(1, tally.Crashed);
        Assert.Equal("0f4d3b2c8c2a4a77a6f10d2d1c3b4a5e", tally.ErroredSessionId);
        Assert.True(tally.UserCrashed);
    }

    [Theory]
    [InlineData("abnormal", 0, 1, 0)]
    [InlineData("unhandled", 0, 0, 1)]
    [InlineData("errored", 0, 0, 0)]
    [InlineData("something-new", 0, 0, 0)]
    public void Every_status_but_ok_and_exited_is_an_error(string status, int crashed, int abnormal, int unhandled)
    {
        var tally = Assert.Single(SentrySessions.ToTallies([Session(Update(status))], Salt));

        Assert.Equal((crashed, abnormal, unhandled), (tally.Crashed, tally.Abnormal, tally.Unhandled));
        Assert.NotEqual("", tally.ErroredSessionId);
    }

    [Fact]
    public void An_ok_session_with_errors_is_errored()
    {
        var tally = Assert.Single(SentrySessions.ToTallies([Session(Update("ok", errors: 2))], Salt));

        Assert.NotEqual("", tally.ErroredSessionId);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"00000000-0000-0000-0000-000000000000\"")]
    public void A_missing_or_nil_distinct_id_names_no_user(string did)
    {
        var tally = Assert.Single(SentrySessions.ToTallies([Session(Update("ok", init: true, did: did))], Salt));

        Assert.Equal("", tally.UserKey);
    }

    // A field of the wrong kind refuses the whole update, as relay's typed parse does, rather than reading as
    // its default.
    [Theory]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","attrs":{}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","attrs":{"release":"latest"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","attrs":{"release":"a/b"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","attrs":{"release":"   "}}""")]
    [InlineData("""{"attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"yesterday","attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"2026","attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"12/09/2026 13:17:10","attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","errors":"lots","attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","errors":-3,"attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","errors":1.5,"attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","status":5,"attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","init":"true","attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","sid":"nope","attrs":{"release":"1.0"}}""")]
    [InlineData("""{"started":"2026-12-09T13:17:10Z","attrs":"1.0"}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""not json""")]
    public void An_update_Sentry_would_refuse_adds_nothing(string json)
    {
        Assert.Empty(SentrySessions.ToTallies([Session(json)], Salt));
    }

    [Fact]
    public void A_release_is_measured_in_bytes()
    {
        var fits = new string('a', 200);
        var tooLong = new string('é', 101);

        Assert.Single(SentrySessions.ToTallies([Session(Update("ok").Replace(Release, fits))], Salt));
        Assert.Empty(SentrySessions.ToTallies([Session(Update("ok").Replace(Release, tooLong))], Salt));
    }

    [Theory]
    [InlineData("\"exited\":\"10\"")]
    [InlineData("\"exited\":-1")]
    [InlineData("\"exited\":2.5")]
    [InlineData("\"exited\":4294967296")]
    [InlineData("\"exited\":2147483647,\"errored\":2147483647")]
    public void A_bucket_with_a_count_relay_would_refuse_or_that_overflows_adds_nothing(string counts)
    {
        var json = "{\"aggregates\":[{\"started\":\"2026-12-09T13:00:00Z\"," + counts + "},"
            + "{\"started\":\"2026-12-09T13:01:00Z\",\"exited\":1}],\"attrs\":{\"release\":\"api@2.0\"}}";

        var tally = Assert.Single(SentrySessions.ToTallies([new SessionItem(SessionItem.Sessions, Encoding.UTF8.GetBytes(json))], Salt));
        Assert.Equal(1, tally.Started);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("..")]
    [InlineData("a\\\\b")]
    [InlineData("a/b")]
    public void An_environment_Sentry_would_drop_is_dropped_and_the_session_kept(string environment)
    {
        var json = Update("ok", init: true).Replace("\"development\"", "\"" + environment + "\"");

        var tally = Assert.Single(SentrySessions.ToTallies([Session(json)], Salt));

        Assert.Equal("", tally.Environment);
    }

    // Each tally repeats its release, so the per-envelope cap is what keeps the published message under the
    // broker's 1 MB default whatever the body held: here every release at its longest and fully escaped.
    [Fact]
    public void The_largest_message_one_envelope_can_publish_stays_far_under_the_broker_limit()
    {
        var release = new string('<', 200);
        var tallies = Enumerable.Range(0, SentrySessions.MaxTalliesPerEnvelope)
            .Select(_ => new SessionTally(release, new string('<', 64), long.MaxValue, int.MaxValue, int.MaxValue,
                int.MaxValue, int.MaxValue, int.MaxValue, new string('f', 32), new string('f', 32), true, new string('f', 32)))
            .ToList();

        Assert.True(Encoding.UTF8.GetByteCount(SessionJson.ToJson(tallies)) < 500_000);
    }

    [Fact]
    public void An_aggregate_counts_every_bucket_the_server_counted()
    {
        var json = """
        {"aggregates":[
          {"started":"2026-12-09T13:00:00Z","exited":10,"errored":2,"abnormal":1,"crashed":3,"unhandled":1},
          {"started":"2026-12-09T13:01:00Z","did":"user-7","exited":1}
        ],"attrs":{"release":"api@2.0","environment":"production"}}
        """;

        var tallies = SentrySessions.ToTallies([new SessionItem(SessionItem.Sessions, Encoding.UTF8.GetBytes(json))], Salt);

        Assert.Equal(2, tallies.Count);
        Assert.Equal((17, 3, 1, 1, 7), (tallies[0].Started, tallies[0].Crashed, tallies[0].Abnormal, tallies[0].Unhandled, tallies[0].ErroredCount));
        Assert.Equal("", tallies[0].UserKey);
        Assert.Equal(1, tallies[1].Started);
        Assert.NotEqual("", tallies[1].UserKey);
    }

    [Fact]
    public void One_envelope_adds_at_most_its_cap()
    {
        var buckets = string.Join(",", Enumerable.Range(0, SentrySessions.MaxTalliesPerEnvelope + 50)
            .Select(_ => """{"started":"2026-12-09T13:00:00Z","exited":1}"""));
        var json = "{\"aggregates\":[" + buckets + "],\"attrs\":{\"release\":\"api@2.0\"}}";
        var item = new SessionItem(SessionItem.Sessions, Encoding.UTF8.GetBytes(json));

        Assert.Equal(SentrySessions.MaxTalliesPerEnvelope, SentrySessions.ToTallies([item, item], Salt).Count);
    }

    [Fact]
    public void The_same_distinct_id_keys_the_same_way_and_another_salt_differently()
    {
        var a = SentrySessions.ToTallies([Session(Update("ok", init: true))], Salt)[0].UserKey;
        var b = SentrySessions.ToTallies([Session(Update("crashed"))], Salt)[0].UserKey;
        var other = SentrySessions.ToTallies([Session(Update("ok", init: true))], new string('f', 32))[0].UserKey;

        Assert.Equal(a, b);
        Assert.NotEqual(a, other);
    }

    private static string Envelope(params (string Type, string Payload)[] items) =>
        "{\"sent_at\":\"2026-12-09T13:17:35Z\"}\n" + string.Concat(items.Select(i =>
            $"{{\"type\":\"{i.Type}\",\"length\":{Encoding.UTF8.GetByteCount(i.Payload)}}}\n{i.Payload}\n"));

    private const string CrashEvent = """{"event_id":"99848505e1604f09851adf87653ce097","level":"fatal","exception":{"values":[{"type":"RuntimeException","value":"boom"}]}}""";

    [Fact]
    public void An_envelope_holding_a_crash_and_its_session_yields_both_whichever_comes_first()
    {
        var before = SentryParser.ParseEnvelope(Envelope(("session", Update("crashed", errors: 1)), ("event", CrashEvent)));
        var after = SentryParser.ParseEnvelope(Envelope(("event", CrashEvent), ("session", Update("crashed", errors: 1))));

        foreach (var result in new[] { before, after })
        {
            Assert.Equal(ParseOutcome.Parsed, result.Outcome);
            Assert.Equal("RuntimeException", result.Event!.Exceptions[0].Type);
            Assert.Single(result.Sessions);
        }
    }

    [Fact]
    public void An_envelope_of_only_sessions_carries_no_event_but_keeps_its_sessions()
    {
        var result = SentryParser.ParseEnvelope(Envelope(("session", Update("ok", init: true)), ("client_report", "{}")));

        Assert.Equal(ParseOutcome.NoEvent, result.Outcome);
        Assert.Single(result.Sessions);
    }

    [Fact]
    public void A_broken_item_after_the_event_costs_only_what_follows_it()
    {
        var body = Envelope(("event", CrashEvent)) + "{not a header}\n" + "{\"type\":\"session\"}\n" + Update("ok") + "\n";

        var result = SentryParser.ParseEnvelope(body);

        Assert.Equal(ParseOutcome.Parsed, result.Outcome);
        Assert.Empty(result.Sessions);
    }

    [Fact]
    public void A_broken_item_before_any_event_still_refuses_the_envelope()
    {
        var body = "{}\n{not a header}\n" + Envelope(("event", CrashEvent))[3..];

        Assert.Equal(ParseOutcome.Malformed, SentryParser.ParseEnvelope(body).Outcome);
    }

    [Fact]
    public void An_empty_event_item_is_still_malformed()
    {
        Assert.Equal(ParseOutcome.Malformed, SentryParser.ParseEnvelope(Envelope(("event", ""))).Outcome);
    }

    [Fact]
    public void An_envelope_reads_at_most_its_cap_of_session_items()
    {
        var items = Enumerable.Range(0, 150).Select(_ => ("session", Update("ok", init: true))).ToArray();

        Assert.Equal(100, SentryParser.ParseEnvelope(Envelope(items)).Sessions.Count);
    }

    [Fact]
    public void A_store_payload_never_has_sessions()
    {
        Assert.Empty(SentryParser.ParseStore(CrashEvent).Sessions);
    }
}
