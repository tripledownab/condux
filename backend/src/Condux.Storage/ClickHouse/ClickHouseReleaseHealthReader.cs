using System.Text.Json;
using Condux.Core.Sessions;

namespace Condux.Storage.ClickHouse;

/// <summary>
/// Reads release health from the <c>condux.release_sessions</c> rollup (ADR-0056): one row per release and
/// environment over the window, newest first. Grouped with the column's own aggregates (sum, uniqMerge,
/// uniqExactMerge, max), never FINAL, so the answer does not depend on whether the parts have merged. A
/// crashed, abnormal or unhandled count is the sum of what has no session id (a pre-aggregated bucket, a row
/// from before migration 0008) and the distinct sessions that reached it, merged across every hour of the
/// window, so a repeated update adds nothing wherever it was filed.
/// </summary>
public sealed class ClickHouseReleaseHealthReader(HttpClient http)
{
    /// <summary>The most release and environment pairs one read returns.</summary>
    public const int MaxReleases = 200;

    private const string HealthSql = """
        SELECT release, environment,
               sum(started) AS started,
               sum(crashed) + uniqExactMerge(crashed_sessions) AS crashed,
               sum(abnormal) + uniqExactMerge(abnormal_sessions) AS abnormal,
               sum(unhandled) + uniqExactMerge(unhandled_sessions) AS unhandled,
               uniqMerge(errored_sessions) + sum(errored_counted) AS errored,
               uniqMerge(users) AS users, uniqMerge(crashed_users) AS crashed_users,
               toUnixTimestamp(max(bucket)) AS last_seen
        FROM condux.release_sessions
        WHERE project_id = {pid:String}
          AND bucket >= toStartOfHour(now('UTC') - toIntervalDay({days:UInt16}), 'UTC')
          AND ({release:String} = '' OR release = {release:String})
        GROUP BY release, environment
        ORDER BY last_seen DESC, release ASC, environment ASC
        LIMIT {limit:UInt32}
        FORMAT JSON
        """;

    /// <summary>Each release's health over the last <paramref name="days"/> days, or only
    /// <paramref name="release"/>'s when one is named, and whether that is all of it: at most
    /// <see cref="MaxReleases"/> pairs come back, the newest.</summary>
    public async Task<(IReadOnlyList<ReleaseHealth> Releases, bool Complete)> ReadAsync(
        string projectId, int days, string? release = null, CancellationToken cancellationToken = default)
    {
        var url = $"/?param_pid={Uri.EscapeDataString(projectId)}&param_days={days}" +
                  $"&param_release={ClickHouseParams.ToStringParam(release ?? "")}&param_limit={MaxReleases + 1}" +
                  $"&query={Uri.EscapeDataString(HealthSql)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await http.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        var payload = await JsonSerializer.DeserializeAsync<Response>(stream, cancellationToken: cancellationToken);

        var health = new List<ReleaseHealth>();
        foreach (var row in payload?.data ?? [])
        {
            health.Add(new ReleaseHealth(
                row.release, row.environment,
                Read(row.started), Read(row.crashed), Read(row.abnormal), Read(row.unhandled),
                Read(row.errored), Read(row.users), Read(row.crashed_users),
                DateTimeOffset.FromUnixTimeSeconds(Read(row.last_seen))));
        }
        return health.Count > MaxReleases ? ([.. health.Take(MaxReleases)], false) : (health, true);
    }

    // ClickHouse writes a 64-bit integer as a quoted string in JSON by default; ClickHouseJson reads both.
    private static long Read(JsonElement value) => ClickHouseJson.TryReadInt64(value, out var n) ? n : 0;

    private sealed record Response(List<Row> data);

    private sealed record Row(
        string release,
        string environment,
        JsonElement started,
        JsonElement crashed,
        JsonElement abnormal,
        JsonElement unhandled,
        JsonElement errored,
        JsonElement users,
        JsonElement crashed_users,
        JsonElement last_seen);
}
