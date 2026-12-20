using System.Globalization;
using System.Text;
using Condux.Core.Messaging;
using Condux.Core.Sessions;
using Condux.Storage.ClickHouse;
using Confluent.Kafka;

namespace Condux.Consumer;

/// <summary>
/// The release-health messages on the events topic (ADR-0056): telling one from an event by its
/// <c>kind</c> header, and turning its tallies into the rows the rollup is built from.
/// </summary>
public static class SessionMessages
{
    /// <summary>Whether <paramref name="message"/> carries session tallies rather than an event.</summary>
    public static bool IsSessions(Message<string, string>? message) =>
        message?.Headers is { } headers
        && headers.TryGetLastBytes(EventHeaders.Kind, out var kind)
        && Encoding.UTF8.GetString(kind) == SessionJson.Kind;

    /// <summary>
    /// The rows for <paramref name="message"/>'s tallies. Each is filed under the hour its session started,
    /// corrected by the sender's clock drift, and dropped when that lies outside Sentry's window
    /// (<see cref="SessionTimes.ToFiledStart"/>). A message whose key is not a numeric project id adds
    /// nothing, as an event under one is skipped. An update <paramref name="seen"/> already holds for the
    /// project is a repeat the SDK sent again and adds nothing either, the way a repeated event is skipped.
    /// </summary>
    public static IReadOnlyList<SessionUpdateRow> ToRows(Message<string, string> message, SeenEvents seen)
    {
        if (!long.TryParse(message.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var projectId))
        {
            return [];
        }
        var receivedAt = EventMessages.ToReceivedAt(message.Timestamp);
        var retentionDays = EventMessages.ReadRetentionDays(message.Headers);
        var sentAt = EventMessages.ReadSentAt(message.Headers);
        return SessionJson.ToTallies(message.Value)
            .Select(tally => (tally, filed: SessionTimes.ToFiledStart(tally.StartedUnixMs, receivedAt, retentionDays, sentAt)))
            .Where(t => t.filed is not null && (t.tally.UpdateId is null || seen.TryRecordFirst(projectId, t.tally.UpdateId)))
            .Select(t => ClickHouseSessionWriter.ToRow(message.Key, t.tally, t.filed!.Value, retentionDays))
            .ToList();
    }
}
