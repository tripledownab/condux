using Condux.Consumer;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Condux.Consumer.Tests;

/// <summary>
/// An event an SDK delivers twice is filed once: the consumer remembers a project's event ids for an hour.
/// </summary>
public class SeenEventsTests
{
    private const string CrashId = "99848505e1604f09851adf87653ce097";

    [Fact]
    public void A_repeated_id_in_the_same_project_is_not_first()
    {
        using var seen = new SeenEvents(new FakeTimeProvider());

        Assert.True(seen.TryRecordFirst(7, CrashId));
        Assert.False(seen.TryRecordFirst(7, CrashId));
    }

    [Fact]
    public void The_same_id_in_another_spelling_is_still_a_repeat()
    {
        using var seen = new SeenEvents(new FakeTimeProvider());

        Assert.True(seen.TryRecordFirst(7, CrashId));
        Assert.False(seen.TryRecordFirst(7, "99848505-E160-4F09-851A-DF87653CE097"));
    }

    [Fact]
    public void The_same_id_in_another_project_is_first()
    {
        using var seen = new SeenEvents(new FakeTimeProvider());

        Assert.True(seen.TryRecordFirst(7, CrashId));
        Assert.True(seen.TryRecordFirst(8, CrashId));
    }

    [Fact]
    public void An_id_is_forgotten_once_the_window_has_passed()
    {
        var time = new FakeTimeProvider();
        using var seen = new SeenEvents(time);
        Assert.True(seen.TryRecordFirst(7, CrashId));

        time.Advance(SeenEvents.Window - TimeSpan.FromSeconds(1));
        Assert.False(seen.TryRecordFirst(7, CrashId));

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(seen.TryRecordFirst(7, CrashId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-uuid")]
    public void An_id_that_is_not_a_uuid_is_never_a_repeat(string? id)
    {
        using var seen = new SeenEvents(new FakeTimeProvider());

        Assert.True(seen.TryRecordFirst(7, id));
        Assert.True(seen.TryRecordFirst(7, id));
    }
}
