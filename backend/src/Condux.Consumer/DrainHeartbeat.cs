using System.Net;
using Condux.Core.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenTelemetry;

namespace Condux.Consumer;

/// <summary>
/// Tells an external push monitor that the drain loop is still turning. The loop calls <see cref="Beat"/>
/// at the end of each pass that did not throw, idle passes included, so the pings stop when the loop is
/// held by a failing flush (<see cref="FlushHolding"/>), wedged, failing on every pass or gone, and the
/// monitor alerts on their absence. Nothing else reports a hold from outside: the consumer's own
/// self-report travels through the relay onto the topic the hold has paused.
///
/// <para>What it does not see: an unreachable broker, since a poll then returns nothing rather than
/// throwing (the relay's readiness covers the broker), and a ClickHouse outage before a batch needs
/// flushing, since only a flush can hold.</para>
///
/// <para>Off unless <see cref="UrlVariable"/> is set. A push URL carries the monitor's token, so the URL
/// is never logged, and the request is kept out of traces, which record its path.</para>
/// </summary>
public sealed class DrainHeartbeat(HttpClient? http, Uri? target, TimeProvider clock, ILogger logger)
{
    /// <summary>The variable naming the push URL. Unset or empty turns the heartbeat off.</summary>
    public const string UrlVariable = "CONDUX_CONSUMER_HEARTBEAT_URL";

    /// <summary>The most often a ping is sent, however fast the loop turns.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    private long? _lastSent;
    private Task _inFlight = Task.CompletedTask;

    /// <summary>Builds the heartbeat from <see cref="UrlVariable"/>, refusing a value that is not an
    /// absolute http(s) URL at startup rather than failing every ping. The value is not quoted, since it
    /// holds the token.</summary>
    public static DrainHeartbeat Create(IConfiguration config, ILogger<DrainHeartbeat> logger)
    {
        var value = config[UrlVariable];
        if (string.IsNullOrWhiteSpace(value))
        {
            return new DrainHeartbeat(null, null, TimeProvider.System, logger);
        }

        if (!HttpUrls.IsAbsoluteHttp(value))
        {
            throw new InvalidOperationException($"{UrlVariable} must be an absolute http or https URL.");
        }

        // Not from IHttpClientFactory, whose default logging writes each request's URL, token included.
        // A pooled lifetime so a long-running process follows the monitor's DNS.
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        return new DrainHeartbeat(http, new Uri(value), TimeProvider.System, logger);
    }

    /// <summary>Sends a ping if one is due and none is in flight. Never waits for it and never throws,
    /// so a slow or failing monitor costs the drain nothing.</summary>
    public void Beat()
    {
        if (http is null || target is null || !_inFlight.IsCompleted)
        {
            return;
        }

        var now = clock.GetTimestamp();
        if (_lastSent is { } last && clock.GetElapsedTime(last, now) < Every)
        {
            return;
        }

        _lastSent = now;
        _inFlight = SendAsync(http, target);
    }

    private async Task SendAsync(HttpClient client, Uri url)
    {
        HttpStatusCode status;
        try
        {
            status = await SendUntracedAsync(client, url);
        }
        catch (Exception ex)
        {
            // The type only, and not the exception: its message can carry the URL.
            logger.LogWarning("drain heartbeat failed: {Error}", ex.GetType().Name);
            return;
        }

        // Logged outside the suppression scope, which OpenTelemetry's logger also honours.
        if ((int)status is < 200 or > 299)
        {
            logger.LogWarning("drain heartbeat refused with status {Status}", (int)status);
        }
    }

    // Kept out of traces: the HttpClient instrumentation records the URL's path, which holds the token.
    private static async Task<HttpStatusCode> SendUntracedAsync(HttpClient client, Uri url)
    {
        using var untraced = SuppressInstrumentationScope.Begin();
        using var response = await client.GetAsync(url);
        return response.StatusCode;
    }
}
