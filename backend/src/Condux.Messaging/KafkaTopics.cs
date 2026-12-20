using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging;

namespace Condux.Messaging;

/// <summary>Creating the topics a worker consumes, so none starts against a missing one.</summary>
public static class KafkaTopics
{
    /// <summary>
    /// Create <paramref name="topic"/> up front, retrying until the broker is reachable (15 attempts, 2s
    /// apart, or until <paramref name="cancellationToken"/> fires). One that already exists is fine.
    /// </summary>
    public static async Task EnsureAsync(string bootstrap, string topic, ILogger logger, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 15 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                using var admin = new AdminClientBuilder(
                    new AdminClientConfig { BootstrapServers = bootstrap }).Build();
                await admin.CreateTopicsAsync(
                    [new TopicSpecification { Name = topic, NumPartitions = 3, ReplicationFactor = 1 }]);
                logger.LogInformation("created topic {Topic}", topic);
                return;
            }
            catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
            {
                return; // it already exists, which is fine
            }
            catch (Exception ex)
            {
                logger.LogWarning("ensure topic {Topic} attempt {Attempt} failed: {Message}", topic, attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
    }
}
