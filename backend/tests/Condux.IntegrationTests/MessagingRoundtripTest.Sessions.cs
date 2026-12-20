extern alias consumer;
using consumer::Condux.Consumer;
using Condux.Core.Sessions;
using Condux.Messaging;
using Confluent.Kafka;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// Release health (ADR-0056) over a real broker: what the relay's <see cref="KafkaEventPublisher"/> sends for
/// sessions is what the consumer's <see cref="SessionMessages"/> recognises and files. Each side's unit tests
/// build the other side's half themselves, so only this proves the kind header, sent_at and the update id
/// actually travel.
/// </summary>
public partial class MessagingRoundtripTest
{
    [Fact]
    public async Task PublishedSessions_AreRecognisedAndFiledByTheConsumer()
    {
        var topic = "sessions-roundtrip-" + Guid.NewGuid().ToString("N");
        using var publisher = new KafkaEventPublisher(redpanda.BootstrapAddress, topic);
        // The phone's clock is two hours behind: its start and its sent_at are both early by that much.
        var clockBehind = TimeSpan.FromHours(2);
        var realStart = DateTimeOffset.UtcNow.AddMinutes(-3);
        var tally = new SessionTally("shop@1.6.1", "production", (realStart - clockBehind).ToUnixTimeMilliseconds(),
            1, 0, 0, 0, 0, "", "user", false, UpdateId: Guid.NewGuid().ToString("N"));
        // Published twice, as an SDK re-sends a cached envelope: the second must add nothing.
        for (var send = 0; send < 2; send++)
        {
            await publisher.PublishSessionsAsync(
                "7", [tally], 30, (DateTimeOffset.UtcNow - clockBehind).ToUnixTimeMilliseconds());
        }

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = redpanda.BootstrapAddress,
            GroupId = "test-" + Guid.NewGuid(),
            AutoOffsetReset = AutoOffsetReset.Earliest,
        }).Build();
        consumer.Subscribe(topic);
        var results = new List<ConsumeResult<string, string>>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (results.Count < 2 && DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromSeconds(1)) is { } consumed)
            {
                results.Add(consumed);
            }
        }

        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.True(SessionMessages.IsSessions(r.Message)));
        using var seen = new SeenEvents();
        var row = Assert.Single(SessionMessages.ToRows(results[0].Message, seen));
        Assert.Empty(SessionMessages.ToRows(results[1].Message, seen));
        Assert.Equal(("7", "shop@1.6.1", 30), (row.project_id, row.release, row.retention_days));
        // Filed at the real start once the drift is taken off, give or take the second the test itself took.
        Assert.InRange(row.started_at, realStart.ToUnixTimeSeconds() - 2, realStart.ToUnixTimeSeconds() + 2);
    }
}
