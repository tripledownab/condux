using Condux.Core.Text;
using Xunit;

namespace Condux.Core.Tests;

public class TextLinesTests
{
    [Fact]
    public void Lines_come_back_without_their_endings_and_a_last_line_needs_none()
    {
        Assert.Equal(["a", "", "b", "c"], TextLines.ToLines(new StringReader("a\r\n\nb\nc"), 10));
    }

    // The reader fills a 64 KiB buffer, so a \r\n split across two reads is still one ending.
    [Fact]
    public void A_line_at_the_limit_passes_even_when_its_ending_is_split_across_reads()
    {
        var atLimit = new string('x', 65_535);

        Assert.Equal([atLimit, "y"], TextLines.ToLines(new StringReader(atLimit + "\r\ny"), 65_535));
        Assert.Throws<InvalidDataException>(() => TextLines.ToLines(new StringReader(atLimit + "x\r\n"), 65_535).ToList());
    }

    // Refused once the limit is passed, before the reader holds the rest of a line with no newline.
    [Fact]
    public void A_line_past_the_limit_is_refused_whether_or_not_it_ends()
    {
        Assert.Throws<InvalidDataException>(() => TextLines.ToLines(new StringReader("abcdef\nx"), 5).ToList());
        Assert.Throws<InvalidDataException>(() => TextLines.ToLines(new StringReader(new string('x', 200_000)), 5).First());
    }
}
