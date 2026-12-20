// What belongs here: sending the fix agent's own spans to a Condux project, and nothing about the other signals.
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Condux.Telemetry;

/// <summary>
/// Condux on Condux for the fix agent: exports the spans of one named source to a project's own OTLP traces
/// endpoint, so a failing Conductor run becomes an issue like any customer's failing agent. Opt-in via
/// <c>CONDUX_AGENT_TRACES_DSN</c>, a DSN of the project that should receive them. It is a provider of its own
/// beside <see cref="TelemetryExtensions.AddConduxTelemetry"/>, because that one sends everything to the
/// operator's collector and this sends one source to a project, which no single exporter setup does. Only the
/// named source is listened to, so no HTTP client span or runtime metric leaves for the project. Nothing here
/// throws into the host: a malformed DSN is logged and the service runs on without it.
/// </summary>
public static class AgentTraceExport
{
    public const string DsnVariable = "CONDUX_AGENT_TRACES_DSN";

    private const int ShutdownTimeoutMs = 3000;

    public static void AddConduxAgentTraces(
        this IHostApplicationBuilder builder, string serviceName, string sourceName)
    {
        var dsn = builder.Configuration[DsnVariable];
        if (string.IsNullOrWhiteSpace(dsn))
        {
            return;
        }

        if (!TryToTarget(dsn, out var endpoint, out var key))
        {
            Console.Error.WriteLine(
                $"{DsnVariable} is malformed, so this service will not export its agent traces.");
            return;
        }

        var environment = builder.Configuration["CONDUX_ENVIRONMENT"] ?? builder.Environment.EnvironmentName;
        var release = builder.Configuration["CONDUX_RELEASE"];
        builder.Services.AddSingleton<IHostedService>(
            new AgentTraceExporter(serviceName, sourceName, endpoint, key, environment, release));
    }

    /// <summary>The traces endpoint and key a DSN names: <c>scheme://key@host[:port]/project-id</c> becomes
    /// <c>scheme://host[:port]/api/project-id/v1/traces</c>, the route the relay serves.</summary>
    public static bool TryToTarget(string dsn, out Uri endpoint, out string key)
    {
        endpoint = null!;
        key = "";
        if (!Uri.TryCreate(dsn.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(uri.UserInfo)
            || uri.UserInfo.Contains(':')
            || uri.AbsolutePath.Trim('/') is not { Length: > 0 } project
            || project.Contains('/'))
        {
            return false;
        }

        // The key rides a comma separated header list, so one that could add a second header is refused.
        var unescaped = Uri.UnescapeDataString(uri.UserInfo);
        if (unescaped.Any(c => c is ',' or '=' || char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return false;
        }

        key = unescaped;
        endpoint = new Uri($"{uri.Scheme}://{uri.Authority}/api/{project}/v1/traces");
        return true;
    }

    private sealed class AgentTraceExporter(
        string serviceName, string sourceName, Uri endpoint, string key, string environment, string? release)
        : IHostedService
    {
        private TracerProvider? provider;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            var resource = ResourceBuilder.CreateEmpty()
                .AddService(serviceName, serviceVersion: release)
                .AddAttributes([new KeyValuePair<string, object>("deployment.environment", environment)]);
            provider = OpenTelemetry.Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(resource)
                .AddSource(sourceName)
                .AddOtlpExporter(options =>
                {
                    options.Endpoint = endpoint;
                    options.Protocol = OtlpExportProtocol.HttpProtobuf;
                    options.Headers = $"x-condux-auth={key}";
                })
                .Build();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            // Bounded, since an unreachable endpoint would otherwise hold shutdown for the exporter's own
            // timeout. Shutdown flushes what the batch still holds, so the last run's spans are not lost.
            provider?.Shutdown(ShutdownTimeoutMs);
            provider?.Dispose();
            return Task.CompletedTask;
        }
    }
}
