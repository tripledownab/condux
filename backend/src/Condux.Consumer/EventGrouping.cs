// How the consumer groups an event: the fingerprint, title and culprit of the event as its build's mappings
// read it (ADR-0057), so R8 renaming a class in the next build does not open a new issue for the same crash.
using Condux.Core.Events;
using Condux.Core.Grouping;
using Condux.Storage.Proguard;
using Microsoft.Extensions.Logging;

namespace Condux.Consumer;

/// <summary>
/// Groups an obfuscated Android crash on its original classes and methods when its build's R8 mapping was
/// uploaded, and every other event as it arrived. The event itself is stored as sent; the read pass
/// deobfuscates it again for display. The lookup is bounded, since the drain handles one event at a time, and
/// one that fails or runs out groups on the names as sent, which files that crash under another issue.
/// </summary>
public sealed class EventGrouping(ILogger<EventGrouping> logger, ProguardSymbolicator? proguard = null)
{
    /// <summary>The longest the drain waits for a crash's mapping before grouping it as sent.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    public async Task<Grouping> ToGroupingAsync(long projectId, Event e, CancellationToken stoppingToken)
    {
        if (proguard is null)
        {
            return Fingerprinter.Compute(e);
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(Budget);
        try
        {
            return Fingerprinter.Compute(
                await proguard.SymbolicateAsync(projectId, e, budget.Token, ProguardClassReader.MaxCharsForGrouping));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "grouping event {EventId} of project {ProjectId} on its obfuscated names", e.EventId, projectId);
            return Fingerprinter.Compute(e);
        }
    }
}
