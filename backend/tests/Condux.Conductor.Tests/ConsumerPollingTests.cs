using System.Collections.Concurrent;
using System.Reflection;
using Condux.Messaging;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace Condux.Conductor.Tests;

/// <summary>
/// What <see cref="ConsumerPolling"/> does when the broker client fails during a job. The broker-backed
/// behaviour is in the integration suite's ConsumerPollingTest.
///
/// <para>Each test runs the helper on the thread pool, as the workers' hosts do: it polls in a blocking
/// loop until the job ends, and on the test's own thread a job only the test completes would never
/// end.</para>
/// </summary>
public class ConsumerPollingTests
{
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(5);
    private static readonly TopicPartitionOffset Early = new("events", new Partition(0), new Offset(5));
    private static readonly TopicPartition Other = new("events", new Partition(1));

    private static KafkaException BrokerError() => new(ErrorCode.Local_Transport);

    private static Task<T> RunAsync<T>(
        IConsumer<string, string> consumer, Func<Task<T>> work, CancellationToken stoppingToken = default,
        ILogger? logger = null) =>
        Task.Run(() => ConsumerPolling.RunWhilePollingAsync(
            consumer, work, PollEvery, logger ?? NullLogger.Instance, stoppingToken));

    // Waits for the polling thread to reach a state rather than for a time, so a loaded machine slows
    // the test down instead of failing it.
    private static async Task UntilAsync(Func<bool> reached)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!reached())
        {
            Assert.True(DateTime.UtcNow < deadline, "the polling never got there");
            await Task.Delay(5);
        }
    }

    // Stopping would let max.poll.interval.ms lapse under a long job and drop the consumer from its group.
    [Fact]
    public async Task Polls_that_keep_failing_go_on_polling_until_the_job_ends_and_its_outcome_is_returned()
    {
        var consumer = ScriptedConsumer.Create(consume: _ => throw BrokerError());
        var job = new TaskCompletionSource<int>();

        var run = RunAsync(consumer, () => job.Task);
        await UntilAsync(() => ScriptedConsumer.Of(consumer).Consumes > 2);
        Assert.False(run.IsCompleted);

        job.SetResult(7);
        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_seek_that_keeps_failing_does_not_stop_the_polling_and_lands_once_it_can()
    {
        var failing = true;
        var consumer = ScriptedConsumer.Create(
            consume: call => call == 1 ? Early : null,
            seek: _ => Volatile.Read(ref failing) ? throw BrokerError() : true,
            assignment: [Early.TopicPartition]);
        var job = new TaskCompletionSource<int>();

        var run = RunAsync(consumer, () => job.Task);
        var fake = ScriptedConsumer.Of(consumer);
        // Seeks keep failing and the polls go on between them: two more failed seeks than when counted
        // means at least one poll in between, whatever the polling thread had reached by then.
        await UntilAsync(() => fake.Seeks.Count > 1);
        var consumesWhileFailing = fake.Consumes;
        var seeksWhileFailing = fake.Seeks.Count;
        await UntilAsync(() => fake.Seeks.Count >= seeksWhileFailing + 2);
        Assert.True(fake.Consumes > consumesWhileFailing);

        Volatile.Write(ref failing, false);
        job.SetResult(7);
        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains([Early.TopicPartition], fake.Resumed);
    }

    // A seek owed when the job ends is given more passes, during which it can still land.
    [Fact]
    public async Task A_seek_owed_when_the_job_ends_lands_in_the_passes_after_it()
    {
        var job = new TaskCompletionSource<int>();
        var seeksAfterTheJob = 0;
        var consumer = ScriptedConsumer.Create(
            consume: call => call == 1 ? Early : null,
            // Fails for as long as the job runs and twice after it, then lands.
            seek: _ => !job.Task.IsCompleted || Interlocked.Increment(ref seeksAfterTheJob) <= 2 ? throw BrokerError() : true,
            assignment: [Early.TopicPartition]);

        var run = RunAsync(consumer, () => job.Task);
        await UntilAsync(() => ScriptedConsumer.Of(consumer).Seeks.Count >= 1);
        job.SetResult(7);

        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(3, Volatile.Read(ref seeksAfterTheJob));
    }

    // Left paused, the partition would stay paused until something next resumed it, which a rebalance
    // does not: it is resumed with the rest, and the seek's failure is logged, never thrown, so the job's
    // own outcome still reaches the worker.
    [Fact]
    public async Task A_seek_that_never_lands_is_logged_after_the_extra_passes_and_every_partition_resumes()
    {
        var logger = new FakeLogger();
        var consumer = ScriptedConsumer.Create(
            consume: call => call == 1 ? Early : null,
            seek: _ => throw BrokerError(),
            assignment: [Early.TopicPartition, Other]);
        var job = new TaskCompletionSource<int>();
        var fake = ScriptedConsumer.Of(consumer);

        var run = RunAsync(consumer, () => job.Task, logger: logger);
        await UntilAsync(() => fake.Seeks.Count >= 1);
        job.SetResult(7);
        var seeksWhenTheJobEnded = fake.Seeks.Count;

        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(fake.Seeks.Count > seeksWhenTheJobEnded + 1);
        Assert.Equal([Early.TopicPartition, Other], Assert.Single(fake.Resumed));
        var logged = Assert.Single(logger.Collector.GetSnapshot(), r => r.Level == LogLevel.Error);
        Assert.Contains(Early.ToString(), logged.Message);
    }

    // One partition's failing seek must not hold up another's.
    [Fact]
    public async Task Each_owed_seek_is_tried_on_its_own()
    {
        var otherEarly = new TopicPartitionOffset(Other, new Offset(9));
        var consumer = ScriptedConsumer.Create(
            consume: call => call switch { 1 => Early, 2 => otherEarly, _ => null },
            seekTo: target => target == Early ? throw BrokerError() : true,
            assignment: [Early.TopicPartition, Other]);
        var job = new TaskCompletionSource<int>();
        var fake = ScriptedConsumer.Of(consumer);

        var run = RunAsync(consumer, () => job.Task);
        await UntilAsync(() => fake.Seeks.Contains(otherEarly));
        job.SetResult(7);

        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(fake.Seeks, seek => seek == otherEarly);
    }

    // Its next holder starts from the committed offset, which the early message never reached.
    [Fact]
    public async Task A_seek_on_a_partition_no_longer_assigned_here_is_dropped()
    {
        var consumer = ScriptedConsumer.Create(
            consume: call => call == 1 ? Early : null,
            seek: _ => throw new KafkaException(ErrorCode.Local_UnknownPartition),
            assignment: [Early.TopicPartition]);
        var job = new TaskCompletionSource<int>();

        var run = RunAsync(consumer, () => job.Task);
        var fake = ScriptedConsumer.Of(consumer);
        await UntilAsync(() => fake.Seeks.Count >= 1);
        fake.Revoke();
        var seeksWhenRevoked = fake.Seeks.Count;
        var consumesWhenRevoked = fake.Consumes;
        // Several passes after the revoke, so a seek still being retried would show.
        await UntilAsync(() => fake.Consumes > consumesWhenRevoked + 3);
        job.SetResult(7);

        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        // At most the one seek already under way when the partition went.
        Assert.True(fake.Seeks.Count <= seeksWhenRevoked + 1);
    }

    [Fact]
    public async Task A_pause_that_fails_still_has_the_early_message_sought_back()
    {
        var consumer = ScriptedConsumer.Create(
            consume: call => call == 1 ? Early : null,
            pause: call => call == 2 ? throw BrokerError() : true,
            assignment: [Early.TopicPartition]);
        var job = new TaskCompletionSource<int>();

        var run = RunAsync(consumer, () => job.Task);
        await UntilAsync(() => ScriptedConsumer.Of(consumer).Seeks.Contains(Early));
        job.SetResult(7);

        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // A failed pause leaves the partition fetching, so while its seek is owed it can hand over the next
    // offset too. Seeking to that one would pass over the first.
    [Fact]
    public async Task A_later_offset_from_a_partition_already_owed_a_seek_never_replaces_the_earlier()
    {
        var failing = true;
        var next = new TopicPartitionOffset(Early.TopicPartition, new Offset(Early.Offset.Value + 1));
        var consumer = ScriptedConsumer.Create(
            consume: call => call switch { 1 => Early, 2 => next, _ => null },
            seek: _ => Volatile.Read(ref failing) ? throw BrokerError() : true,
            pause: call => call == 2 ? throw BrokerError() : true,
            assignment: [Early.TopicPartition]);
        var job = new TaskCompletionSource<int>();
        var fake = ScriptedConsumer.Of(consumer);

        var run = RunAsync(consumer, () => job.Task);
        await UntilAsync(() => fake.Consumes > 3);
        Volatile.Write(ref failing, false);
        job.SetResult(7);

        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.All(fake.Seeks, seek => Assert.Equal(Early, seek));
    }

    // A stopping worker commits nothing past the early message, so a restart delivers it again: the extra
    // passes would only hold up the shutdown.
    [Fact]
    public async Task A_worker_that_is_stopping_gets_no_extra_passes()
    {
        var consumer = ScriptedConsumer.Create(
            consume: call => call == 1 ? Early : null,
            seek: _ => throw BrokerError(),
            assignment: [Early.TopicPartition]);
        var job = new TaskCompletionSource<int>();
        using var stopping = new CancellationTokenSource();
        var fake = ScriptedConsumer.Of(consumer);
        var logger = new FakeLogger();

        var run = RunAsync(consumer, () => job.Task, stopping.Token, logger);
        await UntilAsync(() => fake.Seeks.Count >= 1);
        await stopping.CancelAsync();
        job.SetCanceled();
        var seeksWhenStopped = fake.Seeks.Count;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        // At most the pass under way and the final try.
        Assert.True(fake.Seeks.Count <= seeksWhenStopped + 2);
        // A restart delivers the message again, so nothing is lost and nothing is logged as lost.
        Assert.DoesNotContain(logger.Collector.GetSnapshot(), r => r.Level == LogLevel.Error);
    }

    // A cancellation is not a shutdown: a job a timeout cancelled leaves the worker running, so the owed
    // seek still gets its passes.
    [Fact]
    public async Task A_job_cancelled_while_the_worker_runs_on_still_gives_the_seek_its_passes()
    {
        var job = new TaskCompletionSource<int>();
        var seeksAfterTheJob = 0;
        var consumer = ScriptedConsumer.Create(
            consume: call => call == 1 ? Early : null,
            seek: _ => !job.Task.IsCompleted || Interlocked.Increment(ref seeksAfterTheJob) <= 2 ? throw BrokerError() : true,
            assignment: [Early.TopicPartition]);

        var run = RunAsync(consumer, () => job.Task, CancellationToken.None);
        await UntilAsync(() => ScriptedConsumer.Of(consumer).Seeks.Count >= 1);
        job.SetCanceled();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(3, Volatile.Read(ref seeksAfterTheJob));
    }

    // A worker stopping is told it stopped, not that a seek failed.
    [Fact]
    public async Task A_job_cancelled_by_shutdown_is_reported_as_cancelled_even_with_a_seek_owed()
    {
        var consumer = ScriptedConsumer.Create(
            consume: call => call == 1 ? Early : null,
            seek: _ => throw BrokerError(),
            assignment: [Early.TopicPartition]);
        var job = new TaskCompletionSource<int>();

        var run = RunAsync(consumer, () => job.Task);
        await UntilAsync(() => ScriptedConsumer.Of(consumer).Seeks.Count >= 1);
        job.SetCanceled();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // The seek is tried before any poll after the job, so a seek that lands costs no extra poll.
    [Fact]
    public async Task A_job_that_ends_just_after_an_early_message_costs_no_extra_poll()
    {
        var job = new TaskCompletionSource<int>();
        var consumer = ScriptedConsumer.Create(
            consume: call =>
            {
                if (call != 1)
                {
                    return null;
                }

                job.TrySetResult(7);
                return Early;
            },
            assignment: [Early.TopicPartition]);

        Assert.Equal(7, await RunAsync(consumer, () => job.Task).WaitAsync(TimeSpan.FromSeconds(10)));
        var fake = ScriptedConsumer.Of(consumer);
        Assert.Equal(1, fake.Consumes);
        Assert.Equal([Early], fake.Seeks);
    }

    // A resume that fails after the job must not take the place of the job's outcome, which the worker
    // needs to record the run.
    [Fact]
    public async Task A_resume_that_fails_is_logged_and_the_job_outcome_returned()
    {
        var consumer = ScriptedConsumer.Create(consume: _ => null, assignment: [Early.TopicPartition]);
        ScriptedConsumer.Of(consumer).ResumeScript = () => throw BrokerError();
        var logger = new FakeLogger();
        var job = new TaskCompletionSource<int>();

        var run = RunAsync(consumer, () => job.Task, logger: logger);
        await UntilAsync(() => ScriptedConsumer.Of(consumer).Consumes >= 1);
        job.SetResult(7);

        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(logger.Collector.GetSnapshot(), r => r.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Without_an_error_the_early_message_is_sought_back_once_and_the_result_returned()
    {
        var consumer = ScriptedConsumer.Create(consume: call => call == 1 ? Early : null, assignment: [Early.TopicPartition]);
        var job = new TaskCompletionSource<int>();

        var run = RunAsync(consumer, () => job.Task);
        await UntilAsync(() => ScriptedConsumer.Of(consumer).Seeks.Count >= 1);
        job.SetResult(7);

        Assert.Equal(7, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        var fake = ScriptedConsumer.Of(consumer);
        Assert.Equal([Early], fake.Seeks);
        Assert.Equal([Early.TopicPartition], Assert.Single(fake.Resumed));
    }

    [Fact]
    public async Task Work_that_throws_before_its_first_await_still_resumes_the_partitions()
    {
        var consumer = ScriptedConsumer.Create(consume: _ => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync<bool>(
            consumer, () => throw new InvalidOperationException()).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Single(ScriptedConsumer.Of(consumer).Resumed);
    }

    // A consumer whose polls, seeks and pauses follow a script keyed by call number (a seek's also by its
    // target), recording what it is asked. Any call it does not script is unexpected.
    public class ScriptedConsumer : DispatchProxy
    {
        private Func<int, TopicPartitionOffset?> consume = _ => null;
        private Func<int, bool> seek = _ => true;
        private Func<TopicPartitionOffset, bool> seekTo = _ => true;

        // What a resume does: the default lets it through.
        public Func<bool> ResumeScript { get; set; } = () => true;
        private Func<int, bool> pause = _ => true;
        private volatile List<TopicPartition> assignment = [];
        private int consumes;
        private int pauses;

        public ConcurrentQueue<TopicPartitionOffset> Seeks { get; } = new();

        public ConcurrentQueue<List<TopicPartition>> Resumed { get; } = new();

        public int Consumes => Volatile.Read(ref consumes);

        // Replaced whole rather than changed in place, since the helper reads it on another thread.
        public void Revoke() => assignment = [];

        public static IConsumer<string, string> Create(
            Func<int, TopicPartitionOffset?> consume, Func<int, bool>? seek = null, Func<int, bool>? pause = null,
            List<TopicPartition>? assignment = null, Func<TopicPartitionOffset, bool>? seekTo = null)
        {
            var proxy = Create<IConsumer<string, string>, ScriptedConsumer>();
            var fake = Of(proxy);
            fake.consume = consume;
            fake.seek = seek ?? (_ => true);
            fake.seekTo = seekTo ?? (_ => true);
            fake.pause = pause ?? (_ => true);
            fake.assignment = assignment ?? [];
            return proxy;
        }

        public static ScriptedConsumer Of(IConsumer<string, string> proxy) => (ScriptedConsumer)(object)proxy;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_" + nameof(IConsumer<string, string>.Assignment):
                    return new List<TopicPartition>(assignment);
                case nameof(IConsumer<string, string>.Pause):
                    pause(Interlocked.Increment(ref pauses));
                    return null;
                case nameof(IConsumer<string, string>.Resume):
                    Resumed.Enqueue([.. (IEnumerable<TopicPartition>)args![0]!]);
                    ResumeScript();
                    return null;
                case nameof(IConsumer<string, string>.Consume):
                    Thread.Sleep(1);
                    return consume(Interlocked.Increment(ref consumes)) is { } offset
                        ? new ConsumeResult<string, string> { TopicPartitionOffset = offset, Message = new Message<string, string>() }
                        : null;
                case nameof(IConsumer<string, string>.Seek):
                    var target = (TopicPartitionOffset)args![0]!;
                    Seeks.Enqueue(target);
                    seek(Seeks.Count);
                    seekTo(target);
                    return null;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }
}
