// Splits an R8 or ProGuard mapping.txt into one block per class, keeping only what retracing a stack frame
// reads, so a crash later fetches the few classes it names rather than the whole file.
using System.Text;
using System.Text.RegularExpressions;

namespace Condux.Core.Proguard;

/// <summary>One class of a mapping: its original and obfuscated names, and the lines retracing reads
/// (the class's own comments, its method lines and the comments under them). Field lines and the comments
/// under them are dropped, as are residual signatures, which do not affect retracing (r8 doc/retrace.md).</summary>
public sealed record ProguardClassBlock(string Original, string Obfuscated, string Text);

/// <summary>
/// Reads a mapping file as R8 writes it (r8 <c>doc/retrace.md</c>, main branch, read 2026-12-11): a class
/// line <c>original -&gt; obfuscated:</c>, then indented member lines, each followed by any JSON comments
/// that apply to it. Version comments are not needed: every rule read here exists in the versions they
/// gate or is ignored without effect.
/// </summary>
public static partial class ProguardMappingFile
{
    /// <summary>The largest upload body accepted. Sent gzipped, a mapping is about a ninth of its size (a large
    /// app's measured 38 MB went to 4.3 MB), so this is far above a real one either way.</summary>
    public const int MaxBodyBytes = 64 * 1024 * 1024;

    /// <summary>The largest mapping accepted once decompressed, over three times a large app's measured 38 MB.
    /// Splitting one holds its kept text as strings, measured at 1.7 times the file's size, while the upload
    /// holds a place in the gate, so this bounds that memory too.</summary>
    public const long MaxBytes = 128L * 1024 * 1024;

    /// <summary>The classes in an upload body, plain text or gzip (told apart by gzip's magic bytes, so CI
    /// needs no header), read as it is decompressed and refused past <see cref="MaxBytes"/>.</summary>
    public static (IReadOnlyList<ProguardClassBlock>? Classes, string? Rejection) ToClassBlocks(byte[] body)
    {
        Stream content = new MemoryStream(body, writable: false);
        if (body is [0x1F, 0x8B, ..])
        {
            content = new System.IO.Compression.GZipStream(content, System.IO.Compression.CompressionMode.Decompress);
        }
        using var reader = new StreamReader(new Condux.Core.Http.CappedStream(content, MaxBytes), Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false);
        return ToClassBlocks(reader);
    }

    /// <summary>The most classes one mapping may hold, each a row; a real app's measured 17,566.</summary>
    public const int MaxClasses = 500_000;

    /// <summary>The longest line read, past a real app's longest of 1,166 characters, so one line cannot hold
    /// the reader's memory.</summary>
    public const int MaxLineChars = 16 * 1024;

    /// <summary>The longest class name in UTF-8 bytes, past a real app's longest of 163 characters and under
    /// what a Postgres index entry holds, since both names are indexed.</summary>
    public const int MaxNameBytes = 1024;

    /// <summary>The most characters one class block may keep, past a real app's largest of 179,944, so the
    /// per-crash read budget can always hold a real class.</summary>
    public const int MaxBlockChars = 1_000_000;

    [GeneratedRegex(@"^(\S+) -> (\S+):$")]
    private static partial Regex ClassLine();

    /// <summary>The classes in <paramref name="text"/>, or null with the reason when it is not a mapping
    /// file, breaks a limit above, or names a class twice.</summary>
    public static (IReadOnlyList<ProguardClassBlock>? Classes, string? Rejection) ToClassBlocks(TextReader text)
    {
        try
        {
            var classes = ToBlocks(text);
            return classes.Count == 0 ? (null, "not an R8 or ProGuard mapping: it holds no class") : (classes, null);
        }
        catch (InvalidDataException e)
        {
            return (null, $"the mapping could not be read: {e.Message}");
        }
    }

    // Throws InvalidDataException with the reason, which the decompressor and the line reader also throw.
    private static List<ProguardClassBlock> ToBlocks(TextReader text)
    {
        var classes = new List<ProguardClassBlock>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var originals = new HashSet<string>(StringComparer.Ordinal);
        string? original = null, obfuscated = null;
        var body = new StringBuilder();
        var inField = false;

        void Flush()
        {
            if (original is null)
            {
                return;
            }
            if (!seen.Add(obfuscated!))
            {
                throw new InvalidDataException($"it names the obfuscated class {obfuscated} twice");
            }
            // A program has one class of a name, and a lookup by original name must find at most one row.
            if (!originals.Add(original))
            {
                throw new InvalidDataException($"it names the original class {original} twice");
            }
            classes.Add(new ProguardClassBlock(original, obfuscated!, body.ToString()));
            body.Clear();
        }

        void Keep(string kept)
        {
            body.Append(kept).Append('\n');
            if (body.Length > MaxBlockChars)
            {
                throw new InvalidDataException($"the class {original} holds more than {MaxBlockChars} characters");
            }
        }

        foreach (var line in Condux.Core.Text.TextLines.ToLines(text, MaxLineChars))
        {
            if (line.Length == 0)
            {
                continue;
            }
            if (line.Contains('\0'))
            {
                // Postgres text refuses U+0000, and no mapping R8 writes holds one.
                throw new InvalidDataException("it holds a NUL character");
            }
            if (!char.IsWhiteSpace(line[0]) && line[0] != '#')
            {
                var match = ClassLine().Match(line);
                if (!match.Success)
                {
                    throw new InvalidDataException("a line is neither a class, a member nor a comment");
                }
                Flush();
                if (classes.Count >= MaxClasses)
                {
                    throw new InvalidDataException($"it holds more than {MaxClasses} classes");
                }
                (original, obfuscated, inField) = (match.Groups[1].Value, match.Groups[2].Value, false);
                if (Encoding.UTF8.GetByteCount(original) > MaxNameBytes || Encoding.UTF8.GetByteCount(obfuscated) > MaxNameBytes)
                {
                    throw new InvalidDataException($"a class name is longer than {MaxNameBytes} bytes");
                }
                continue;
            }
            if (original is null)
            {
                // The file's own header comments, before the first class.
                continue;
            }
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('#'))
            {
                // A comment belongs to the line above it: kept unless that was a field, and residual
                // signatures are dropped wherever they appear.
                if (!inField && !trimmed.Contains("residualsignature", StringComparison.Ordinal))
                {
                    Keep(trimmed);
                }
                continue;
            }
            inField = !trimmed.Contains('(');
            if (!inField)
            {
                Keep(trimmed);
            }
        }
        Flush();
        return classes;
    }
}
