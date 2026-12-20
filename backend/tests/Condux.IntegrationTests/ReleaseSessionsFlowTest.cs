using System.Text;
using Condux.Core.Ingest;
using Condux.IntegrationTests.Fixtures;
using Condux.Storage.ClickHouse;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// Release health (ADR-0056) end to end against a real ClickHouse: session updates as sentry-android sends
/// them, read into tallies, written through the pass-through table, and read back from the rollup the view
/// builds. The counting rules are properties of the view and the engine, so only a real one can settle them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ReleaseSessionsFlowTest(ClickHouseFixture ch) : IClassFixture<ClickHouseFixture>
{
    private const string Salt = "0123456789abcdef0123456789abcdef";

    private static SessionItem Update(string sid, string did, bool init, string status, string started = "2026-12-09T13:17:10Z") =>
        new(SessionItem.Session, Encoding.UTF8.GetBytes(
            $$$"""{"sid":"{{{sid}}}","did":"{{{did}}}","init":{{{(init ? "true" : "false")}}},"started":"{{{started}}}","status":"{{{status}}}","errors":{{{(status == "crashed" ? 1 : 0)}}},"attrs":{"release":"shop@1.6.1","environment":"production"}}"""));

    private async Task WriteAsync(string projectId, params SessionItem[] items)
    {
        using var http = new HttpClient();
        ClickHouseRegistration.Configure(http, ch.BaseUrl, ch.ChUser, ch.ChPassword);
        var rows = SentrySessions.ToTallies(items, Salt)
            .Select(t => ClickHouseSessionWriter.ToRow(
                projectId, t, DateTimeOffset.FromUnixTimeMilliseconds(t.StartedUnixMs), ClickHouseFixture.FixedDateRetentionDays))
            .ToList();
        await new ClickHouseSessionWriter(http).InsertAsync(rows);
    }

    // Read through the reader the API and the MCP tool use, so its rule for each count is what is tested.
    // The last-seen hour is the newest hour a session of the release was filed under.
    private async Task<string> ReadAsync(string projectId)
    {
        using var http = new HttpClient();
        ClickHouseRegistration.Configure(http, ch.BaseUrl, ch.ChUser, ch.ChPassword);
        var (releases, _) = await new ClickHouseReleaseHealthReader(http).ReadAsync(projectId, ClickHouseFixture.FixedDateRetentionDays);
        return string.Concat(releases.Select(r =>
            $"{r.Release}\t{r.Environment}\t{r.LastSeen.UtcDateTime:yyyy-MM-dd HH:mm:ss}\t{r.Started}\t{r.Crashed}\t"
            + $"{r.Abnormal}\t{r.Unhandled}\t{r.Errored}\t{r.Users}\t{r.CrashedUsers}\n"));
    }

    private const string A = "0f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e";
    private const string B = "1f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e";
    private const string C = "2f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e";

    [Fact]
    public async Task Launches_a_crash_and_an_abnormal_exit_roll_up_to_Sentrys_counts()
    {
        await WriteAsync("901",
            Update(A, "device-1", init: true, "ok"),
            Update(B, "device-2", init: true, "ok"),
            Update(C, "device-2", init: true, "ok"),
            Update(A, "device-1", init: false, "crashed"),
            Update(B, "device-2", init: false, "abnormal"),
            Update(C, "device-2", init: false, "exited"));

        // Three started, one crashed, one abnormal, two errored (the crash and the abnormal exit), two
        // distinct users, one of them crashed, filed under the hour the sessions started, in UTC.
        Assert.Equal("shop@1.6.1\tproduction\t2026-12-09 13:00:00\t3\t1\t1\t0\t2\t2\t1\n", await ReadAsync("901"));
    }

    [Fact]
    public async Task An_errored_session_counts_once_however_many_updates_say_so()
    {
        await WriteAsync("902", Update(A, "device-1", init: true, "ok"));
        await WriteAsync("902", Update(A, "device-1", init: false, "errored"));
        await WriteAsync("902", Update(A, "device-1", init: false, "errored"));

        Assert.Equal("shop@1.6.1\tproduction\t2026-12-09 13:00:00\t1\t0\t0\t0\t1\t1\t0\n", await ReadAsync("902"));
    }

    // sentry-android re-sends a crashed update from its cache on the next launch, which can be days later and
    // after a consumer restart, so the copy arrives in a write of its own. A session crashes at most once.
    [Fact]
    public async Task A_terminal_update_sent_again_in_a_later_write_counts_once()
    {
        await WriteAsync("905", Update(A, "device-1", init: true, "ok"), Update(B, "device-2", init: true, "ok"),
            Update(C, "device-3", init: true, "ok"));
        await WriteAsync("905", Update(A, "device-1", init: false, "crashed"), Update(B, "device-2", init: false, "abnormal"),
            Update(C, "device-3", init: false, "unhandled"));
        // The copies filed an hour later, as a send with a different clock-drift correction can be.
        const string later = "2026-12-09T14:17:10Z";
        await WriteAsync("905", Update(A, "device-1", init: false, "crashed", later),
            Update(B, "device-2", init: false, "abnormal", later), Update(C, "device-3", init: false, "unhandled", later));

        // One of each outcome, three errored sessions, three users, one of them crashed.
        Assert.Equal("shop@1.6.1\tproduction\t2026-12-09 14:00:00\t3\t1\t1\t1\t3\t3\t1\n", await ReadAsync("905"));
    }

    // A server SDK's pre-aggregated bucket names no session, so its counts are summed as sent, beside the
    // distinct sessions of the single updates.
    [Fact]
    public async Task A_bucket_is_summed_beside_the_distinct_sessions()
    {
        var bucket = new SessionItem(SessionItem.Sessions, Encoding.UTF8.GetBytes(
            """{"attrs":{"release":"shop@1.6.1","environment":"production"},"aggregates":[{"started":"2026-12-09T13:05:00Z","exited":3,"crashed":2,"abnormal":1}]}"""));
        await WriteAsync("906", bucket, Update(A, "device-1", init: true, "ok"), Update(A, "device-1", init: false, "crashed"));
        await WriteAsync("906", Update(A, "device-1", init: false, "crashed"));

        // Started 6 + 1, crashed 2 + 1, abnormal 1, errored the bucket's 3 + A.
        Assert.Equal("shop@1.6.1\tproduction\t2026-12-09 13:00:00\t7\t3\t1\t0\t4\t1\t1\n", await ReadAsync("906"));
    }

    [Fact]
    public async Task A_projects_sessions_stay_its_own()
    {
        await WriteAsync("903", Update(A, "device-1", init: true, "ok"));

        Assert.Equal("", await ReadAsync("904"));
    }
}
