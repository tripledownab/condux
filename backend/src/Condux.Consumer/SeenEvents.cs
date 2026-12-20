// The consumer's memory of the ids it has already filed, events and session updates each in a memory of
// their own, so one delivered twice counts once.
using Condux.Storage.Caching;
using Microsoft.Extensions.Caching.Memory;

namespace Condux.Consumer;

/// <summary>
/// Remembers each project's event ids for <see cref="Window"/>, so a repeat is skipped rather than counted
/// again. The consumer keeps a second one for session update ids, which ride in the same cached envelopes. The SDKs deliver at least once: a mobile crash is cached on disk and sent again when the app next
/// starts, and a send whose answer was lost is retried under the same id. The key and the window are
/// Sentry's own (its ingest consumer remembers a project's event id for an hour), but Sentry keeps them in
/// a shared cache that outlives a process, and this does not.
///
/// The memory is per process. The relay keys each event by its project, so one project's events reach one
/// consumer while partitions stay put, and a restart or a rebalance forgets what was seen, which lets a
/// repeat through: it fails open, as a forgotten id costs a double count and never an event. It is
/// bounded in entries, since the sender chooses the ids, and a full memory turns new ids away and then
/// drops its least recently read, which again only lets repeats through.
/// </summary>
public sealed class SeenEvents : IDisposable
{
    /// <summary>How long an id is remembered, Sentry's own window.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    // How many ids are remembered at once, across every project.
    private const int MaxRemembered = 50_000;

    private readonly MemoryCache _seen;

    public SeenEvents()
        : this(TimeProvider.System)
    {
    }

    public SeenEvents(TimeProvider time) =>
        _seen = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = MaxRemembered,
            Clock = new TimeProviderClock(time),
        });

    /// <summary>Records the id and answers true the first time a project's id is seen within the window,
    /// false for a repeat. An id that is not a UUID is never a repeat: the relay gives such an event an id
    /// of its own, so it cannot be told apart from another.</summary>
    public bool TryRecordFirst(long projectId, string? eventId)
    {
        if (!Guid.TryParse(eventId, out var id))
        {
            return true;
        }
        var key = (projectId, id);
        if (_seen.TryGetValue(key, out _))
        {
            return false;
        }
        _seen.Set(key, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Window });
        return true;
    }

    public void Dispose() => _seen.Dispose();
}
