using Condux.Core.FixEngine;
using Condux.Telemetry;
using Condux.Tests.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Condux.Conductor.Tests;

// The fix agent's spans go to a project's own traces endpoint. These run the real exporter against a real
// socket, since a stub would only replay what we assume the exporter sends.
public class AgentTraceExportTests
{
    [Theory]
    [InlineData("https://abc123@ingest.example.com/0190aaaa-bbbb", "https://ingest.example.com/api/0190aaaa-bbbb/v1/traces", "abc123")]
    [InlineData("http://k@localhost:9010/p1/", "http://localhost:9010/api/p1/v1/traces", "k")]
    public void A_DSN_names_the_relay_route_and_the_key(string dsn, string endpoint, string key)
    {
        Assert.True(AgentTraceExport.TryToTarget(dsn, out var found, out var foundKey));
        Assert.Equal(endpoint, found.ToString());
        Assert.Equal(key, foundKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a dsn")]
    [InlineData("ftp://k@host/p")]
    [InlineData("https://host/p")]
    [InlineData("https://user:pass@host/p")]
    [InlineData("https://k@host")]
    [InlineData("https://k@host/a/b")]
    [InlineData("https://a%2Cx-evil%3Dy@host/p")]
    [InlineData("https://a%20b@host/p")]
    public void A_DSN_that_does_not_name_a_project_and_a_key_is_refused(string dsn) =>
        Assert.False(AgentTraceExport.TryToTarget(dsn, out _, out _));

    [Fact]
    public async Task A_failed_run_reaches_the_project_as_a_protobuf_export_with_the_key()
    {
        using var receiver = LoopbackHttpReceiver.Start("/api/proj/v1/");
        var dsn = receiver.Url.Replace("http://", "http://secretkey@", StringComparison.Ordinal).Replace("/api/proj/v1/", "/proj");
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration[AgentTraceExport.DsnVariable] = dsn;
        builder.AddConduxAgentTraces("condux-conductor", AgentTelemetry.SourceName);
        using var host = builder.Build();
        var next = receiver.NextRequestAsync();

        await host.StartAsync();
        await Assert.ThrowsAsync<FixFailedException>(() => AgentTelemetry.InRunAsync<int>(
            () => throw new FixFailedException(FixFailureReason.NoUsableFix, "x"), default));
        await host.StopAsync(); // disposing the provider flushes the batch

        var request = await next.WaitAsync(TimeSpan.FromSeconds(3)); // the batch timer waits 5 s, so only the flush on stop gets it here
        Assert.Equal("POST", request.Method);
        Assert.Equal("application/x-protobuf", request.ContentType);
        Assert.Equal("secretkey", request.Headers["x-condux-auth"]);
        Assert.Contains("invoke_agent condux-conductor", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_malformed_DSN_leaves_the_service_running_without_the_export()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration[AgentTraceExport.DsnVariable] = "garbage";
        builder.AddConduxAgentTraces("condux-conductor", AgentTelemetry.SourceName);
        using var host = builder.Build();

        await host.StartAsync();
        await host.StopAsync();

        Assert.DoesNotContain(host.Services.GetServices<IHostedService>(), s => s.GetType().Name == "AgentTraceExporter");
    }
}
