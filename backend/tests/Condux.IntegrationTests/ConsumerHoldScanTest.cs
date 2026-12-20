using Condux.IntegrationTests.Fixtures;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// The drain loop flushes only through FlushHolding, and takes events only through ConsumerPolling's
/// explicit offset store. Both are unit tested, but nothing runs the drain loop itself, so a loop that
/// went back to flushing directly would grow its buffers through an outage again, and one that went back
/// to librdkafka's automatic offset store would commit an event it had handed back during a hold, with
/// every test green. It also pings its heartbeat, which DrainHeartbeatTests cover, so a loop that dropped
/// the ping would leave the monitor alerting on a healthy drain. A scan, because the loop needs a broker,
/// Postgres and ClickHouse to run.
/// </summary>
public class ConsumerHoldScanTest
{
    private static List<string> CodeLines() =>
        File.ReadAllLines(Path.Combine(RepoFiles.FindRoot(), "backend", "src", "Condux.Consumer", "ConsumerWorker.cs"))
            .Select(line => line.Trim())
            .Where(line => !line.StartsWith("//", StringComparison.Ordinal))
            .ToList();

    [Theory]
    [InlineData("ConsumerPolling.CreateConfig(")]
    [InlineData("ConsumerPolling.ConsumeAndStore(consumer,")]
    [InlineData("FlushHolding.FlushOrHoldAsync(")]
    [InlineData("heartbeat.Beat();")]
    public void The_drain_loop_goes_through(string call) =>
        Assert.Contains(CodeLines(), line => line.Contains(call, StringComparison.Ordinal));

    [Theory]
    [InlineData("batch.FlushAsync(")]
    [InlineData("consumer.Consume(")]
    [InlineData("new ConsumerConfig")]
    public void The_drain_loop_never_calls_directly(string call) =>
        Assert.DoesNotContain(CodeLines(), line => line.Contains(call, StringComparison.Ordinal));
}
