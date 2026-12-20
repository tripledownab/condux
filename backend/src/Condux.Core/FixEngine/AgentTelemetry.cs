using System.Diagnostics;

namespace Condux.Core.FixEngine;

/// <summary>
/// The spans of a fix run, named by the OpenTelemetry GenAI conventions so Condux's own trace ingest reads
/// them like any agent's: <c>invoke_agent</c> around a run, <c>chat</c> around each model call and
/// <c>execute_tool</c> around each tool the loop runs. One <see cref="ActivitySource"/>, shared by the hosted
/// Conductor and a customer's runner because both run the same loop. Nothing listens until a host adds the
/// source to a tracer, so a runner that does not is unaffected.
///
/// A span carries only what is ours: the operation, the provider, the model name, a tool name from our own
/// fixed set and, on failure, a closed vocabulary error type. Never a prompt, a file, a tool argument or
/// result, or an exception message: our prompts carry customer code, and the model's and the provider's
/// own words can quote it. The failure text stays where it already goes, in the run's audit trail.
///
/// A failure here means the run, the call or the tool broke, not that the model made a mistake the loop
/// recovers from. A tool that reports a wrong path or a failing test run back to the model is a normal step
/// and leaves its span unmarked.
/// </summary>
public static class AgentTelemetry
{
    /// <summary>The source's name, which a host adds to its tracer. The telemetry setup adds every source
    /// named under <c>Condux.</c>, so this one needs no edit there.</summary>
    public const string SourceName = "Condux.Agent";

    /// <summary>What a run's own span names as the agent, so its issues group under one name.</summary>
    public const string AgentName = "condux-conductor";

    private static readonly ActivitySource Source = new(SourceName);

    // A model name comes from an org's own provider configuration, so it is bounded like any other outside text.
    private const int MaxModelNameLength = 100;

    // Tool names come from the model, so a name outside our set is never used as a span's value.
    private static readonly HashSet<string> KnownTools =
    [
        AgentToolNames.ListFiles, AgentToolNames.ReadFile, AgentToolNames.WriteFile,
        AgentToolNames.RunCommand, AgentToolNames.Finish,
    ];

    /// <summary>Runs <paramref name="work"/> inside a span for one fix run.</summary>
    public static Task<T> InRunAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken) =>
        Trace(
            Start($"invoke_agent {AgentName}", ActivityKind.Internal, "invoke_agent", ("gen_ai.agent.name", AgentName)),
            work, cancellationToken);

    /// <summary>Runs <paramref name="call"/> inside a span for one model call.</summary>
    public static Task<T> InModelCallAsync<T>(
        string provider, string model, Func<Task<T>> call, CancellationToken cancellationToken)
    {
        var name = model.Length > MaxModelNameLength ? model[..MaxModelNameLength] : model;
        return Trace(
            Start(
                $"chat {name}", ActivityKind.Client, "chat",
                ("gen_ai.provider.name", provider), ("gen_ai.request.model", name)),
            call, cancellationToken);
    }

    /// <summary>Runs <paramref name="tool"/> inside a span for one tool the loop executes.</summary>
    public static Task<T> InToolCallAsync<T>(string toolName, Func<Task<T>> tool, CancellationToken cancellationToken)
    {
        var name = KnownTools.Contains(toolName) ? toolName : "unknown";
        return Trace(
            Start($"execute_tool {name}", ActivityKind.Internal, "execute_tool", ("gen_ai.tool.name", name)),
            tool, cancellationToken);
    }

    private static Activity? Start(
        string name, ActivityKind kind, string operation, params (string Key, string Value)[] tags)
    {
        var span = Source.StartActivity(name, kind);
        if (span is null)
        {
            return null; // nothing is listening
        }

        span.SetTag("gen_ai.operation.name", operation);
        foreach (var (key, value) in tags)
        {
            span.SetTag(key, value);
        }

        return span;
    }

    private static async Task<T> Trace<T>(Activity? span, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        using (span)
        {
            try
            {
                return await work();
            }
            catch (Exception error)
            {
                MarkFailed(span, error, cancellationToken);
                throw;
            }
        }
    }

    /// <summary>Marks a span failed with a type from a closed set: the run's failure reason when the
    /// exception has one, else the exception's own type name. A cancellation the caller asked for, the host
    /// stopping or a lease lost, is not a failure of the work and leaves the span as it is. A cancellation
    /// the caller did not ask for is an HttpClient timeout, which is one, so the token is what tells them
    /// apart.</summary>
    private static void MarkFailed(Activity? span, Exception error, CancellationToken cancellationToken)
    {
        if (span is null || (error is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            return;
        }

        var reason = FixFailures.Classify(error);
        var type = reason == FixFailureReason.Unknown ? error.GetType().Name : reason.ToString();
        span.SetTag("error.type", type);
        span.SetStatus(ActivityStatusCode.Error, type);
    }
}
