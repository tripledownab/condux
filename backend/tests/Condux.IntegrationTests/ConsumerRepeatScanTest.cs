using Condux.IntegrationTests.Fixtures;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// The consumer counts, alerts on and stores an event only inside the block its repeat check opens
/// (SeenEvents), so an event an SDK delivered twice is filed once. SeenEvents is unit tested, but nothing
/// runs the drain loop itself, so without this a deleted, inverted or misplaced check would leave every test
/// green while a repeated crash was counted, alerted and stored twice. A scan, for the reason
/// ConsumerFiledTimeScanTest gives. It checks that each effect sits inside that block, not merely below the
/// check: below it, dropping one `else` would leave the effects running for repeats too.
/// </summary>
public class ConsumerRepeatScanTest
{
    private const string FirstSighting = "else if (seenEvents.TryRecordFirst(projectId, e.EventId))";

    // Every place the drain loop counts, alerts on, nudges or stores an event.
    private static readonly string[] Effects =
    [
        "issues.UpsertAsync(",
        "FireAlertsAsync(projectId,",
        "autoFixDispatcher.DispatchAsync(",
        "autoTicketDispatcher.DispatchAsync(",
        "ProjectEventNudge.TrySendAsync(",
        "batch.AddStats(",
        "batch.AddReceived(",
        "batch.AddModules(",
        "batch.AddEvent(",
        "batch.CountSampledOut(",
    ];

    [Fact]
    public void The_drain_loop_counts_and_stores_only_inside_the_first_sighting_block()
    {
        var path = Path.Combine(RepoFiles.FindRoot(), "backend", "src", "Condux.Consumer", "ConsumerWorker.cs");
        // Code lines only, so a check commented out does not count as made.
        var code = File.ReadAllLines(path).Select(line => line.Trim())
            .Where(line => !line.StartsWith("//", StringComparison.Ordinal)).ToList();

        var check = code.FindIndex(line => line == FirstSighting);
        Assert.True(check >= 0, $"ConsumerWorker no longer checks: {FirstSighting}");
        Assert.Equal("{", code[check + 1]);
        var end = ToClosingLine(code, check + 1);

        Assert.All(Effects, effect =>
        {
            var at = code.FindIndex(line => line.Contains(effect, StringComparison.Ordinal));
            Assert.True(at >= 0, $"not found, so this test no longer checks it: {effect}");
            Assert.True(check < at && at < end, $"runs outside the first-sighting block: {effect}");
            Assert.Equal(-1, code.FindIndex(at + 1, line => line.Contains(effect, StringComparison.Ordinal)));
        });
    }

    // The line of the brace that closes the block opened at `open`, counting braces line by line.
    private static int ToClosingLine(List<string> code, int open)
    {
        var depth = 0;
        for (var i = open; i < code.Count; i++)
        {
            depth += code[i].Count(c => c == '{') - code[i].Count(c => c == '}');
            if (depth == 0)
            {
                return i;
            }
        }
        throw new InvalidOperationException("the first-sighting block never closes");
    }
}
