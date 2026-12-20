namespace Condux.Core.Events;

/// <summary>
/// The id an event is stored under. The sender names it, so it is taken only in the one shape the store
/// holds: ClickHouse keeps it in a FixedString(32).
///
/// It follows Sentry's ingest handling, read from relay at commit 1acf17e: an event id is a UUID (EventId
/// in relay-event-schema/src/protocol/event.rs), a value that does not parse as one is dropped, and an
/// event left without an id gets a new one (normalize_default_attributes in
/// relay-event-normalization/src/event.rs). The spellings accepted are <see cref="Guid.TryParse(string?, out Guid)"/>'s,
/// which differ from relay's at the edges. The stored form is the 32 lowercase hex digits.
/// </summary>
public static class EventIds
{
    /// <summary>The sent id in its stored form when it is a UUID in any spelling <see cref="Guid.TryParse(string?, out Guid)"/>
    /// reads, and a new id otherwise, absent included.</summary>
    public static string ToEventId(string? sent) =>
        (Guid.TryParse(sent, out var id) ? id : Guid.NewGuid()).ToString("N");
}
