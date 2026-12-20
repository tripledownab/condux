namespace Condux.Core.Sessions;

/// <summary>
/// One release's health in one environment over a window (ADR-0056): the counters the rollup holds, and the
/// rates Sentry derives from them (<c>src/sentry/snuba/metrics/fields/base.py</c>), so a team moving across
/// reads the same numbers. A rate is null when there is nothing to divide by, never 100%.
/// </summary>
/// <param name="Errored">Sessions with at least one error, crashed and abnormal ones included, as the rollup
/// counts them. <see cref="ErroredOnly"/> leaves those two out, as Sentry's "errored" does.</param>
/// <param name="LastSeen">The start of the newest hour holding a session of this release.</param>
public sealed record ReleaseHealth(
    string Release,
    string Environment,
    long Started,
    long Crashed,
    long Abnormal,
    long Unhandled,
    long Errored,
    long Users,
    long CrashedUsers,
    DateTimeOffset LastSeen)
{
    /// <summary>Errored sessions that neither crashed nor ended abnormally, never below zero.</summary>
    public long ErroredOnly => Math.Max(0, Errored - Crashed - Abnormal);

    /// <summary>1 minus crashed over started sessions, or null with none started.</summary>
    public double? CrashFreeSessions => Started > 0 ? 1 - Math.Min(1, (double)Crashed / Started) : null;

    /// <summary>1 minus distinct crashed users over distinct users, or null with no user known.</summary>
    public double? CrashFreeUsers => Users > 0 ? 1 - Math.Min(1, (double)CrashedUsers / Users) : null;
}
