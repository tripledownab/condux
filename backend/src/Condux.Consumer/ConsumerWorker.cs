using System.Globalization;
using System.Linq;
using Condux.Core.Events;
using Condux.Core.Grouping;
using Condux.Core.Sampling;
using Condux.Messaging;
using Condux.Notifications;
using Condux.Storage.ClickHouse;
using Condux.Storage.Postgres;
using Condux.Telemetry;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Condux.Consumer;

/// <summary>
/// The ingest consumer: drains the Redpanda events topic, fingerprints each event,
/// upserts the grouped issue in Postgres, and batch-inserts the raw event into
/// ClickHouse. On a new or regressed issue it also fires the project's alert rules
/// (best-effort, via <see cref="AlertDispatcher"/>). Resilient — a transient
/// consume/store error is logged and retried, never crashing the worker.
/// </summary>
public sealed class ConsumerWorker(
    IConfiguration config, ILogger<ConsumerWorker> logger, IHttpClientFactory httpClientFactory,
    AlertDispatcher alertDispatcher, AutoFixDispatcher autoFixDispatcher, AutoTicketDispatcher autoTicketDispatcher,
    ConduxSelfReporter selfReport, DrainHeartbeat heartbeat, EventGrouping grouper)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => RunAsync(stoppingToken), stoppingToken);

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        var bootstrap = config["CONDUX_KAFKA_BOOTSTRAP"] ?? "localhost:9092";
        var topic = config["CONDUX_KAFKA_TOPIC"] ?? "events";
        // Datastore connections come from the environment — never hardcode credentials, even for dev
        // (dev values are supplied by docker-compose). Missing config fails fast with a clear message.
        var pgConn = config.Require("CONDUX_POSTGRES");

        // Per-issue storage sampling: always keep the first N raw events of every issue,
        // then 1-in-M of the repeats. The issue counter (Postgres) still counts every event —
        // only redundant raw-event storage (ClickHouse) is shed. Set SAMPLE_EVERY<=1 to disable.
        var keepFirst = long.TryParse(config["CONDUX_SAMPLE_KEEP_FIRST"], out var kf) ? kf : 50;
        var sampleEvery = long.TryParse(config["CONDUX_SAMPLE_EVERY"], out var se) ? se : 20;
        var sampler = new IssueSampler(keepFirst, sampleEvery);

        await KafkaTopics.EnsureAsync(bootstrap, topic, logger, stoppingToken);

        var issues = new IssueRepository(pgConn);
        // Live dashboard badges (ADR-0030): nudges a project's SSE stream on a new/regressed issue.
        var projectEvents = new ProjectEventNotifier(pgConn);
        // Resilient ClickHouse client from the factory (retry/timeout/circuit-breaker configured in Program).
        var clickHouse = () => httpClientFactory.CreateClient(ClickHouseRegistration.ClientName);
        var batch = new ClickHouseBatch(
            new ClickHouseEventWriter(clickHouse()),
            new ClickHouseIssueStatsWriter(clickHouse()),
            new ClickHouseReleaseModuleWriter(clickHouse()),
            new ClickHouseSessionWriter(clickHouse()),
            logger,
            selfReport.Report);
        // The runtime dependency inventory (ADR-0041): what an event says is actually installed, kept
        // once per release rather than once per event.
        var moduleRecorder = new ReleaseModuleRecorder(logger);
        // An event an SDK delivered twice (a cached crash sent again on the next launch) counts once.
        using var seenEvents = new SeenEvents();
        // And so does a session update it sent twice, which rides in that same cached envelope. A memory of
        // its own, so sessions cannot crowd events out of it.
        using var seenSessionUpdates = new SeenEvents();

        // Offsets are stored as each event is taken (ConsumeAndStore), not by librdkafka on everything
        // Consume returns: a held drain hands back what it was given while held (FlushHolding).
        using var consumer = new ConsumerBuilder<string, string>(
            ConsumerPolling.CreateConfig(bootstrap, "condux-consumer")).Build();

        consumer.Subscribe(topic);
        logger.LogInformation(
            "consumer subscribed bootstrap={Bootstrap} topic={Topic} sample=keepFirst:{KeepFirst}/every:{SampleEvery}",
            bootstrap, topic, sampler.KeepFirst, sampler.SampleEvery);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = ConsumerPolling.ConsumeAndStore(consumer, TimeSpan.FromSeconds(1));
                if (SessionMessages.IsSessions(result?.Message))
                {
                    // Release health (ADR-0056): counters only, never an issue, alert or stored event.
                    batch.AddSessions(SessionMessages.ToRows(result!.Message, seenSessionUpdates));
                }
                else if (result?.Message?.Value is { } value && EventJson.ToEvent(value) is { } e)
                {
                    // The message key is the numeric project id (set by the relay from the DSN-authed
                    // project). issues.project_id is a bigint FK to projects, so a non-numeric key can't
                    // be stored — skip it. ClickHouse keeps the key as a string (its sort key).
                    var projectKey = result.Message.Key;
                    if (!long.TryParse(projectKey, NumberStyles.None, CultureInfo.InvariantCulture, out var projectId))
                    {
                        logger.LogWarning("skipping event with non-numeric project key {Key}", projectKey);
                    }
                    else if (seenEvents.TryRecordFirst(projectId, e.EventId))
                    {
                        var grouping = await grouper.ToGroupingAsync(projectId, e, stoppingToken);
                        // The sender's time, bounded to its receipt, before anything reads it.
                        e = EventMessages.ToFiledEvent(e, result.Message);
                        var seenAt = DateTimeOffset.FromUnixTimeMilliseconds(e.TimestampUnixMs);
                        // When Condux received it, which the weekly digest counts by; never the sender's claim.
                        var receivedAt = EventMessages.ToReceivedAt(result.Message.Timestamp);

                        var upsert = await issues.UpsertAsync(projectId, grouping, e.Level, seenAt, e.Release, stoppingToken);
                        await FireAlertsAsync(projectId, upsert, grouping, e.Level, stoppingToken);
                        // Auto-fix (#101): in an auto-mode org, a new/regressed error-or-worse issue
                        // publishes a fix job (quota-gated, best-effort). The event carries the context.
                        await autoFixDispatcher.DispatchAsync(projectId, upsert, e, stoppingToken);
                        // A Linear ticket for a new error, when the project turned that on (ADR-0053). Reserved
                        // only; the control plane's worker sends it.
                        await autoTicketDispatcher.DispatchAsync(projectId, upsert, e.Level, stoppingToken);
                        // Live dashboard badges (ADR-0030): a new or regressed issue nudges the project's
                        // SSE stream so every viewer's "new issues" badge refetches. Best-effort — a notify
                        // failure never interrupts the drain (the badge also polls as a safety net).
                        if (upsert.Occurrence == 1 || upsert.Reopened)
                        {
                            await ProjectEventNudge.TrySendAsync(projectEvents, logger, projectId, stoppingToken);
                        }
                        // Count EVERY event in the hourly rollup (exact time series, #102); only the raw
                        // payload row below is subject to sampling.
                        batch.AddStats(ClickHouseIssueStatsWriter.ToRow(projectKey, (ulong)upsert.Id, seenAt));
                        batch.AddReceived(ClickHouseIssueStatsWriter.ToReceivedRow(projectKey, (ulong)upsert.Id, receivedAt));
                        var retentionDays = EventMessages.ReadRetentionDays(result.Message.Headers);
                        // Record the dependency inventory before the sampling decision. Sampling sheds
                        // redundant copies of the same payload, and the inventory is deduplicated on its
                        // own terms, so tying it to a sampled event would drop a release's only chance
                        // to report what it is running.
                        batch.AddModules(moduleRecorder.Collect(projectKey, e, seenAt, retentionDays));
                        if (sampler.ShouldStore(upsert.Occurrence))
                        {
                            batch.AddEvent(ClickHouseEventWriter.ToRow(
                                projectKey, (ulong)upsert.Id, e, grouping.Fingerprint, retentionDays, receivedAt));
                        }
                        else
                        {
                            batch.CountSampledOut();
                        }
                    }
                    else
                    {
                        logger.LogDebug("skipping repeated event {EventId} of project {ProjectId}", e.EventId, projectId);
                    }
                }

                // Flush on a full batch, or when the topic is idle (result == null on timeout).
                if (batch.ShouldFlush(idle: result is null))
                {
                    await FlushHolding.FlushOrHoldAsync(
                        consumer, batch, logger, selfReport.Report, FlushHolding.RetryEvery, stoppingToken);
                }

                // Only a pass that got this far, so a hold or an error on every pass stops the pings.
                heartbeat.Beat();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "consumer iteration error");
                selfReport.Report(ex); // Condux on Condux (#75): report our own worker errors, best-effort
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        // The loop exits with rows still buffered, and stoppingToken is already cancelled, so the batch
        // owns both the fresh token and the never-throw contract (see FlushOnShutdownAsync).
        await batch.FlushOnShutdownAsync();
        consumer.Close();
    }

    // Fire the project's alert rules when this event created a new issue (occurrence 1) or reopened a
    // resolved one (a regression). The caller already parsed the numeric project id. Dispatch is
    // best-effort and swallows its own errors; nothing here can disrupt ingest.
    private async Task FireAlertsAsync(
        long projectId, UpsertResult upsert, Grouping grouping, Level level, CancellationToken cancellationToken)
    {
        if (AlertNotificationFactory.Build(projectId, upsert, grouping, level) is not { } notification)
        {
            return;
        }

        await alertDispatcher.DispatchAsync(projectId, notification.EventType, notification, cancellationToken);
    }
}
