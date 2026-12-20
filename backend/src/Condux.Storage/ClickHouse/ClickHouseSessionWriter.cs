using Condux.Core.Sessions;

namespace Condux.Storage.ClickHouse;

/// <summary>One release-health tally as the consumer inserts it into <c>condux.session_updates</c>, the
/// pass-through table whose view folds it into the <c>condux.release_sessions</c> rollup (ADR-0056).</summary>
public sealed record SessionUpdateRow(
    string project_id,
    string release,
    string environment,
    long started_at,
    int retention_days,
    int started,
    int crashed,
    int abnormal,
    int unhandled,
    int errored_counted,
    string errored_session,
    string user_key,
    int user_crashed);

/// <summary>
/// Writes release-health tallies. The insert goes to a Null table that a materialized view reads, and
/// ClickHouse counts the view's rows as written too, so the written count always exceeds what was sent and
/// <see cref="ClickHouseInsert"/> reports it as unknown: a row ClickHouse could not read here is not reported
/// as skipped, unlike the other tables'.
/// </summary>
public sealed class ClickHouseSessionWriter(HttpClient http)
{
    public Task<int?> InsertAsync(IReadOnlyList<SessionUpdateRow> rows, CancellationToken cancellationToken = default) =>
        ClickHouseInsert.RowsAsync(http, "condux.session_updates", rows, cancellationToken);

    /// <summary>The row for one tally, filed under <paramref name="startedAt"/> (already bounded by the
    /// caller to the project's retention, as an event's time is).</summary>
    public static SessionUpdateRow ToRow(string projectId, SessionTally tally, DateTimeOffset startedAt, int retentionDays) =>
        new(
            projectId,
            tally.Release,
            tally.Environment,
            // A unix number, never text (see ClickHouseInsert).
            startedAt.ToUnixTimeSeconds(),
            retentionDays,
            tally.Started,
            tally.Crashed,
            tally.Abnormal,
            tally.Unhandled,
            tally.ErroredCount,
            tally.ErroredSessionId,
            tally.UserKey,
            tally.UserCrashed ? 1 : 0);
}
