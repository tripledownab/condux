using Condux.IntegrationTests.Fixtures;
using Condux.Storage.ClickHouse;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// A row ClickHouse cannot read is skipped and counted, and the rest of its batch is stored. Without
/// that, the one row failed the whole insert, and the consumer, which keeps a failed batch to retry it,
/// resent it on every flush.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ClickHouseUnreadableRowTest(ClickHouseUnreadableRowTest.UserAdminClickHouse ch)
    : IClassFixture<ClickHouseUnreadableRowTest.UserAdminClickHouse>
{
    /// <summary>A server whose user may create others, for one whose own settings ask for async inserts.</summary>
    public sealed class UserAdminClickHouse() : ClickHouseFixture(null, manageUsers: true);

    // Built directly rather than through ToRow, which would put the id in a form the column takes.
    private static EventRow Row(string project, string eventId) =>
        new(project, 1, eventId, 1788436800000, "error", "javascript", "production", "1.4.2",
            "", "", "boom", "Error", "boom", "fp", [], "{}", ClickHouseFixture.FixedDateRetentionDays, "", 1788436800000);

    [Fact]
    public async Task A_row_the_column_cannot_hold_is_skipped_and_the_rest_are_stored()
    {
        using var http = new HttpClient();
        ClickHouseRegistration.Configure(http, ch.BaseUrl, ch.ChUser, ch.ChPassword);
        const string project = "unreadable-row";

        var skipped = await new ClickHouseEventWriter(http).InsertAsync([
            Row(project, new string('a', 32)),
            Row(project, new string('b', 40)),
            Row(project, new string('c', 32)),
        ]);

        Assert.Equal(1, skipped);
        var ids = (await ch.QueryAsync($"SELECT event_id FROM condux.events WHERE project_id = '{project}' ORDER BY event_id"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([new string('a', 32), new string('c', 32)], ids);
    }

    [Fact]
    public async Task A_batch_with_nothing_unreadable_reports_none_skipped()
    {
        using var http = new HttpClient();
        ClickHouseRegistration.Configure(http, ch.BaseUrl, ch.ChUser, ch.ChPassword);

        Assert.Equal(0, await new ClickHouseEventWriter(http).InsertAsync([Row("readable-rows", new string('d', 32))]));
    }

    // A user whose own settings insert asynchronously, as a bring-your-own server's profile could. Such
    // an insert reports no rows written, which would read as every row skipped.
    [Fact]
    public async Task A_user_set_to_insert_asynchronously_does_not_read_as_every_row_skipped()
    {
        await ch.QueryAsync("CREATE USER IF NOT EXISTS async_writer IDENTIFIED BY 'async' SETTINGS async_insert = 1, wait_for_async_insert = 1");
        await ch.QueryAsync("GRANT INSERT, SELECT ON condux.events TO async_writer");
        using var http = new HttpClient();
        ClickHouseRegistration.Configure(http, ch.BaseUrl, "async_writer", "async");
        const string project = "async-insert";

        Assert.Equal(0, await new ClickHouseEventWriter(http).InsertAsync([Row(project, new string('e', 32))]));
        Assert.Equal("1", (await ch.QueryAsync($"SELECT count() FROM condux.events WHERE project_id = '{project}'")).Trim());
    }
}
