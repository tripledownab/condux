using System.Diagnostics;
using Condux.Core.FixEngine;
using Xunit;

namespace Condux.Core.Tests;

// The spans of a fix run. A listener is process wide, so each test opens its own root span and keeps only the
// spans in that root's trace: other tests running at the same time in this process produce spans too.
public class AgentTelemetryTests
{
    private const string Sentinel = "SENTINEL-customer-code-xyzzy";

    private sealed class Capture : IDisposable
    {
        private readonly ActivitySource rootSource = new("Condux.Core.Tests.Root");
        private readonly ActivityListener listener;
        private readonly Activity root;
        private ActivityTraceId rootTrace;

        public List<Activity> Spans { get; } = [];

        public Capture()
        {
            listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name is AgentTelemetry.SourceName or "Condux.Core.Tests.Root",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a =>
                {
                    lock (Spans)
                    {
                        if (a.TraceId == rootTrace && a != root)
                        {
                            Spans.Add(a);
                        }
                    }
                },
            };
            ActivitySource.AddActivityListener(listener);
            root = rootSource.StartActivity("test root")!;
            rootTrace = root.TraceId;
        }

        public Activity Single(string operation) =>
            Spans.Single(s => (string?)s.GetTagItem("gen_ai.operation.name") == operation);

        public void Dispose()
        {
            root.Dispose();
            listener.Dispose();
            rootSource.Dispose();
        }
    }

    private sealed class ScriptedConversation(params AgentTurn[] turns) : IAgentConversation
    {
        private int index;

        public Task<AgentTurn> NextAsync(
            IReadOnlyList<AgentToolResult> results, CancellationToken cancellationToken = default) =>
            Task.FromResult(turns[Math.Min(index++, turns.Length - 1)]);
    }

    private static AgentToolCall Call(string name, params (string Key, string Value)[] arguments) =>
        new(Guid.NewGuid().ToString("N"), name, arguments.ToDictionary(a => a.Key, a => a.Value));

    [Fact]
    public async Task A_run_a_model_call_and_a_tool_are_named_by_the_GenAI_conventions()
    {
        using var capture = new Capture();

        await AgentTelemetry.InRunAsync(
            () => AgentTelemetry.InModelCallAsync(
                "anthropic", "model-x",
                () => AgentTelemetry.InToolCallAsync(AgentToolNames.ReadFile, () => Task.FromResult(1), default),
                default),
            default);

        var run = capture.Single("invoke_agent");
        var chat = capture.Single("chat");
        var tool = capture.Single("execute_tool");
        Assert.Equal("invoke_agent condux-conductor", run.DisplayName);
        Assert.Equal("condux-conductor", run.GetTagItem("gen_ai.agent.name"));
        Assert.Equal("chat model-x", chat.DisplayName);
        Assert.Equal("anthropic", chat.GetTagItem("gen_ai.provider.name"));
        Assert.Equal("model-x", chat.GetTagItem("gen_ai.request.model"));
        Assert.Equal("execute_tool read_file", tool.DisplayName);
        Assert.Equal(run.SpanId, chat.ParentSpanId);
        Assert.Equal(chat.SpanId, tool.ParentSpanId);
        Assert.All(capture.Spans, s => Assert.Equal(ActivityStatusCode.Unset, s.Status));
    }

    [Fact]
    public async Task A_tool_name_the_model_invented_is_not_used_as_a_span_value()
    {
        using var capture = new Capture();

        await AgentTelemetry.InToolCallAsync(Sentinel, () => Task.FromResult(1), default);

        var tool = capture.Single("execute_tool");
        Assert.Equal("unknown", tool.GetTagItem("gen_ai.tool.name"));
        Assert.DoesNotContain(Sentinel, tool.DisplayName);
    }

    [Fact]
    public async Task A_model_name_an_org_chose_is_bounded()
    {
        using var capture = new Capture();

        await AgentTelemetry.InModelCallAsync("anthropic", new string('m', 5000), () => Task.FromResult(1), default);

        var chat = capture.Single("chat");
        Assert.True(((string)chat.GetTagItem("gen_ai.request.model")!).Length <= 100);
        Assert.True(chat.DisplayName.Length <= 200);
    }

    [Fact]
    public async Task A_failure_carries_a_closed_error_type_and_never_the_exception_text()
    {
        using var capture = new Capture();

        await Assert.ThrowsAsync<FixFailedException>(() => AgentTelemetry.InModelCallAsync<int>(
            "anthropic", "m", () => throw new FixFailedException(FixFailureReason.NoUsableFix, Sentinel), default));

        var chat = capture.Single("chat");
        Assert.Equal(ActivityStatusCode.Error, chat.Status);
        Assert.Equal(nameof(FixFailureReason.NoUsableFix), chat.GetTagItem("error.type"));
        Assert.DoesNotContain(Sentinel, chat.StatusDescription);
        Assert.All(chat.TagObjects, t => Assert.DoesNotContain(Sentinel, t.Value?.ToString()));
    }

    [Fact]
    public async Task A_timeout_is_a_failure_but_a_cancellation_the_caller_asked_for_is_not()
    {
        using var capture = new Capture();
        using var cts = new CancellationTokenSource();

        // HttpClient reports its own timeout as a cancellation while the caller's token is still live.
        await Assert.ThrowsAsync<TaskCanceledException>(() => AgentTelemetry.InModelCallAsync<int>(
            "anthropic", "timed-out", () => throw new TaskCanceledException(), cts.Token));
        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => AgentTelemetry.InModelCallAsync<int>(
            "anthropic", "stopped", () => throw new OperationCanceledException(cts.Token), cts.Token));

        Assert.Equal(ActivityStatusCode.Error, capture.Spans.Single(s => s.DisplayName == "chat timed-out").Status);
        Assert.Equal(ActivityStatusCode.Unset, capture.Spans.Single(s => s.DisplayName == "chat stopped").Status);
    }

    [Fact]
    public async Task A_loop_run_spans_each_tool_and_a_tool_result_reporting_an_error_is_not_a_failure()
    {
        using var capture = new Capture();
        var workspace = new InMemoryWorkspace(new Dictionary<string, string> { ["src/a.ts"] = Sentinel });
        var conversation = new ScriptedConversation(
            AgentTurn.Calls([Call(AgentToolNames.ReadFile, ("path", "src/missing.ts"))]),
            AgentTurn.Calls([Call(AgentToolNames.ReadFile, ("path", "src/a.ts"))]),
            AgentTurn.Calls([Call(AgentToolNames.WriteFile, ("path", "src/a.ts"), ("contents", "fixed"))]),
            AgentTurn.Answer("done"));

        await new AgentLoop(conversation, workspace).RunAsync();

        var tools = capture.Spans.Where(s => s.DisplayName.StartsWith("execute_tool")).ToList();
        Assert.Equal(3, tools.Count);
        Assert.All(tools, t => Assert.Equal(ActivityStatusCode.Unset, t.Status));
        Assert.All(capture.Spans, s => Assert.All(
            s.TagObjects, t => Assert.DoesNotContain(Sentinel, t.Value?.ToString())));
    }
}
