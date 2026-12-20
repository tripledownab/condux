// Reading text a stranger sent line by line without holding a line longer than the caller allows.
using System.Text;

namespace Condux.Core.Text;

public static class TextLines
{
    private const int BufferChars = 64 * 1024;

    /// <summary>
    /// The lines of <paramref name="reader"/>, each without its <c>\n</c> or <c>\r\n</c>. A line longer than
    /// <paramref name="maxChars"/> throws <see cref="InvalidDataException"/> once that many characters are
    /// held, so one line with no newline cannot make the reader hold the whole of it, as
    /// <see cref="TextReader.ReadLine"/> would.
    /// </summary>
    public static IEnumerable<string> ToLines(TextReader reader, int maxChars)
    {
        var buffer = new char[BufferChars];
        var line = new StringBuilder();
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == '\n')
                {
                    line.Append(buffer, start, i - start);
                    yield return ToLine(line, maxChars);
                    start = i + 1;
                }
            }
            line.Append(buffer, start, read - start);
            // One more is allowed while the line is unfinished: it may be the \r of a \r\n split across reads.
            ThrowIfTooLong(line, maxChars + 1);
        }
        if (line.Length > 0)
        {
            yield return ToLine(line, maxChars);
        }
    }

    private static string ToLine(StringBuilder line, int maxChars)
    {
        if (line.Length > 0 && line[^1] == '\r')
        {
            line.Length--;
        }
        ThrowIfTooLong(line, maxChars);
        var text = line.ToString();
        line.Clear();
        return text;
    }

    private static void ThrowIfTooLong(StringBuilder line, int maxChars)
    {
        if (line.Length > maxChars)
        {
            throw new InvalidDataException($"a line is longer than {maxChars} characters");
        }
    }
}
