using System.Net;
using System.Reflection;
using Condux.Storage.ClickHouse;
using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Condux.Consumer.Tests;

/// <summary>
/// A failed flush holds the drain, partitions paused, until a flush succeeds, so the backlog waits on
/// the broker rather than in the batch's buffers.
///
/// <para>Each test runs the hold on the thread pool, as the worker's host does. The hold polls the
/// consumer in a blocking loop, as librdkafka's Consume blocks, and under xunit's synchronization
/// context the retry it waits for would queue behind that loop and never run.</para>
/// </summary>
public class FlushHoldingTests
{
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(10);

    /// <summary>Fails every insert while <see cref="Failing"/> is set, and only inserts into
    /// <see cref="FailingTable"/> while that is; counts the rows that land, by table.</summary>
    private sealed class OutageHandler : HttpMessageHandler
    {
        public volatile bool Failing;

        public volatile string? FailingTable;

        public System.Collections.Concurrent.ConcurrentDictionary<string, int> Written { get; } = new();

        public int RowsWritten => Written.Values.Sum();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var table = Uri.UnescapeDataString(request.RequestUri!.Query).Split("INTO ")[1].Split(' ')[0];
            if (Failing || table == FailingTable)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            var rows = (await request.Content!.ReadAsStringAsync(cancellationToken))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            Written.AddOrUpdate(table, rows, (_, n) => n + rows);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>Holds no messages: counts pauses and resumes, and answers every poll with nothing.</summary>
    public class IdleConsumer : DispatchProxy
    {
        public int Pauses;

        public int Resumes;

        public static IConsumer<string, string> Create() => Create<IConsumer<string, string>, IdleConsumer>();

        public static IdleConsumer Of(IConsumer<string, string> proxy) => (IdleConsumer)(object)proxy;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_" + nameof(IConsumer<string, string>.Assignment):
                    return new List<TopicPartition>();
                case nameof(IConsumer<string, string>.Pause):
                    Interlocked.Increment(ref Pauses);
                    return null;
                case nameof(IConsumer<string, string>.Resume):
                    Interlocked.Increment(ref Resumes);
                    return null;
                case nameof(IConsumer<string, string>.Consume):
                    Thread.Sleep(1);
                    return null;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }

    private static (ClickHouseBatch Batch, OutageHandler Handler, List<Exception> Reported) Build()
    {
        var handler = new OutageHandler();
        HttpClient Client() => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://clickhouse") };
        var reported = new List<Exception>();
        var batch = new ClickHouseBatch(
            new ClickHouseEventWriter(Client()), new ClickHouseIssueStatsWriter(Client()),
            new ClickHouseReleaseModuleWriter(Client()), new ClickHouseSessionWriter(Client()), NullLogger.Instance,
            reported.Add);
        batch.AddStats(ClickHouseIssueStatsWriter.ToRow("7", 1, DateTimeOffset.UnixEpoch));
        batch.AddEvent(new EventRow("7", 1, "a", 1788436800000, "error", "javascript", "production", "1.4.2",
            "", "", "boom", "Error", "boom", "fp", [], "{}", 90, "", 1788436800000));
        batch.AddReceived(ClickHouseIssueStatsWriter.ToReceivedRow("7", 1, DateTimeOffset.UnixEpoch));
        return (batch, handler, reported);
    }

    [Fact]
    public async Task A_flush_that_lands_takes_no_hold()
    {
        var (batch, handler, reported) = Build();
        var consumer = IdleConsumer.Create();

        await Task.Run(() => FlushHolding.FlushOrHoldAsync(consumer, batch, NullLogger.Instance, reported.Add, Quick, CancellationToken.None));

        Assert.Equal(3, handler.RowsWritten);
        Assert.Equal(0, IdleConsumer.Of(consumer).Pauses);
        Assert.Empty(reported);
    }

    [Fact]
    public async Task A_failed_flush_holds_the_drain_until_a_flush_lands_then_takes_events_again()
    {
        var (batch, handler, reported) = Build();
        handler.Failing = true;
        var consumer = IdleConsumer.Create();

        var held = Task.Run(() => FlushHolding.FlushOrHoldAsync(consumer, batch, NullLogger.Instance, reported.Add, Quick, CancellationToken.None));
        // Several retries fail meanwhile, and the drain stays held through all of them.
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.False(held.IsCompleted);
        Assert.Equal(1, IdleConsumer.Of(consumer).Pauses);
        Assert.Single(reported);

        handler.Failing = false;
        await held.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(3, handler.RowsWritten);
        Assert.Equal(1, IdleConsumer.Of(consumer).Resumes);
        Assert.Single(reported);
    }

    [Fact]
    public async Task A_shutdown_ends_a_hold_and_resumes_the_partitions()
    {
        var (batch, handler, reported) = Build();
        handler.Failing = true;
        var consumer = IdleConsumer.Create();
        using var stopping = new CancellationTokenSource();

        var held = Task.Run(() => FlushHolding.FlushOrHoldAsync(consumer, batch, NullLogger.Instance, reported.Add, Quick, stopping.Token));
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, IdleConsumer.Of(consumer).Resumes);
        Assert.Equal(0, handler.RowsWritten);
    }

    // Stats land and the events do not: the hold writes the events once it can, and the stats, a sum,
    // are never sent again.
    [Fact]
    public async Task A_hold_after_the_stats_landed_writes_the_events_once_and_never_resends_the_stats()
    {
        var (batch, handler, reported) = Build();
        handler.FailingTable = "condux.events";
        var consumer = IdleConsumer.Create();

        var held = Task.Run(() => FlushHolding.FlushOrHoldAsync(consumer, batch, NullLogger.Instance, reported.Add, Quick, CancellationToken.None));
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.False(held.IsCompleted);

        handler.FailingTable = null;
        await held.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, handler.Written["condux.issue_stats_1h"]);
        Assert.Equal(1, handler.Written["condux.events"]);
        Assert.Equal(1, handler.Written["condux.issue_received_1h"]);
    }

    // The receipt rollup and the module inventory are written after the ingest tables so that they cannot
    // stall it: their failure is reported and their rows wait for the next flush, with no hold.
    [Fact]
    public async Task A_failure_after_the_stats_and_events_landed_takes_no_hold()
    {
        var (batch, handler, reported) = Build();
        handler.FailingTable = "condux.issue_received_1h";
        var consumer = IdleConsumer.Create();

        await Task.Run(() => FlushHolding.FlushOrHoldAsync(consumer, batch, NullLogger.Instance, reported.Add, Quick, CancellationToken.None))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, IdleConsumer.Of(consumer).Pauses);
        Assert.Single(reported);
        Assert.True(batch.ShouldFlush(idle: true));
    }

    [Fact]
    public async Task A_hold_ends_once_the_stats_and_events_land_even_while_a_later_table_still_fails()
    {
        var (batch, handler, reported) = Build();
        handler.Failing = true;
        var consumer = IdleConsumer.Create();

        var held = Task.Run(() => FlushHolding.FlushOrHoldAsync(consumer, batch, NullLogger.Instance, reported.Add, Quick, CancellationToken.None));
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        handler.FailingTable = "condux.issue_received_1h";
        handler.Failing = false;
        await held.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, IdleConsumer.Of(consumer).Resumes);
        Assert.False(batch.HoldsIngestRows);
        Assert.True(batch.ShouldFlush(idle: true));
    }
}
