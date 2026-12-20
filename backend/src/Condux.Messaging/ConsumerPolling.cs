using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace Condux.Messaging;

/// <summary>
/// Keeps a Kafka consumer inside its group while work it waits on runs for longer than
/// <c>max.poll.interval.ms</c> (librdkafka's default is five minutes). The Conductor's workers wait on a
/// fix run, which has no upper bound: the anthropic provider makes calls of up to ten minutes each and
/// the managed-agents provider waits up to forty by default. The event consumer waits on ClickHouse
/// coming back after a failed flush. Running such work inline between two <c>Consume</c> calls made
/// librdkafka declare the consumer stuck and leave its group, and the worker's next <c>Consume</c> then
/// threw. Raising the interval would only move that cliff, so instead the partitions are paused and the
/// consumer keeps polling until the work finishes.
/// </summary>
public static class ConsumerPolling
{
    /// <summary>
    /// The consumer config every worker that uses this helper takes. Offsets are stored by
    /// <see cref="ConsumeAndStore"/>, not by librdkafka on every message <c>Consume</c> returns: a
    /// message <see cref="RunWhilePollingAsync{T}"/> hands back unprocessed must not have its offset
    /// queued for the next commit.
    /// </summary>
    public static ConsumerConfig CreateConfig(string bootstrap, string groupId) => new()
    {
        BootstrapServers = bootstrap,
        GroupId = groupId,
        AutoOffsetReset = AutoOffsetReset.Earliest,
        EnableAutoOffsetStore = false,
    };

    /// <summary>
    /// Takes the next message and stores its offset at once, which is when librdkafka's automatic
    /// store would have, so delivery stays at most once: a job whose run fails is not delivered again.
    /// </summary>
    public static ConsumeResult<string, string>? ConsumeAndStore(IConsumer<string, string> consumer, TimeSpan timeout)
    {
        var result = consumer.Consume(timeout);
        if (result is not null)
        {
            consumer.StoreOffset(result);
        }

        return result;
    }

    /// <summary>
    /// Runs <paramref name="work"/> with the assigned partitions paused, calling <c>Consume</c> every
    /// <paramref name="pollEvery"/> so the poll interval never lapses, then resumes them. The pause keeps
    /// waiting jobs on the broker instead of fetched and handed back on every poll. A message that
    /// arrives anyway comes from a partition assigned during the job: that partition is paused too and
    /// the consumer seeks back, so the message is delivered after the job, to this consumer or to
    /// whichever member then holds its partition. <paramref name="stoppingToken"/> never ends the wait for
    /// <paramref name="work"/>, which carries its own: returning while the work still runs would leave it
    /// writing after the worker has stopped.
    ///
    /// <para>A broker error from a poll or a seek does not stop the polling, which would let the poll
    /// interval lapse under a long job and drop the consumer from its group. Every pass polls: a poll
    /// that failed waits <paramref name="pollEvery"/> before the next, as a poll would, and a seek that
    /// failed is tried again at the start of each pass until it lands, or until its partition is no
    /// longer assigned here (its next holder starts from the committed offset, which the early message
    /// never reached, since these polls store none). A poll error the polling outlived is not thrown:
    /// the job's own outcome is the answer, and an error that persists meets the worker's next poll.</para>
    ///
    /// <para>Seeks still owed once the job ends are tried once more, then, unless
    /// <paramref name="stoppingToken"/> has fired, up to <see cref="SeekPassesAfterWork"/> more times with
    /// a poll before each: a worker that stops commits nothing past the early message, so a restart
    /// delivers it again. A seek that still has not landed is logged as an error rather than thrown, and its
    /// partition is resumed with the rest, past its early message: left paused, it would stay paused until
    /// something next resumed it, which a rebalance does not and can be far longer away than one message is
    /// worth. A broker error from the final resume is logged too. So no broker error met after the job
    /// takes the place of the job's own outcome, which the caller needs to record the run.</para>
    /// </summary>
    public static async Task<T> RunWhilePollingAsync<T>(
        IConsumer<string, string> consumer, Func<Task<T>> work, TimeSpan pollEvery, ILogger logger,
        CancellationToken stoppingToken)
    {
        var unsought = new List<TopicPartitionOffset>();
        consumer.Pause(consumer.Assignment);
        try
        {
            var job = work();
            KafkaException? unlanded;
            try
            {
                while (!job.IsCompleted)
                {
                    TrySeekBack(consumer, unsought);
                    Poll(consumer, unsought, pollEvery);
                }

                // Seeks first, so a job that ends with every seek landing costs no extra poll.
                unlanded = TrySeekBack(consumer, unsought);
                for (var pass = 0; unlanded is not null && !stoppingToken.IsCancellationRequested && pass < SeekPassesAfterWork; pass++)
                {
                    Poll(consumer, unsought, pollEvery);
                    unlanded = TrySeekBack(consumer, unsought);
                }
            }
            catch
            {
                // The job still runs. Returning now would let the worker take the next job beside it.
                await Task.WhenAny(job);
                throw;
            }

            if (unlanded is not null && !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(unlanded,
                    "Could not seek back to {Offsets}; each is skipped unless its partition has moved to another member",
                    string.Join(", ", unsought));
            }

            return await job;
        }
        finally
        {
            // Every path out tries to resume, or the worker would never take another job.
            try
            {
                consumer.Resume(consumer.Assignment);
            }
            catch (KafkaException ex)
            {
                logger.LogError(ex, "Could not resume the consumer's partitions after a hold; they stay paused");
            }
        }
    }

    /// <summary>How many more times seeks still owed when the job ends are tried.</summary>
    private const int SeekPassesAfterWork = 10;

    // One poll, recording any early message it hands over.
    private static void Poll(IConsumer<string, string> consumer, List<TopicPartitionOffset> unsought, TimeSpan pollEvery)
    {
        try
        {
            if (consumer.Consume(pollEvery) is { } early)
            {
                // Recorded before the pause, so a pause that fails cannot skip it. Only the earliest per
                // partition: a later one, which an unpaused partition can hand over while its seek is
                // still owed, would seek past it.
                if (unsought.All(o => o.TopicPartition != early.TopicPartition))
                {
                    unsought.Add(early.TopicPartitionOffset);
                }

                consumer.Pause([early.TopicPartition]);
            }
        }
        catch (KafkaException)
        {
            Thread.Sleep(pollEvery);
        }
    }

    // Seeks each partition back to the early message it handed over, each on its own so one that fails
    // does not hold up the rest, drops any no longer assigned, and answers the first error of a seek that
    // did not land, which stays owed.
    private static KafkaException? TrySeekBack(IConsumer<string, string> consumer, List<TopicPartitionOffset> unsought)
    {
        if (unsought.Count == 0)
        {
            return null;
        }

        KafkaException? failed = null;
        try
        {
            unsought.RemoveAll(o => !consumer.Assignment.Contains(o.TopicPartition));
        }
        catch (KafkaException ex)
        {
            return ex;
        }

        foreach (var owed in unsought.ToList())
        {
            try
            {
                consumer.Seek(owed);
                unsought.Remove(owed);
            }
            catch (KafkaException ex)
            {
                failed ??= ex;
            }
        }

        return failed;
    }
}
