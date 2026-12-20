using System.Text;
using Condux.Consumer;
using Condux.Core.Events;
using Condux.Core.Messaging;
using Condux.Core.Sessions;
using Condux.Storage.ClickHouse;
using Confluent.Kafka;
using Xunit;

namespace Condux.Consumer.Tests;

/// <summary>
/// The consumer tells a release-health message from an event by its kind header, and files each tally under
/// the hour its session started, bounded to the project's retention as an event's time is (ADR-0056).
/// </summary>
public class SessionMessagesTests
{
    private static readonly DateTimeOffset Received = DateTimeOffset.Parse("2026-12-09T13:20:00Z");

    private static SessionTally Tally(DateTimeOffset started, string? updateId = null) =>
        new("shop@1.6.1", "production", started.ToUnixTimeMilliseconds(), 1, 0, 0, 0, 0, "", "user", false, updateId);

    private static IReadOnlyList<SessionUpdateRow> Rows(Message<string, string> message) =>
        SessionMessages.ToRows(message, new SeenEvents());

    private const string UpdateA = "0f4d3b2c8c2a4a77a6f10d2d1c3b4a5e";
    private const string UpdateB = "1f4d3b2c8c2a4a77a6f10d2d1c3b4a5e";

    // sentry-android re-sends a crash envelope from its cache on the next launch, the session's crashed
    // update with it, so the same update arrives in a second message and must not count a second crash.
    [Fact]
    public void An_update_sent_again_adds_nothing_the_second_time()
    {
        using var seen = new SeenEvents();
        var message = Message("7", SessionJson.ToJson([Tally(Received, UpdateA)]));

        Assert.Single(SessionMessages.ToRows(message, seen));
        Assert.Empty(SessionMessages.ToRows(message, seen));
    }

    [Fact]
    public void Other_updates_and_other_projects_still_count()
    {
        using var seen = new SeenEvents();
        Assert.Single(SessionMessages.ToRows(Message("7", SessionJson.ToJson([Tally(Received, UpdateA)])), seen));

        Assert.Single(SessionMessages.ToRows(Message("7", SessionJson.ToJson([Tally(Received, UpdateB)])), seen));
        Assert.Single(SessionMessages.ToRows(Message("8", SessionJson.ToJson([Tally(Received, UpdateA)])), seen));
    }

    // An aggregate bucket, or a message from the relay of the previous release, carries no update id. It
    // cannot be told from another, so it always counts, as an event with no readable id does.
    [Fact]
    public void A_tally_without_an_update_id_always_counts()
    {
        using var seen = new SeenEvents();
        var message = Message("7", SessionJson.ToJson([Tally(Received)]));

        Assert.Single(SessionMessages.ToRows(message, seen));
        Assert.Single(SessionMessages.ToRows(message, seen));
        Assert.Single(SessionMessages.ToRows(Message("7", "[{\"Release\":\"shop@1.6.1\",\"Environment\":\"production\","
            + $"\"StartedUnixMs\":{Received.ToUnixTimeMilliseconds()},\"Started\":1,\"Crashed\":0,\"Abnormal\":0,"
            + "\"Unhandled\":0,\"ErroredCount\":0,\"ErroredSessionId\":\"\",\"UserKey\":\"\",\"UserCrashed\":false}]"), seen));
    }

    private static Message<string, string> Message(string key, string value, bool kind = true, DateTimeOffset? sentAt = null)
    {
        var headers = new Headers { { EventHeaders.RetentionDays, Encoding.UTF8.GetBytes("30") } };
        if (sentAt is { } sent)
        {
            headers.Add(EventHeaders.SentAt, Encoding.UTF8.GetBytes(sent.ToUnixTimeMilliseconds().ToString()));
        }
        if (kind)
        {
            headers.Add(EventHeaders.Kind, Encoding.UTF8.GetBytes(SessionJson.Kind));
        }
        return new Message<string, string> { Key = key, Value = value, Headers = headers, Timestamp = new Timestamp(Received) };
    }

    [Fact]
    public void Only_a_message_with_the_sessions_kind_is_a_session_message()
    {
        Assert.True(SessionMessages.IsSessions(Message("7", "[]")));
        Assert.False(SessionMessages.IsSessions(Message("7", "{}", kind: false)));
        Assert.False(SessionMessages.IsSessions(null));
    }

    [Fact]
    public void A_tally_is_filed_under_its_own_start_with_the_projects_retention()
    {
        var started = Received.AddMinutes(-3);

        var row = Assert.Single(Rows(Message("7", SessionJson.ToJson([Tally(started)]))));

        Assert.Equal(("7", "shop@1.6.1", "production"), (row.project_id, row.release, row.environment));
        Assert.Equal(started.ToUnixTimeSeconds(), row.started_at);
        Assert.Equal(30, row.retention_days);
        Assert.Equal(1, row.started);
    }

    // Sentry's window: older than 5 days or more than a minute ahead is dropped, not filed at receipt, since
    // a launch counted in the wrong hour would put a release's sessions where they did not happen.
    [Fact]
    public void A_start_outside_sentrys_window_is_dropped()
    {
        var rows = Rows(Message("7", SessionJson.ToJson(
            [Tally(Received.AddDays(-6)), Tally(Received.AddMinutes(5)), Tally(Received.AddDays(-4))])));

        Assert.Equal(Received.AddDays(-4).ToUnixTimeSeconds(), Assert.Single(rows).started_at);
    }

    // A phone whose clock is two hours behind sends a start two hours early; the envelope's sent_at, two
    // hours behind receipt, corrects it, as it corrects an event.
    [Fact]
    public void A_start_is_corrected_by_the_senders_clock_drift()
    {
        var clockBehind = TimeSpan.FromHours(2);
        var claimedStart = Received.AddMinutes(-3) - clockBehind;

        var row = Assert.Single(Rows(
            Message("7", SessionJson.ToJson([Tally(claimedStart)]), sentAt: Received - clockBehind)));

        Assert.Equal(Received.AddMinutes(-3).ToUnixTimeSeconds(), row.started_at);
    }

    [Fact]
    public void A_message_under_a_non_numeric_key_or_not_an_array_adds_nothing()
    {
        Assert.Empty(Rows(Message("not-a-project", SessionJson.ToJson([Tally(Received)]))));
        Assert.Empty(Rows(Message("7", "{\"Release\":\"x\"}")));
    }

    // During a deploy the previous consumer reads every message as an event, so a session message must not
    // read as one: it is an array, which the event reader refuses rather than filing as an empty issue.
    [Fact]
    public void A_session_message_cannot_be_read_as_an_event()
    {
        var value = SessionJson.ToJson([Tally(Received)]);

        Assert.ThrowsAny<System.Text.Json.JsonException>(() => EventJson.ToEvent(value));
    }
}
