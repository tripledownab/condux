// Retraces one obfuscated Java frame through its class's mapping, following R8's retrace: each rule here is
// pinned by ProguardRetraceTests against output from R8's own retrace tool.

namespace Condux.Core.Proguard;

/// <summary>One original frame. <see cref="Line"/> is 0 when the mapping gives no line. Every frame of an
/// inline chain but the outermost is <see cref="Inlined"/>.</summary>
public sealed record RetracedFrame(string Class, string Method, int Line, bool Inlined);

/// <summary>What retracing one frame gave: the original frames, innermost first (empty when every frame
/// in its chain was synthesized), or null when the mapping cannot decide the method, in which case the
/// caller renames only the class. <see cref="IsOutline"/> marks an outline, whose line the caller carries
/// to the next frame.</summary>
public sealed record ProguardFrameResult(IReadOnlyList<RetracedFrame>? Frames, bool IsOutline);

/// <summary>
/// The rules R8's retrace applies to one frame (RetraceMethodResultImpl.narrowByPosition and
/// ClassNamingForNameMapper.allRangesForLine in the r8 repository): with a line, the first run of entries whose
/// range holds it, else the entries with no range; with no line, a run whose range holds 0 (a catch-all), else
/// the first entry with no range, else the outermost method of the first chain, named alone. Where R8 would
/// print alternatives naming different methods, the method is not decided.
/// </summary>
public static class ProguardRetrace
{
    /// <summary>The longest inline chain one frame expands into, past a real app's longest of 68 entries;
    /// a longer one is not decided, so one frame of a crafted mapping cannot become thousands.</summary>
    public const int MaxInlineChain = 256;

    private static readonly ProguardFrameResult Undecided = new(null, false);

    // What one rewriteFrame rule costs against the work budget, in entries scanned.
    private const long RuleCost = 8;

    /// <summary>
    /// Retraces <paramref name="method"/> at <paramref name="line"/> (0 when the frame carries none) in
    /// <paramref name="cls"/>. <paramref name="outlineLine"/> is the line carried from an outline frame just
    /// inside this one, mapped through this frame's outline call site. <paramref name="thrown"/> is the
    /// thrown exception's descriptor when this is the top frame, for <c>rewriteFrame</c> rules. The scan is
    /// charged to <paramref name="work"/>, and a frame it cannot pay for is not decided.
    /// </summary>
    public static ProguardFrameResult RetraceFrame(
        ProguardClass cls, string method, int line, int? outlineLine = null, string? thrown = null,
        ProguardWork? work = null)
    {
        var candidates = cls.MembersNamed(method);
        // At most three scans of the candidates: the outline's, the line's and the fallback's.
        if (candidates.Count == 0 || work?.TrySpend(3L * candidates.Count) == false)
        {
            return Undecided;
        }
        if (outlineLine is { } carried && line > 0 && FindRun(candidates, line) is { } outlined
            && Enumerable.Range(outlined.Start, outlined.Count)
                .Select(i => candidates[i].OutlineCallsite?.GetValueOrDefault(carried) ?? 0)
                .FirstOrDefault(mapped => mapped > 0) is > 0 and var mapped)
        {
            line = mapped;
        }

        if (FindRun(candidates, line > 0 ? line : 0) is { } run)
        {
            return run.Ambiguous ? Undecided : ToResult(cls, candidates, run.Start, run.Count, line, thrown, work);
        }
        if (ToUnranged(candidates) is { } unranged)
        {
            return unranged < 0 ? Undecided : ToResult(cls, candidates, unranged, 1, line, thrown, work);
        }
        if (line > 0)
        {
            // A line outside every range and no entry without one: R8 keeps the obfuscated method name.
            return Undecided;
        }
        // No line and nothing to place it: the method the obfuscated name is, the outermost entry of its first
        // chain, with no line, and no frame at all when that method is synthesized.
        var end = 1;
        while (end < candidates.Count && candidates[end].ObfStart == candidates[0].ObfStart
            && candidates[end].ObfEnd == candidates[0].ObfEnd)
        {
            end++;
        }
        var outermost = candidates[end - 1];
        return new ProguardFrameResult(
            outermost.Synthesized ? [] : [new RetracedFrame(outermost.OriginalClass ?? cls.Original, outermost.OriginalName, 0, false)],
            false);
    }

    /// <summary>The file a frame of <paramref name="originalClass"/> is shown in: the mapping's source file
    /// when it names one, else the outermost class's simple name with <c>.java</c>, as R8's retrace does.</summary>
    public static string ToFileName(string originalClass, string? sourceFile)
    {
        if (!string.IsNullOrEmpty(sourceFile))
        {
            return sourceFile;
        }
        var simple = originalClass[(originalClass.LastIndexOf('.') + 1)..];
        var dollar = simple.IndexOf('$');
        return (dollar > 0 ? simple[..dollar] : simple) + ".java";
    }

    // The first run of consecutive entries with one range that holds the line (R8 writes an inline chain that
    // way, innermost first), and whether a later run names another outermost method, which R8 would print as
    // an alternative. Allocates nothing, since a crafted class may hold tens of thousands of entries.
    private static (int Start, int Count, bool Ambiguous)? FindRun(IReadOnlyList<ProguardMember> candidates, int line)
    {
        (int Start, int Count)? first = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].ObfStart is not { } start || candidates[i].ObfEnd is not { } end || line < start || line > end)
            {
                continue;
            }
            var j = i + 1;
            while (j < candidates.Count && candidates[j].ObfStart == start && candidates[j].ObfEnd == end)
            {
                j++;
            }
            if (first is not { } found)
            {
                first = (i, j - i);
            }
            else if (candidates[j - 1].NameId != candidates[found.Start + found.Count - 1].NameId)
            {
                return (found.Start, found.Count, true);
            }
            i = j - 1;
        }
        return first is { } chosen ? (chosen.Start, chosen.Count, false) : null;
    }

    // The first entry with no range, -1 when entries with no range name different methods, or null when
    // there is none.
    private static int? ToUnranged(IReadOnlyList<ProguardMember> candidates)
    {
        int? first = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].ObfStart is not null)
            {
                continue;
            }
            if (first is not { } found)
            {
                first = i;
            }
            else if (candidates[i].NameId != candidates[found].NameId)
            {
                return -1;
            }
        }
        return first;
    }

    private static ProguardFrameResult ToResult(
        ProguardClass cls, IReadOnlyList<ProguardMember> candidates, int start, int count, int line, string? thrown,
        ProguardWork? work)
    {
        if (count > MaxInlineChain)
        {
            return Undecided;
        }
        // The top frame compares each rewriteFrame rule's descriptor with the thrown class, a string as long as
        // a name may be, so each rule is paid for as several entries.
        var rules = 0;
        for (var i = start; thrown is not null && i < start + count; i++)
        {
            rules += candidates[i].Rewrites.Count;
        }
        if (work?.TrySpend(RuleCost * rules) == false)
        {
            return Undecided;
        }
        var chain = new List<ProguardMember>(count);
        for (var i = start; i < start + count; i++)
        {
            chain.Add(candidates[i]);
        }
        return chain.Exists(m => m.Outline)
            ? new ProguardFrameResult([], true)
            : new ProguardFrameResult(ToFrames(cls, Rewrite(chain, thrown), line), false);
    }

    private static List<ProguardMember> Rewrite(List<ProguardMember> chain, string? thrown)
    {
        var remove = thrown is null ? 0 : chain.SelectMany(m => m.Rewrites)
            .Where(r => r.ThrowsDescriptor == thrown).Sum(r => (long)r.RemoveInnerFrames);
        // A rule that removes the whole chain removes the frame, as R8's retrace does.
        return remove <= 0 ? chain : remove >= chain.Count ? [] : chain[(int)remove..];
    }

    // Synthesized frames are dropped first, so a frame is marked inlined only into one that is shown.
    private static List<RetracedFrame> ToFrames(ProguardClass cls, List<ProguardMember> chain, int line)
    {
        var shown = chain.Where(m => !m.Synthesized).ToList();
        return [.. shown.Select((m, i) => new RetracedFrame(m.OriginalClass ?? cls.Original, m.OriginalName,
            ToOriginalLine(m, line), i < shown.Count - 1))];
    }

    // Mapped through the range when the two ranges have one length; the range's start otherwise, which is
    // the first of the alternatives R8 prints for a range it cannot map one to one. An entry with no original
    // line keeps the frame's, except a catch-all, whose position is not a line.
    private static int ToOriginalLine(ProguardMember m, int line)
    {
        if (m.OrigStart is not { } origStart)
        {
            return m.IsCatchAll ? 0 : line;
        }
        if (m.OrigEnd is { } origEnd && m.ObfStart is { } obfStart && m.ObfEnd is { } obfEnd
            && origEnd - origStart == obfEnd - obfStart)
        {
            return origStart + (line - obfStart);
        }
        return origStart;
    }
}
