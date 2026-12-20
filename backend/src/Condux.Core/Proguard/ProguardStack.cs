// Retraces a whole Java stack, innermost frame first: the part of R8's retrace that spans frames (an outline
// carries its line to the frame that called it, and rewriteFrame rules apply to the top frame only).

namespace Condux.Core.Proguard;

/// <summary>A frame as the event carries it: the class (module), the method (function) and the line, 0 when
/// absent.</summary>
public sealed record ObfuscatedFrame(string Class, string Method, int Line);

/// <summary>What one input frame became. <see cref="Frames"/> null means the frame is kept as sent (its class
/// is not in the mapping); a frame whose class is known but whose method the mapping cannot decide comes
/// back as one frame with the original class and the method and line as sent. Empty means the frame was
/// dropped (synthesized, or an outline).</summary>
public sealed record RetracedStackFrame(IReadOnlyList<RetracedFrame>? Frames);

/// <summary>
/// The entries one event's retrace may scan, shared by its stacks. A class's entries are scanned once per frame
/// that names it, and an uploader chooses how many a class holds, so the scan is paid for rather than trusted.
/// </summary>
public sealed class ProguardWork(long entries)
{
    /// <summary>What one event may scan: hundreds of times what a real crash needs, a few milliseconds.</summary>
    public const long PerEvent = 2_000_000;

    private long _left = entries;

    /// <summary>Whether <paramref name="cost"/> entries were still left to scan, spending them if so.</summary>
    public bool TrySpend(long cost)
    {
        if (cost > _left)
        {
            return false;
        }
        _left -= cost;
        return true;
    }
}

public static class ProguardStack
{
    /// <summary>
    /// Retraces <paramref name="frames"/>, innermost first, as R8 does. <paramref name="classOf"/> finds an
    /// obfuscated class's mapping, or null. <paramref name="thrownClass"/> is the thrown exception's original
    /// class name (deobfuscated by the caller), for the top frame's <c>rewriteFrame</c> rules.
    /// </summary>
    public static IReadOnlyList<RetracedStackFrame> Retrace(
        IReadOnlyList<ObfuscatedFrame> frames, Func<string, ProguardClass?> classOf, string? thrownClass,
        ProguardWork? work = null)
    {
        var results = new List<RetracedStackFrame>(frames.Count);
        // A frame repeated in one stack is retraced once, so repeating it costs a crafted class's scan once.
        var seen = new Dictionary<(string, string, int, int?, bool), ProguardFrameResult>();
        int? carried = null;
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (classOf(frame.Class) is not { } cls)
            {
                results.Add(new RetracedStackFrame(null));
                carried = null;
                continue;
            }
            var thrown = i == 0 && thrownClass is not null ? ToDescriptor(thrownClass) : null;
            var key = (frame.Class, frame.Method, frame.Line, carried, i == 0);
            if (!seen.TryGetValue(key, out var result))
            {
                result = ProguardRetrace.RetraceFrame(cls, frame.Method, frame.Line, carried, thrown, work);
                seen[key] = result;
            }
            if (result.IsOutline)
            {
                carried = frame.Line;
                results.Add(new RetracedStackFrame([]));
                continue;
            }
            carried = null;
            results.Add(new RetracedStackFrame(
                result.Frames ?? [new RetracedFrame(cls.Original, frame.Method, frame.Line, false)]));
        }
        return results;
    }

    /// <summary>A class name as a JVM type descriptor, the form <c>rewriteFrame</c> conditions name.</summary>
    private static string ToDescriptor(string className) => "L" + className.Replace('.', '/') + ";";
}
