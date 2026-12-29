using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Condux.Sdk.Tests;

/// <summary>
/// Work that outlives the request it was created in. A timer, a thread or an unawaited task captures the
/// ExecutionContext it was created in, request scope included, so its callbacks keep the request's values
/// after the request ends. Its events then say how long ago the request ended, so the server can tell the
/// request's own follow up work from a shared loop that happened to start inside it.
/// </summary>
[Collection("scope")] // the process-level scope is shared state, so these must not interleave with others
public class RequestScopeLifetimeTests : IDisposable
{
    public void Dispose() => ConduxScope.Clear();

    [Fact]
    public async Task A_timer_created_in_a_request_keeps_its_user_and_says_the_request_ended()
    {
        ConduxScope.Clear();
        var fired = new TaskCompletionSource<ScopeFields>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tick = new SemaphoreSlim(0);
        Timer timer;
        ScopeFields during;
        using (ConduxScope.BeginRequest())
        {
            ConduxScope.SetUser(new ConduxUser { Id = "alice" });
            during = ConduxScope.Fields();
            timer = new Timer(_ =>
            {
                if (tick.Wait(0))
                {
                    fired.TrySetResult(ConduxScope.Fields());
                }
            }, null, 0, 10);
        }

        await Task.Delay(30);
        tick.Release(); // only after the request ended
        var after = await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await timer.DisposeAsync();

        Assert.Null(during.Contexts);
        Assert.Equal("alice", after.User?.Id);
        var scope = after.Contexts![ConduxScope.ScopeContextName];
        Assert.InRange((long)scope["ended_ms_ago"]!, 20, 5000);
        Assert.Matches(new Regex("^[0-9a-f]{16}$"), (string)scope["scope_id"]!);
    }

    // A using and an explicit Dispose: the end is the first one.
    [Fact]
    public async Task Disposing_twice_keeps_the_first_end()
    {
        ConduxScope.Clear();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = ConduxScope.BeginRequest();
        var worker = Task.Run(async () =>
        {
            await read.Task;
            return (long)ConduxScope.Fields().Contexts![ConduxScope.ScopeContextName]["ended_ms_ago"]!;
        });
        scope.Dispose();
        await Task.Delay(50);
        scope.Dispose();
        read.SetResult();

        Assert.True(await worker.WaitAsync(TimeSpan.FromSeconds(5)) >= 40);
    }

    // An ended job scope inside a live request: the job's leftover work says its own scope ended, while the
    // request, still running, carries no such context.
    [Fact]
    public async Task Only_the_scope_that_ended_says_so()
    {
        ConduxScope.Clear();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> leftover;
        using (ConduxScope.BeginRequest())
        {
            using (ConduxScope.BeginRequest())
            {
                ConduxScope.SetUser(new ConduxUser { Id = "job" });
                leftover = Task.Run(async () =>
                {
                    await read.Task;
                    var fields = ConduxScope.Fields();
                    return fields.Contexts?.ContainsKey(ConduxScope.ScopeContextName) == true ? fields.User?.Id : null;
                });
            }

            read.SetResult();
            Assert.Equal("job", await leftover.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Null(ConduxScope.Fields().Contexts);
        }
    }

    // A dispose on another flow restores nothing for the caller; the caller's own Dispose must still leave
    // its flow outside the request.
    [Fact]
    public async Task A_dispose_on_another_flow_still_lets_the_callers_dispose_restore_its_scope()
    {
        ConduxScope.Clear();
        var scope = ConduxScope.BeginRequest();
        await Task.Run(scope.Dispose);
        scope.Dispose();
        ConduxScope.SetTag("after", "yes");

        Task<string?> read;
        using (ExecutionContext.SuppressFlow())
        {
            read = Task.Run(() => ConduxScope.Fields().Tags?.GetValueOrDefault("after"));
        }

        Assert.Equal("yes", await read);
    }

    // Clearing an ended scope drops its values; which scope it is and when its request ended stay.
    [Fact]
    public async Task Clearing_an_ended_scope_keeps_its_end()
    {
        ConduxScope.Clear();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ScopeFields> leftover;
        using (ConduxScope.BeginRequest())
        {
            ConduxScope.SetUser(new ConduxUser { Id = "alice" });
            leftover = Task.Run(async () =>
            {
                await read.Task;
                ConduxScope.Clear();
                return ConduxScope.Fields();
            });
        }

        read.SetResult();
        var fields = await leftover.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(fields.User);
        Assert.True(fields.Contexts?.ContainsKey(ConduxScope.ScopeContextName));
    }

    [Fact]
    public void Outside_any_request_an_event_carries_no_scope_context()
    {
        ConduxScope.Clear();
        ConduxScope.SetTag("service", "billing");

        Assert.Null(ConduxScope.Fields().Contexts);
    }

    // The context's name and keys are the fleet's, in sdks/conformance/scope-context.tsv.
    [Fact]
    public async Task The_scope_context_matches_the_fleet_fixture()
    {
        var rows = ReadFixture();
        Assert.True(rows.Count >= 3, "scope-context.tsv looks truncated");
        var name = rows.Single(row => row[0] == "context")[1];
        var keys = rows.Where(row => row[0] == "key").Select(row => row[1]).OrderBy(key => key).ToList();

        var handler = new BodyRecorder();
        var client = new ConduxClient(new ConduxOptions { Dsn = "http://pub123@relay.test/7", Transport = handler, MaxRetries = 0 });
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task leftover;
        using (ConduxScope.BeginRequest())
        {
            leftover = Task.Run(async () =>
            {
                await read.Task;
                await client.CaptureMessageAsync("after");
            });
        }

        read.SetResult();
        await leftover.WaitAsync(TimeSpan.FromSeconds(5));
        var context = JsonDocument.Parse(handler.Bodies.Single()).RootElement.GetProperty("contexts").GetProperty(name);

        Assert.Equal(ConduxScope.ScopeContextName, name);
        Assert.Equal(keys, context.EnumerateObject().Select(member => member.Name).OrderBy(key => key).ToList());
        Assert.True(context.GetProperty("ended_ms_ago").GetInt64() >= 0);
        Assert.Matches(new Regex("^[0-9a-f]{16}$"), context.GetProperty("scope_id").GetString()!);
    }

    private static List<string[]> ReadFixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "sdks", "conformance", "scope-context.tsv")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return File.ReadAllLines(Path.Combine(dir!.FullName, "sdks", "conformance", "scope-context.tsv"))
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split('\t'))
            .ToList();
    }

    private sealed class BodyRecorder : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> bodies = new();

        public IReadOnlyCollection<string> Bodies => bodies;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bodies.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }
}
