using Condux.Messaging;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace Condux.Consumer;

/// <summary>
/// What the drain does when a ClickHouse flush fails to write the stats or the events: it takes no more
/// events until those are written.
///
/// <para>It used to carry on consuming, so while ClickHouse was down the batch's buffers grew with every
/// event, held only in this process's memory, until the outage ended or the process was killed and lost
/// them, since offsets are stored as events are taken and committed on a timer. Holding instead keeps
/// the backlog on the broker, which keeps a topic's events for its retention, and keeps the buffers to
/// one batch. The cost is that nothing else the drain does (issues, alerts, fix requests) happens
/// during the outage either.</para>
///
/// <para>A failure of only the two tables written after them (the receipt rollup and the module
/// inventory) does not hold the drain: <see cref="ClickHouseBatch.FlushAsync"/> orders the writes so
/// that those cannot stall the ingest pipeline, and their rows wait for the next flush as before.</para>
/// </summary>
public static class FlushHolding
{
    /// <summary>How often a held drain tries the flush again.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    /// <summary>How often a held drain polls the broker, which keeps the consumer in its group.</summary>
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Flush, and if the stats or the events were not written, report it once and hold the drain,
    /// retrying every <paramref name="retryEvery"/> until they are. A hold ends when they are written or
    /// on the shutdown token.
    /// </summary>
    public static async Task FlushOrHoldAsync(
        IConsumer<string, string> consumer, ClickHouseBatch batch, ILogger logger, Action<Exception> report,
        TimeSpan retryEvery, CancellationToken stoppingToken)
    {
        try
        {
            await batch.FlushAsync(stoppingToken);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            report(ex);
            if (!batch.HoldsIngestRows)
            {
                logger.LogWarning(ex, "ClickHouse flush failed after the stats and events were written; the rest waits for the next flush");
                return;
            }

            logger.LogWarning(ex, "ClickHouse flush failed; taking no more events until the stats and events are written");
        }

        await ConsumerPolling.RunWhilePollingAsync(
            consumer, () => RetryUntilWrittenAsync(batch, logger, retryEvery, stoppingToken), PollEvery, logger, stoppingToken);
    }

    private static async Task<int> RetryUntilWrittenAsync(
        ClickHouseBatch batch, ILogger logger, TimeSpan retryEvery, CancellationToken stoppingToken)
    {
        for (var attempt = 2; ; attempt++)
        {
            await Task.Delay(retryEvery, stoppingToken);
            try
            {
                await batch.FlushAsync(stoppingToken);
                logger.LogInformation("ClickHouse flush succeeded on attempt {Attempt}; taking events again", attempt);
                return attempt;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                if (!batch.HoldsIngestRows)
                {
                    logger.LogWarning("ClickHouse wrote the stats and events on attempt {Attempt}; taking events again", attempt);
                    return attempt;
                }

                logger.LogError("ClickHouse flush attempt {Attempt} failed, events held: {Error}", attempt, ex.Message);
            }
        }
    }
}
