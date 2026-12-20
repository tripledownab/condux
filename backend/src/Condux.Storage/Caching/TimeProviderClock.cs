// The adapter that lets a MemoryCache read its time from a TimeProvider, so a test can move the clock.
using Microsoft.Extensions.Internal;

namespace Condux.Storage.Caching;

/// <summary>Hands a <see cref="TimeProvider"/> to a MemoryCache as its clock, so its expiry follows that
/// provider rather than the wall clock.</summary>
public sealed class TimeProviderClock(TimeProvider time) : ISystemClock
{
    public DateTimeOffset UtcNow => time.GetUtcNow();
}
