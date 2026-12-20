using Condux.Core.Sessions;
using Xunit;

namespace Condux.Core.Tests;

/// <summary>
/// The rates Sentry derives from release-health counters (ADR-0056): crash-free sessions and users, and
/// errored sessions without the crashed and abnormal ones. A rate with nothing to divide by is null, not 100%.
/// </summary>
public class ReleaseHealthTests
{
    private static ReleaseHealth Health(long started, long crashed, long abnormal, long errored, long users, long crashedUsers) =>
        new("1.0", "production", started, crashed, abnormal, 0, errored, users, crashedUsers, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Crash_free_rates_are_one_minus_the_crashed_share()
    {
        var h = Health(started: 8, crashed: 2, abnormal: 1, errored: 4, users: 5, crashedUsers: 1);

        Assert.Equal(0.75, h.CrashFreeSessions);
        Assert.Equal(0.8, h.CrashFreeUsers!.Value, 6);
        Assert.Equal(1, h.ErroredOnly);
    }

    [Fact]
    public void A_release_with_nothing_counted_has_no_rate()
    {
        var h = Health(started: 0, crashed: 0, abnormal: 0, errored: 0, users: 0, crashedUsers: 0);

        Assert.Null(h.CrashFreeSessions);
        Assert.Null(h.CrashFreeUsers);
    }

    // Crashes can outnumber starts when a launch update was lost or a crashed update was sent twice, since
    // nothing remembers a session; the rate stops at zero rather than going negative.
    [Fact]
    public void Rates_and_errored_never_go_below_zero()
    {
        var h = Health(started: 1, crashed: 3, abnormal: 2, errored: 1, users: 1, crashedUsers: 2);

        Assert.Equal(0, h.CrashFreeSessions);
        Assert.Equal(0, h.CrashFreeUsers);
        Assert.Equal(0, h.ErroredOnly);
    }
}
