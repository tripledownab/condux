using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Condux.Consumer.Tests;

/// <summary>
/// The drain heartbeat pings at most once a minute, never twice at once, never throws into the drain,
/// and never lets the push URL, which carries the monitor's token, reach a log or a trace.
/// </summary>
public class DrainHeartbeatTests
{
    private const string Token = "s3cretPushToken";
    private static readonly Uri Target = new($"https://monitor.example/api/push/{Token}?status=up");

    /// <summary>Counts the pings, and holds each one until <see cref="Release"/> while
    /// <see cref="Holding"/> is set.</summary>
    private sealed class PushHandler(Func<HttpResponseMessage>? answer = null) : HttpMessageHandler
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public volatile bool Holding;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            if (Holding)
            {
                await Release.Task;
            }

            return answer?.Invoke() ?? new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met within 10 s");
            await Task.Delay(5);
        }
    }

    private static DrainHeartbeat Heartbeat(PushHandler handler, TimeProvider clock, FakeLogger? logger = null) =>
        new(new HttpClient(handler), Target, clock, logger ?? new FakeLogger());

    [Fact]
    public async Task It_pings_at_most_once_a_minute()
    {
        var handler = new PushHandler();
        var clock = new FakeTimeProvider();
        var heartbeat = Heartbeat(handler, clock);

        heartbeat.Beat();
        // Beat reaches the handler before it returns, which is what lets the checks that nothing was
        // sent below read the count at once instead of waiting an arbitrary time for a ping to appear.
        Assert.Equal(1, handler.Count);
        clock.Advance(DrainHeartbeat.Every - TimeSpan.FromSeconds(1));
        heartbeat.Beat();
        Assert.Equal(1, handler.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        heartbeat.Beat();
        await UntilAsync(() => handler.Count == 2);
    }

    [Fact]
    public async Task A_ping_still_in_flight_is_not_sent_again()
    {
        var handler = new PushHandler { Holding = true };
        var clock = new FakeTimeProvider();
        var heartbeat = Heartbeat(handler, clock);

        heartbeat.Beat();
        await UntilAsync(() => handler.Count == 1);
        clock.Advance(DrainHeartbeat.Every * 3);
        heartbeat.Beat();
        Assert.Equal(1, handler.Count);

        handler.Holding = false;
        handler.Release.SetResult();
        await UntilAsync(() =>
        {
            heartbeat.Beat();
            return handler.Count == 2;
        });
    }

    [Fact]
    public async Task With_no_target_nothing_is_sent()
    {
        var handler = new PushHandler();
        var logger = new FakeLogger();
        var heartbeat = new DrainHeartbeat(new HttpClient(handler), null, new FakeTimeProvider(), logger);

        heartbeat.Beat();
        await Task.Yield();

        // Nothing logged either: a send to no address would fail inside HttpClient, never reach the
        // handler, and be logged as a failed ping.
        Assert.Equal(0, handler.Count);
        Assert.Equal(0, logger.Collector.Count);
    }

    [Fact]
    public async Task A_failing_ping_is_logged_without_the_url_and_never_thrown()
    {
        var logger = new FakeLogger();
        var handler = new PushHandler(() => throw new HttpRequestException($"could not reach {Target}"));
        var heartbeat = Heartbeat(handler, new FakeTimeProvider(), logger);

        heartbeat.Beat();

        await UntilAsync(() => logger.Collector.Count == 1);
        Assert.DoesNotContain(Token, logger.LatestRecord.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(HttpRequestException), logger.LatestRecord.Message, StringComparison.Ordinal);
        // Not the exception either: a console logger prints it whole, message and URL included.
        Assert.Null(logger.LatestRecord.Exception);
    }

    [Fact]
    public async Task A_refused_ping_is_logged_with_its_status_and_without_the_url()
    {
        var logger = new FakeLogger();
        var handler = new PushHandler(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        var heartbeat = Heartbeat(handler, new FakeTimeProvider(), logger);

        heartbeat.Beat();

        await UntilAsync(() => logger.Collector.Count == 1);
        Assert.Contains("404", logger.LatestRecord.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, logger.LatestRecord.Message, StringComparison.Ordinal);
    }

    /// <summary>Records every log line an OpenTelemetry logger exports.</summary>
    private sealed class ExportedLogs : BaseProcessor<OpenTelemetry.Logs.LogRecord>
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Lines { get; } = [];

        public override void OnEnd(OpenTelemetry.Logs.LogRecord data) =>
            Lines.Add(data.FormattedMessage ?? data.Body ?? "");
    }

    [Fact]
    public async Task A_refused_ping_reaches_an_opentelemetry_logger()
    {
        // OpenTelemetry's logger drops what is written while instrumentation is suppressed, so this
        // fails if the warning moves back inside the scope that keeps the ping out of traces.
        var exported = new ExportedLogs();
        using var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(logging => logging.AddOpenTelemetry(
            options =>
            {
                options.IncludeFormattedMessage = true;
                options.AddProcessor(exported);
            }));
        var handler = new PushHandler(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        var heartbeat = new DrainHeartbeat(
            new HttpClient(handler), Target, new FakeTimeProvider(), factory.CreateLogger<DrainHeartbeat>());

        heartbeat.Beat();

        await UntilAsync(() => exported.Lines.Any(line => line.Contains("404", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://monitor.example/push/" + Token)]
    [InlineData("/api/push/" + Token)]
    public void A_url_that_is_not_absolute_http_is_refused_at_startup_without_quoting_it(string value)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [DrainHeartbeat.UrlVariable] = value })
            .Build();

        var refused = Assert.Throws<InvalidOperationException>(
            () => DrainHeartbeat.Create(config, new FakeLogger<DrainHeartbeat>()));

        Assert.Contains(DrainHeartbeat.UrlVariable, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unset_url_turns_the_heartbeat_off()
    {
        var heartbeat = DrainHeartbeat.Create(new ConfigurationBuilder().Build(), new FakeLogger<DrainHeartbeat>());

        heartbeat.Beat(); // would throw or send if a target had been read
    }

    /// <summary>Records every finished HTTP client activity.</summary>
    private sealed class Captured : BaseProcessor<Activity>
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Urls { get; } = [];

        public override void OnEnd(Activity data) =>
            Urls.Add(data.GetTagItem("url.full") as string ?? data.DisplayName);
    }

    [Fact]
    public async Task A_ping_leaves_no_trace_while_another_request_does()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var served = new System.Collections.Concurrent.ConcurrentBag<string>();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                var context = await listener.GetContextAsync();
                context.Response.StatusCode = 200;
                context.Response.Close();
                served.Add(context.Request.Url!.AbsolutePath);
            }
        });
        var captured = new Captured();
        using var tracing = OpenTelemetry.Sdk.CreateTracerProviderBuilder()
            .AddHttpClientInstrumentation()
            .AddProcessor(captured)
            .Build();
        var logger = new FakeLogger();
        var ping = new Uri($"http://127.0.0.1:{port}/api/push/{Token}");
        var clock = new FakeTimeProvider();
        var heartbeat = new DrainHeartbeat(new HttpClient(), ping, clock, logger);

        // A second ping is sent only once the first has finished, its trace included, so waiting for two
        // means any trace the first would have left has ended.
        await UntilAsync(() =>
        {
            clock.Advance(DrainHeartbeat.Every);
            heartbeat.Beat();
            return served.Count(path => path == $"/api/push/{Token}") >= 2;
        });
        using var control = new HttpClient();
        using var response = await control.GetAsync($"http://127.0.0.1:{port}/control");
        await UntilAsync(() => captured.Urls.Any(url => url.Contains("/control", StringComparison.Ordinal)));

        var ours = captured.Urls.Where(url => url.Contains($":{port}/", StringComparison.Ordinal)).ToList();
        Assert.Contains(ours, url => url.Contains("/control", StringComparison.Ordinal));
        Assert.DoesNotContain(ours, url => url.Contains(Token, StringComparison.Ordinal));
        Assert.Equal(0, logger.Collector.Count);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
