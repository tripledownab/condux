using System.Text;
using System.Text.Json;

namespace Condux.Storage.ClickHouse;

/// <summary>
/// The one batched insert every ClickHouse writer in this folder uses: serialize the rows as
/// JSONEachRow and POST them. Extracted when a third writer needed the same body, because three
/// identical copies of an HTTP call is how two of them quietly stop matching.
///
/// The <see cref="HttpClient"/> is pre-configured with the base URL, auth headers and resilience by
/// <see cref="ClickHouseRegistration"/>, so nothing here knows where ClickHouse is.
///
/// A row carries every time as a unix number (seconds for a DateTime column, milliseconds for a
/// DateTime64(3) one), never as text. The columns declare no zone, so ClickHouse reads a timezone-less
/// time string in the server's own timezone and would shift it on any server not set to UTC; a number
/// has no zone to misread. ClickHouseTimezoneTest holds each writer to that against a server at UTC+05:30.
/// </summary>
internal static class ClickHouseInsert
{
    /// <summary>
    /// Insert a batch, and say how many of its rows ClickHouse skipped. An empty batch is a no-op rather
    /// than an empty request, since the consumer flushes on a timer and most ticks have nothing to write.
    ///
    /// <para>A row ClickHouse fails to read, such as one holding a value too long for its column or text
    /// where a number belongs, is skipped rather than failing the batch. Otherwise it fails the whole
    /// insert, the readable rows with it, and a caller that keeps the batch to retry it would resend the
    /// same row for ever. So the insert allows any share of its rows to be unreadable
    /// (input_format_allow_errors_ratio=1; ClickHouse fails an insert only when both that and the count
    /// limit are exceeded, and a ratio of 1 never is). That covers only the parse errors ClickHouse
    /// skips: an insert it cannot run, such as one into a table a migration has not created yet or one
    /// spanning more partitions than it allows, still fails, and is the caller's to retry. A batch the
    /// code made unreadable as a whole, such as after a deploy that changed a column's type, is skipped
    /// too, which is why the caller must treat any skipped row as a fault.</para>
    ///
    /// <para>The insert is synchronous (async_insert=0) whatever the server's profile says, because an
    /// asynchronous insert reports no rows written, which would read as every row skipped.</para>
    /// </summary>
    /// <param name="table">
    /// A fully qualified table name. It is interpolated into the query rather than parameterised,
    /// which is safe here and only here because every caller passes a compile time constant. Never
    /// pass a value that came from a request.
    /// </param>
    /// <returns>How many rows were skipped, from the written row count ClickHouse reports, or null when
    /// it reports none this can be read from.</returns>
    public static async Task<int?> RowsAsync<TRow>(
        HttpClient http, string table, IReadOnlyList<TRow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return 0;
        }

        var body = new StringBuilder();
        foreach (var row in rows)
        {
            body.Append(JsonSerializer.Serialize(row)).Append('\n');
        }

        var url = $"/?query={Uri.EscapeDataString($"INSERT INTO {table} FORMAT JSONEachRow")}"
            + "&input_format_allow_errors_ratio=1&async_insert=0";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToString(), Encoding.UTF8),
        };

        using var resp = await http.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        return ToSkipped(resp, rows.Count);
    }

    // The X-ClickHouse-Summary header carries written_rows as a quoted number. A table a materialized
    // view reads from would count the view's rows too, which reads as more written than sent, so that
    // answer is unknown rather than a negative count.
    private static int? ToSkipped(HttpResponseMessage resp, int sent)
    {
        if (!resp.Headers.TryGetValues("X-ClickHouse-Summary", out var values))
        {
            return null;
        }

        try
        {
            using var summary = JsonDocument.Parse(values.First());
            var written = summary.RootElement.TryGetProperty("written_rows", out var w) && w.ValueKind == JsonValueKind.String
                && long.TryParse(w.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : (long?)null;
            return written is { } count && count <= sent ? (int)(sent - count) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
