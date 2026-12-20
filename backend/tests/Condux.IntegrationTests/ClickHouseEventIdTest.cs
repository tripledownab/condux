using Condux.Core.Events;
using Condux.IntegrationTests.Fixtures;
using Condux.Storage.ClickHouse;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// The event id column is a FixedString(32), which refuses a longer value. An event the relay put on the
/// topic before its parser took the id in stored form still reaches the writer, so the row it builds must
/// hold an id the column takes, alongside the rest of its batch.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ClickHouseEventIdTest(ClickHouseFixture ch) : IClassFixture<ClickHouseFixture>
{
    private const string Kept = "9ffd7b6a1c1e4b6b8c2f0e3a5d7c9b11";

    [Fact]
    public async Task A_batch_holding_an_id_the_column_cannot_take_stores_every_row()
    {
        using var http = new HttpClient();
        ClickHouseRegistration.Configure(http, ch.BaseUrl, ch.ChUser, ch.ChPassword);
        var writer = new ClickHouseEventWriter(http);
        var now = DateTimeOffset.UtcNow;

        EventRow ToRow(string eventId) => ClickHouseEventWriter.ToRow("event-id", 1UL,
            new Event { EventId = eventId, Level = Level.Error, Message = "x", TimestampUnixMs = now.ToUnixTimeMilliseconds() },
            "fp-event-id", 30, now);

        await writer.InsertAsync([ToRow(Kept), ToRow(new string('b', 40))]);

        var ids = (await ch.QueryAsync("SELECT event_id FROM condux.events WHERE project_id = 'event-id' ORDER BY event_id"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, ids.Length);
        Assert.Contains(Kept, ids);
        Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
    }
}
