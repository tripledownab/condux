using Condux.Core.Events;

namespace Condux.Storage.ClickHouse;

/// <summary>One row in the condux.events table (JSON keys match the column names).</summary>
public sealed record EventRow(
    string project_id,
    ulong issue_id,
    string event_id,
    long timestamp,
    string level,
    string platform,
    string environment,
    string release,
    string server_name,
    string transaction,
    string message,
    string exception_type,
    string exception_value,
    string fingerprint,
    Dictionary<string, string> tags,
    string payload,
    int retention_days,
    string user_key,
    long received_at);

/// <summary>
/// Writes events to ClickHouse via the HTTP JSONEachRow interface. Insert a batch at a time — the
/// consumer buffers and flushes for cheap, large writes. The <see cref="HttpClient"/> is
/// pre-configured (base URL + auth headers + resilience) by <see cref="ClickHouseRegistration"/>.
/// </summary>
public sealed class ClickHouseEventWriter(HttpClient http)
{
    public Task<int?> InsertAsync(IReadOnlyList<EventRow> rows, CancellationToken cancellationToken = default) =>
        ClickHouseInsert.RowsAsync(http, "condux.events", rows, cancellationToken);

    /// <summary>Map a normalized event to a ClickHouse row. <paramref name="retentionDays"/> (the project's
    /// plan-tier retention) drives the row's column-based TTL (migration 0002). <paramref name="receivedAt"/>
    /// is when Condux received the event, which the weekly digest counts by; the column's own default is
    /// the insert, which a consumer backlog moves.</summary>
    public static EventRow ToRow(
        string projectId, ulong issueId, Event e, string fingerprint, int retentionDays, DateTimeOffset receivedAt)
    {
        var ex = EventExceptions.ResolvePrimary(e);
        var ms = e.TimestampUnixMs > 0 ? e.TimestampUnixMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        return new EventRow(
            projectId,
            issueId,
            // Again here, for an event the relay put on the topic before its parser took the id in this
            // form: the column is a FixedString(32).
            EventIds.ToEventId(e.EventId),
            // A unix number, never text (see ClickHouseInsert).
            ms,
            e.Level.ToString().ToLowerInvariant(),
            e.Platform ?? "",
            e.Environment ?? "",
            e.Release ?? "",
            e.ServerName ?? "",
            e.Transaction ?? "",
            e.Message ?? "",
            ex?.Type ?? "",
            ex?.Value ?? "",
            fingerprint,
            e.Tags.ToDictionary(kv => kv.Key, kv => kv.Value),
            EventJson.ToJson(e),
            retentionDays,
            e.UserKey,
            receivedAt.ToUnixTimeMilliseconds());
    }
}
