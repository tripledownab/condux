using System.Globalization;
using System.Text;
using Condux.Core.Events;
using Condux.Core.Messaging;
using Condux.Core.Sessions;
using Confluent.Kafka;

namespace Condux.Messaging;

/// <summary>
/// Publishes events to a Redpanda/Kafka topic, keyed by project id so a project's
/// events land on the same partition (ordering + locality for the consumer).
/// </summary>
public sealed class KafkaEventPublisher : IEventPublisher, IDisposable
{
    private readonly IProducer<string, string> _producer;
    private readonly string _topic;

    public KafkaEventPublisher(string bootstrapServers, string topic = "events")
    {
        _producer = new ProducerBuilder<string, string>(
            new ProducerConfig { BootstrapServers = bootstrapServers }).Build();
        _topic = topic;
    }

    public async Task PublishAsync(
        string projectId, Event e, int retentionDays, long sentAtUnixMs, CancellationToken cancellationToken = default)
    {
        var value = EventJson.ToJson(e);
        var headers = new Headers { { EventHeaders.RetentionDays, ToBytes(retentionDays) } };
        if (sentAtUnixMs != 0)
        {
            headers.Add(EventHeaders.SentAt, ToBytes(sentAtUnixMs));
        }
        var message = new Message<string, string> { Key = projectId, Value = value, Headers = headers };
        await _producer.ProduceAsync(_topic, message, cancellationToken);
    }

    public async Task PublishSessionsAsync(
        string projectId, IReadOnlyList<SessionTally> tallies, int retentionDays, long sentAtUnixMs,
        CancellationToken cancellationToken = default)
    {
        var headers = new Headers
        {
            { EventHeaders.RetentionDays, ToBytes(retentionDays) },
            { EventHeaders.Kind, Encoding.UTF8.GetBytes(SessionJson.Kind) },
        };
        if (sentAtUnixMs != 0)
        {
            headers.Add(EventHeaders.SentAt, ToBytes(sentAtUnixMs));
        }
        var message = new Message<string, string> { Key = projectId, Value = SessionJson.ToJson(tallies), Headers = headers };
        await _producer.ProduceAsync(_topic, message, cancellationToken);
    }

    /// <summary>
    /// Whether the broker answers. Asking the producer we already hold for cluster metadata, rather than
    /// standing up an admin client, so the probe exercises the same connection publishing uses: a
    /// reachable broker that this producer cannot talk to would otherwise still read as ready.
    ///
    /// Ingest does not consult this. <see cref="PublishAsync"/> waits for the broker's acknowledgement, up
    /// to librdkafka's delivery timeout, so while the broker is unreachable each ingest request waits and
    /// then fails. That is the outage worth catching early.
    /// </summary>
    public bool CanReachBroker(TimeSpan timeout)
    {
        try
        {
            // A dependent admin client shares this producer's connection rather than opening its own.
            using var admin = new DependentAdminClientBuilder(_producer.Handle).Build();
            admin.GetMetadata(timeout);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static byte[] ToBytes(long value) => Encoding.UTF8.GetBytes(value.ToString(CultureInfo.InvariantCulture));

    public void Dispose() => _producer.Dispose();
}
