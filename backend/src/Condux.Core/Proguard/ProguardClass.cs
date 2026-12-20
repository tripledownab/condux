// One class of an R8 mapping, parsed from the block ProguardMappingFile kept: its source file and the method
// entries retracing chooses among.
using System.Globalization;
using System.Text.RegularExpressions;

namespace Condux.Core.Proguard;

/// <summary>A <c>rewriteFrame</c> rule (mapping version 2.0): when the frame is the top one and the exception
/// thrown is <see cref="ThrowsDescriptor"/>, remove that many inner frames from its inline chain.</summary>
public sealed record ProguardRewrite(string ThrowsDescriptor, int RemoveInnerFrames);

/// <summary>
/// One method line of a class. <see cref="ObfStart"/> is null for a line with no range (old ProGuard, or a
/// method R8 kept no positions for). <see cref="OriginalClass"/> is set when the method was inlined from
/// another class (the original name is qualified), and null for the class's own method.
/// </summary>
public sealed record ProguardMember(
    string Name,
    int? ObfStart,
    int? ObfEnd,
    string? OriginalClass,
    string OriginalName,
    int? OrigStart,
    int? OrigEnd)
{
    public bool Synthesized { get; init; }
    public bool Outline { get; init; }
    public IReadOnlyDictionary<int, int>? OutlineCallsite { get; init; }
    public IReadOnlyList<ProguardRewrite> Rewrites { get; init; } = [];

    /// <summary>The same number for every entry of the class naming the same original method, so retracing
    /// compares two entries' methods without comparing their names.</summary>
    public int NameId { get; init; }

    /// <summary>R8's catch-all range for a method with a single position (doc/retrace.md).</summary>
    public bool IsCatchAll => ObfStart == 0 && ObfEnd == 65535;
}

/// <summary>A class's original and obfuscated names, its source file when the mapping names one, its methods
/// in file order (the order retracing reads inline chains in), and the length of the block it was parsed from,
/// which a crash's read budget counts.</summary>
public sealed partial class ProguardClass(
    string original, string obfuscated, string? sourceFile, IReadOnlyList<ProguardMember> members, int chars)
{
    /// <summary>The longest method name, qualified original name or source file read, past a real app's longest
    /// name of 163 characters; a longer one is skipped, since each is written into every frame it names.</summary>
    public const int MaxNameChars = 256;

    /// <summary>The most <c>rewriteFrame</c> rules one method keeps; R8 writes one per exception it rewrites.</summary>
    public const int MaxRulesPerMethod = 8;

    private Dictionary<string, List<ProguardMember>>? _byName;

    public string Original { get; } = original;
    public string Obfuscated { get; } = obfuscated;
    public int Chars { get; } = chars;
    public string? SourceFile { get; } = sourceFile;
    public IReadOnlyList<ProguardMember> Members { get; } = members;

    /// <summary>The methods R8 named <paramref name="name"/>, in file order, found without a scan of them all.</summary>
    public IReadOnlyList<ProguardMember> MembersNamed(string name) =>
        (_byName ??= Members.GroupBy(m => m.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal))
            .TryGetValue(name, out var named) ? named : [];

    // [obfStart:obfEnd:]returnType [class.]name(params)[:origStart[:origEnd]] -> obfName
    [GeneratedRegex(@"^(?:([0-9]+):([0-9]+):)?\S+ ([^\s(]+)\([^)]*\)(?::([0-9]+)(?::([0-9]+))?)? -> (\S+)$")]
    private static partial Regex MethodLine();

    [GeneratedRegex(@"[""']id[""']\s*:\s*[""']([^""']+)[""']")]
    private static partial Regex CommentId();

    [GeneratedRegex(@"[""']fileName[""']\s*:\s*[""']([^""']+)[""']")]
    private static partial Regex FileName();

    // A descriptor holds one ';', at its end, so the class part excludes it: a pattern that let it in backtracked
    // once per ';' at every "throws(L" of a line, which an uploader can fill with both.
    [GeneratedRegex(@"throws\((L[^);]*;)\)")]
    private static partial Regex Throws();

    [GeneratedRegex(@"removeInnerFrames\(([0-9]+)\)")]
    private static partial Regex RemoveInner();

    [GeneratedRegex(@"[""']([0-9]+)[""']\s*:\s*([0-9]+)")]
    private static partial Regex Position();

    /// <summary>Parses a class block. A line it cannot read is skipped, as R8's retrace skips what it does
    /// not know, so one odd line costs only itself.</summary>
    public static ProguardClass Parse(ProguardClassBlock block)
    {
        string? sourceFile = null;
        var members = new List<ProguardMember>();
        var nameIds = new Dictionary<(string?, string), int>();
        var skipped = false;
        foreach (var line in block.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#'))
            {
                var id = CommentId().Match(line).Groups[1].Value;
                if (members.Count == 0)
                {
                    if (id == "sourceFile" && FileName().Match(line) is { Success: true } name
                        && name.Groups[1].Length <= MaxNameChars)
                    {
                        sourceFile = name.Groups[1].Value;
                    }
                    continue;
                }
                // A comment belongs to the method line above it, so one under a line that was not read is
                // dropped rather than given to the method before it.
                if (!skipped)
                {
                    members[^1] = WithComment(members[^1], id, line);
                }
                continue;
            }
            var m = MethodLine().Match(line);
            skipped = !m.Success || m.Groups[3].Length > MaxNameChars || m.Groups[6].Length > MaxNameChars;
            if (!skipped)
            {
                var member = ToMember(m);
                var key = (member.OriginalClass, member.OriginalName);
                if (!nameIds.TryGetValue(key, out var nameId))
                {
                    nameId = nameIds.Count;
                    nameIds[key] = nameId;
                }
                members.Add(member with { NameId = nameId });
            }
        }
        return new ProguardClass(block.Original, block.Obfuscated, sourceFile, members, block.Text.Length);
    }

    private static ProguardMember ToMember(Match m)
    {
        var qualified = m.Groups[3].Value;
        var dot = qualified.LastIndexOf('.');
        return new ProguardMember(
            m.Groups[6].Value,
            ToInt(m.Groups[1]), ToInt(m.Groups[2]),
            dot < 0 ? null : qualified[..dot],
            dot < 0 ? qualified : qualified[(dot + 1)..],
            ToInt(m.Groups[4]), ToInt(m.Groups[5]));
    }

    private static ProguardMember WithComment(ProguardMember member, string id, string line) => id switch
    {
        "com.android.tools.r8.synthesized" => member with { Synthesized = true },
        "com.android.tools.r8.outline" => member with { Outline = true },
        "com.android.tools.r8.outlineCallsite" => member with { OutlineCallsite = ToPositions(line) },
        "com.android.tools.r8.rewriteFrame" when member.Rewrites.Count < MaxRulesPerMethod
            && Throws().Match(line) is { Success: true } t && t.Groups[1].Length <= MaxNameChars
            && RemoveInner().Match(line) is { Success: true } r && ToInt(r.Groups[1]) is { } remove => member with
            {
                // Appended in place while the class is parsed, since copying would cost each comment the
                // rules before it.
                Rewrites = ToRewrites(member.Rewrites, new ProguardRewrite(t.Groups[1].Value, remove)),
            },
        _ => member,
    };

    // A rule written twice counts once: R8 refuses such a mapping, and summing the two would remove a frame its
    // retrace shows.
    private static IReadOnlyList<ProguardRewrite> ToRewrites(IReadOnlyList<ProguardRewrite> rules, ProguardRewrite rule)
    {
        if (rules.Contains(rule))
        {
            return rules;
        }
        var list = rules as List<ProguardRewrite> ?? [.. rules];
        list.Add(rule);
        return list;
    }

    // A position named twice keeps its last line, and one past an int is skipped, so the class still reads.
    private static Dictionary<int, int> ToPositions(string line)
    {
        var positions = new Dictionary<int, int>();
        foreach (Match p in Position().Matches(line))
        {
            if (ToInt(p.Groups[1]) is { } at && ToInt(p.Groups[2]) is { } to)
            {
                positions[at] = to;
            }
        }
        return positions;
    }

    private static int? ToInt(Group group) =>
        group.Success && int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
}
