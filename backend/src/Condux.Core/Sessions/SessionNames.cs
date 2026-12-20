using System.Text;

namespace Condux.Core.Sessions;

/// <summary>
/// The release and environment rules a session must meet, as Sentry's relay applies them
/// (<c>validate_release</c> and its environment check): a session without a usable release is refused, and
/// an environment that does not pass is dropped rather than refusing the session.
/// </summary>
public static class SessionNames
{
    private const int MaxReleaseLength = 200;
    private const int MaxEnvironmentLength = 64;

    /// <summary>Whether <paramref name="release"/> names a release: not blank, at most 200 UTF-8 bytes, not
    /// <c>.</c>, <c>..</c> or <c>latest</c> in any case, and with no slash, backslash or control character.</summary>
    public static bool IsRelease(string? release) =>
        !string.IsNullOrWhiteSpace(release)
        && Encoding.UTF8.GetByteCount(release) <= MaxReleaseLength
        && release is not ("." or "..")
        && !release.Equals("latest", StringComparison.OrdinalIgnoreCase)
        && !release.Any(c => c is '/' or '\\' || char.IsControl(c));

    /// <summary>The environment as sent when Sentry would accept it, and empty otherwise: blank, longer than
    /// 64 UTF-8 bytes, <c>none</c>, <c>.</c> or <c>..</c>, or holding a slash, a backslash or a control
    /// character.</summary>
    public static string ToEnvironment(string? environment) =>
        string.IsNullOrWhiteSpace(environment)
        || Encoding.UTF8.GetByteCount(environment) > MaxEnvironmentLength
        || environment.Equals("none", StringComparison.OrdinalIgnoreCase)
        || environment is "." or ".."
        || environment.Any(c => c is '/' or '\\' || char.IsControl(c))
            ? ""
            : environment;
}
