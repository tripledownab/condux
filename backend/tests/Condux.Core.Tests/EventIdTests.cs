using System.Text;
using System.Text.Json;
using Condux.Core.Ingest;
using Xunit;

namespace Condux.Core.Tests;

/// <summary>
/// The id a parsed event is stored under. ClickHouse holds it in a FixedString(32), so every id the parser
/// hands on must be 32 bytes, whatever was sent.
/// </summary>
public class EventIdTests
{
    private const string Sent = "9ffd7b6a1c1e4b6b8c2f0e3a5d7c9b11";

    private static string ParseId(object? eventId)
    {
        var json = eventId is null
            ? """{"message":"x"}"""
            : JsonSerializer.Serialize(new { event_id = eventId, message = "x" });
        return SentryParser.ParseStore(json).Event!.EventId;
    }

    private static void AssertStorable(string id)
    {
        Assert.Equal(32, Encoding.UTF8.GetByteCount(id));
        Assert.Matches("^[0-9a-f]{32}$", id);
    }

    [Theory]
    [InlineData(Sent)]
    [InlineData("9FFD7B6A1C1E4B6B8C2F0E3A5D7C9B11")]
    [InlineData("9ffd7b6a-1c1e-4b6b-8c2f-0e3a5d7c9b11")]
    [InlineData("{9ffd7b6a-1c1e-4b6b-8c2f-0e3a5d7c9b11}")]
    public void A_sent_uuid_is_kept_in_its_stored_form(string sent) =>
        Assert.Equal(Sent, ParseId(sent));

    [Theory]
    // Over 32 bytes, which the column cannot hold.
    [InlineData("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    // 32 characters but 64 bytes.
    [InlineData("éééééééééééééééééééééééééééééééé")]
    // Under 32 bytes, or empty, which the column pads with NUL bytes.
    [InlineData("f00")]
    [InlineData("")]
    [InlineData("{{7*7}}")]
    public void An_id_that_is_not_a_uuid_is_replaced(string sent)
    {
        var id = ParseId(sent);
        AssertStorable(id);
        Assert.NotEqual(sent, id);
    }

    [Fact]
    public void An_event_with_no_id_gets_one() => AssertStorable(ParseId(null));

    [Fact]
    public void A_non_string_id_gets_one() => AssertStorable(ParseId(12345));

    [Fact]
    public void Each_replaced_id_is_new() => Assert.NotEqual(ParseId("f00"), ParseId("f00"));

    [Fact]
    public void An_envelope_event_gets_the_same_rule()
    {
        var body = "{}\n{\"type\":\"event\"}\n" + JsonSerializer.Serialize(new { event_id = new string('b', 40), message = "x" });
        AssertStorable(SentryParser.ParseEnvelope(body).Event!.EventId);
    }
}
