using Condux.IntegrationTests.Fixtures;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// The drain loop recognises a release-health message (ADR-0056) before it tries to read a message as an
/// event, and hands its rows to the batch. SessionMessages and the batch are unit tested, but nothing runs
/// the loop itself, so without this a deleted or reordered branch would leave every test green while
/// sessions were silently dropped as unreadable events. A scan, for the reason ConsumerFiledTimeScanTest gives.
/// </summary>
public class ConsumerSessionScanTest
{
    [Fact]
    public void The_drain_loop_files_session_messages_before_reading_events()
    {
        var path = Path.Combine(RepoFiles.FindRoot(), "backend", "src", "Condux.Consumer", "ConsumerWorker.cs");
        // Code lines only, so a branch commented out does not count as made.
        var code = File.ReadAllLines(path).Select(line => line.Trim())
            .Where(line => !line.StartsWith("//", StringComparison.Ordinal)).ToList();
        int At(string fragment)
        {
            var at = code.FindIndex(line => line.Contains(fragment, StringComparison.Ordinal));
            Assert.True(at >= 0, $"ConsumerWorker no longer contains: {fragment}");
            return at;
        }

        var recognised = At("if (SessionMessages.IsSessions(result?.Message))");
        var filed = At("batch.AddSessions(SessionMessages.ToRows(result!.Message, seenSessionUpdates));");
        var events = At("else if (result?.Message?.Value is { } value && EventJson.ToEvent(value) is { } e)");

        Assert.True(recognised < filed && filed < events, "a session message is read as an event first");
        Assert.Equal(recognised + 2, filed);
    }
}
