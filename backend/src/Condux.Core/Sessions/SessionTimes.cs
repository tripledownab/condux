using Condux.Core.Events;

namespace Condux.Core.Sessions;

/// <summary>
/// When a session is filed, as Sentry's relay decides it (<c>validate_session_timestamp</c>, its defaults
/// <c>max_session_secs_in_past</c> of 5 days and <c>max_secs_in_future</c> of 60 seconds): its start, moved by
/// the sender's clock drift, if that lies inside the window, and nowhere otherwise. Unlike an event, a session
/// outside the window is dropped rather than filed at receipt, since a start that counts in the wrong hour
/// would put a release's launches where they did not happen.
/// </summary>
public static class SessionTimes
{
    /// <summary>How long before its receipt a session may have started.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(5);

    /// <summary>The instant to file the session under, or null when it falls outside the window. The window
    /// is also no wider than <paramref name="retentionDays"/>, which a session could not outlive anyway.</summary>
    public static DateTimeOffset? ToFiledStart(
        long startedUnixMs, DateTimeOffset receivedAt, int retentionDays, long sentAtUnixMs)
    {
        // Compared as numbers, for the reason EventTimes.ToFiledTime gives: a claimed time may lie outside
        // what DateTimeOffset can hold.
        var received = receivedAt.ToUnixTimeMilliseconds();
        var started = startedUnixMs + EventTimes.ToClockDrift(receivedAt, sentAtUnixMs);
        var maxAgeMs = Math.Min((long)MaxAge.TotalMilliseconds, retentionDays * 86_400_000L);
        return started >= received - maxAgeMs && started <= received + (long)EventTimes.MaxAhead.TotalMilliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds(started)
            : null;
    }
}
