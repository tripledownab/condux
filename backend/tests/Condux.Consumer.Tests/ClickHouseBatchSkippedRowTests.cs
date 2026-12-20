using System.Net;
using Condux.Storage.ClickHouse;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace Condux.Consumer.Tests;

/// <summary>
/// ClickHouse stores a batch without the rows it cannot read and reports how many it wrote. A skipped
/// row is lost, so the flush logs and reports it as a fault rather than reading as one that went well.
/// </summary>
public class ClickHouseBatchSkippedRowTests
{
    /// <summary>Answers every insert into <see cref="Table"/> with <see cref="Summary"/>, others in full.</summary>
    private sealed class SummaryHandler : HttpMessageHandler
    {
        public string Table { get; set; } = "";

        public string? Summary { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var table = Uri.UnescapeDataString(request.RequestUri!.Query).Split("INTO ")[1].Split(' ')[0];
            var rows = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            var summary = table == Table ? Summary : $$"""{"written_rows":"{{rows}}"}""";
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (summary is not null)
            {
                response.Headers.Add("X-ClickHouse-Summary", summary);
            }
            return response;
        }
    }

    private sealed record Flushed(IReadOnlyList<FakeLogRecord> Logged, IReadOnlyList<Exception> Reported);

    private static async Task<Flushed> FlushTwoEventsAsync(string table, string? summary)
    {
        var handler = new SummaryHandler { Table = table, Summary = summary };
        HttpClient Client() => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://clickhouse") };
        var logger = new FakeLogger();
        var reported = new List<Exception>();
        var batch = new ClickHouseBatch(
            new ClickHouseEventWriter(Client()), new ClickHouseIssueStatsWriter(Client()),
            new ClickHouseReleaseModuleWriter(Client()), new ClickHouseSessionWriter(Client()), logger, reported.Add);
        foreach (var id in new[] { "a", "b" })
        {
            batch.AddStats(ClickHouseIssueStatsWriter.ToRow("7", 1, DateTimeOffset.UnixEpoch));
            batch.AddEvent(new EventRow("7", 1, id, 1788436800000, "error", "javascript", "production", "1.4.2",
                "", "", "boom", "Error", "boom", "fp", [], "{}", 90, "", 1788436800000));
        }

        await batch.FlushAsync(CancellationToken.None);
        return new(logger.Collector.GetSnapshot().Where(r => r.Level >= LogLevel.Warning).ToList(), reported);
    }

    [Fact]
    public async Task A_flush_that_lost_rows_logs_and_reports_the_kind_and_the_count()
    {
        var flushed = await FlushTwoEventsAsync("condux.events", """{"written_rows":"1"}""");

        var logged = Assert.Single(flushed.Logged);
        Assert.Equal(LogLevel.Error, logged.Level);
        Assert.Contains("1 event row", logged.Message);
        var reported = Assert.IsType<ClickHouseBatch.RowsSkippedException>(Assert.Single(flushed.Reported));
        Assert.Contains("1 event row", reported.Message);
    }

    [Fact]
    public async Task A_whole_batch_skipped_is_reported_too()
    {
        var flushed = await FlushTwoEventsAsync("condux.issue_stats_1h", """{"written_rows":"0"}""");

        Assert.Contains("2 stat row", Assert.Single(flushed.Logged).Message);
        Assert.Contains("2 stat row", Assert.Single(flushed.Reported).Message);
    }

    [Theory]
    // Every row written.
    [InlineData("""{"written_rows":"2"}""")]
    // More written than sent, which a materialized view would report: unknown, not a loss.
    [InlineData("""{"written_rows":"5"}""")]
    // No summary, or none this can read: unknown too.
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{"written_rows":2}""")]
    public async Task A_flush_with_no_known_loss_stays_quiet(string? summary)
    {
        var flushed = await FlushTwoEventsAsync("condux.events", summary);

        Assert.Empty(flushed.Logged);
        Assert.Empty(flushed.Reported);
    }

    [Theory]
    [InlineData("""{"written_rows":"0"}""", 1)]
    [InlineData("""{"written_rows":"1"}""", 0)]
    // More written than sent is unknown, never a negative count of skipped rows.
    [InlineData("""{"written_rows":"5"}""", null)]
    [InlineData(null, null)]
    public async Task The_writer_reports_how_many_rows_were_skipped(string? summary, int? skipped)
    {
        var handler = new SummaryHandler { Table = "condux.events", Summary = summary };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://clickhouse") };

        Assert.Equal(skipped, await new ClickHouseEventWriter(http).InsertAsync([
            new EventRow("7", 1, "a", 1788436800000, "error", "javascript", "production", "1.4.2",
                "", "", "boom", "Error", "boom", "fp", [], "{}", 90, "", 1788436800000)]));
    }
}
