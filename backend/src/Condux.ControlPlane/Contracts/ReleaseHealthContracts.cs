namespace Condux.ControlPlane.Contracts;

/// <summary>One release's health in one environment over the window (ADR-0056). The rates are null when
/// there is nothing to divide by; <c>ErroredOnly</c> leaves out crashed and abnormal sessions, as Sentry's
/// "errored" does.</summary>
internal sealed record ReleaseHealthRow(
    string Release,
    string Environment,
    long Sessions,
    long Crashed,
    long Abnormal,
    long Unhandled,
    long ErroredOnly,
    long Users,
    long CrashedUsers,
    double? CrashFreeSessions,
    double? CrashFreeUsers,
    DateTimeOffset LastSeen);

/// <summary>A project's release health, newest release first. <c>Truncated</c> says the window held more
/// release and environment pairs than one read returns, so the oldest are missing.</summary>
internal sealed record ReleaseHealthResponse(IReadOnlyList<ReleaseHealthRow> Releases, int Days, bool Truncated);
