// The read-time pass that turns an Android crash's R8-obfuscated Java frames and exception class back into the
// original names (ADR-0057), through the build's mapping in Postgres. Used by EventSymbolication and, before
// grouping, by the consumer.
using Condux.Core.Events;
using Condux.Core.Proguard;
using Condux.Storage.Postgres;

namespace Condux.Storage.Proguard;

/// <summary>
/// Retraces each exception's stack of a Java event as R8's retrace would (<see cref="ProguardStack"/>), with
/// the mapping found by the event's ProGuard UUIDs or its release and dist. A frame the mapping does not know
/// is kept as sent. The work is bounded whatever the sender and the uploader choose: the frames retraced per
/// event, the classes looked up and the characters of class text read (<see cref="ProguardClassReader"/>), and
/// the frames written once inline chains are expanded.
/// </summary>
public sealed class ProguardSymbolicator(ProguardMappingRepository mappings, ProguardClassReader classReader)
{
    /// <summary>The most distinct classes one event looks up, taken from the crash site backwards.</summary>
    private const int MaxClasses = 128;

    /// <summary>The most ProGuard UUIDs one event's lookup names; an app carries one per build.</summary>
    private const int MaxUuids = 8;

    /// <summary>The most frames one event retraces, from the last exception's crashing frame backwards; the
    /// rest stay as sent.</summary>
    private const int MaxFramesRetraced = 512;

    /// <summary>The most characters of names one event's renamed exceptions and retraced frames may be written
    /// with, counting each frame's file at the longest it may be, which also caps the frames expansion can add
    /// to about a thousand; a real crash's names take a few thousand characters.</summary>
    private const long MaxWrittenChars = 256 * 1024;

    /// <summary>Retraces <paramref name="e"/>, reading at most <paramref name="maxChars"/> characters of class
    /// text.</summary>
    public async Task<Event> SymbolicateAsync(
        long projectId, Event e, CancellationToken cancellationToken = default,
        long maxChars = ProguardClassReader.MaxCharsPerCrash)
    {
        if (e.Platform != "java" || e.Exceptions.Count == 0)
        {
            return e;
        }
        var uuids = e.DebugImages
            .Where(i => i.Type == "proguard" && Guid.TryParse(i.DebugId, out _))
            .Select(i => Guid.Parse(i.DebugId!)).Distinct().Take(MaxUuids).ToList();
        if (await mappings.FindAsync(projectId, e.Release, e.Dist, uuids, cancellationToken) is not { } mapping)
        {
            return e;
        }

        var allowances = ToFrameAllowances(e);
        var classes = new Dictionary<string, ProguardClass>(StringComparer.Ordinal);
        var sourceFiles = new Dictionary<string, string?>(StringComparer.Ordinal);
        var (read, charsLeft) = await classReader.ReadAsync(
            mapping, ToWantedClasses(e, allowances), byOriginal: false, maxChars, cancellationToken);
        foreach (var cls in read)
        {
            classes[cls.Obfuscated] = cls;
            sourceFiles[cls.Original] = cls.SourceFile;
        }
        if (classes.Count == 0)
        {
            return e;
        }

        var work = new ProguardWork(ProguardWork.PerEvent);
        var retraced = e.Exceptions.Select((ex, i) => Retrace(ex, allowances[i], classes, work)).ToList();
        Cap(retraced);
        // An inlined frame of another class takes that class's source file, read in one more query.
        var missing = retraced.SelectMany(r => r.Results).SelectMany(r => r.Frames ?? [])
            .Select(f => f.Class).Where(c => !sourceFiles.ContainsKey(c)).Distinct().Take(MaxClasses).ToList();
        var (inlined, _) = await classReader.ReadAsync(mapping, missing, byOriginal: true, charsLeft, cancellationToken);
        foreach (var cls in inlined)
        {
            sourceFiles[cls.Original] = cls.SourceFile;
        }
        return e with { Exceptions = [.. e.Exceptions.Zip(retraced, (ex, r) => Rewrite(ex, r, sourceFiles))] };
    }

    // What retracing may write is capped per event in characters of names, from the last exception's crash site
    // backwards. A result past it is dropped, leaving its frame as sent, before anything reads the results further.
    private static void Cap(List<StackResult> stacks)
    {
        var chars = MaxWrittenChars;
        for (var s = stacks.Count - 1; s >= 0; s--)
        {
            // The exception's own type is a rename too, and an event may carry as many exceptions as it likes.
            if (stacks[s].ExceptionClass is { } renamed)
            {
                if (renamed.Length > chars)
                {
                    stacks[s] = stacks[s] with { ExceptionClass = null };
                }
                else
                {
                    chars -= renamed.Length;
                }
            }
            var results = stacks[s].Results;
            for (var i = 0; i < results.Count; i++)
            {
                if (results[i].Frames is not { } frames)
                {
                    continue;
                }
                // The class is written as the module and, with no source file, again in the file's name.
                var cost = frames.Sum(f => 2L * f.Class.Length + f.Method.Length + ProguardClass.MaxNameChars + ".java".Length);
                if (cost > chars)
                {
                    results[i] = new RetracedStackFrame(null);
                    continue;
                }
                chars -= cost;
            }
        }
    }

    // How many innermost frames of each exception are retraced: the event's allowance, spent from the last
    // exception's crashing frame backwards, where the dashboard looks first.
    private static int[] ToFrameAllowances(Event e)
    {
        var allowances = new int[e.Exceptions.Count];
        var left = MaxFramesRetraced;
        for (var i = e.Exceptions.Count - 1; i >= 0; i--)
        {
            allowances[i] = Math.Min(left, e.Exceptions[i].Stacktrace?.Frames.Count ?? 0);
            left -= allowances[i];
        }
        return allowances;
    }

    // Every exception's class and the class of every frame it retraces, in that same order, so a cap spends its
    // places where the dashboard looks first. A name longer than a mapping may hold is no class of it.
    private static List<string> ToWantedClasses(Event e, int[] allowances) =>
        [.. Enumerable.Range(0, e.Exceptions.Count).Reverse()
            .SelectMany(i => (e.Exceptions[i].Stacktrace?.Frames ?? []).AsEnumerable().Reverse().Take(allowances[i])
                .Select(f => f.Module).Prepend(ToClassName(e.Exceptions[i])))
            .OfType<string>()
            .Where(c => c.Length > 0 && System.Text.Encoding.UTF8.GetByteCount(c) <= ProguardMappingFile.MaxNameBytes)
            .Distinct(StringComparer.Ordinal).Take(MaxClasses)];

    private static string? ToClassName(ExceptionValue ex) =>
        string.IsNullOrEmpty(ex.Type) ? null : string.IsNullOrEmpty(ex.Module) ? ex.Type : $"{ex.Module}.{ex.Type}";

    private sealed record StackResult(string? ExceptionClass, IReadOnlyList<Frame> Frames,
        List<RetracedStackFrame> Results);

    private static StackResult Retrace(
        ExceptionValue ex, int allowance, Dictionary<string, ProguardClass> classes, ProguardWork work)
    {
        var thrown = ToClassName(ex) is { } name && classes.TryGetValue(name, out var cls) ? cls.Original : null;
        // Stored oldest first, crashing frame last; retraced innermost first.
        var frames = (ex.Stacktrace?.Frames ?? []).Reverse().ToList();
        // A frame past the event's allowance names no class, so it is kept as sent.
        var input = frames.Select((f, i) => new ObfuscatedFrame(i < allowance ? f.Module ?? "" : "", f.Function ?? "", f.Lineno))
            .ToList();
        var results = ProguardStack.Retrace(input,
            c => c.Length > 0 && classes.TryGetValue(c, out var found) ? found : null,
            thrown ?? ToClassName(ex), work);
        return new StackResult(thrown, frames, [.. results]);
    }

    private static ExceptionValue Rewrite(ExceptionValue ex, StackResult r, Dictionary<string, string?> sourceFiles)
    {
        var rewritten = ex;
        if (r.ExceptionClass is { } original)
        {
            var dot = original.LastIndexOf('.');
            rewritten = rewritten with
            {
                Module = dot < 0 ? null : original[..dot],
                Type = dot < 0 ? original : original[(dot + 1)..],
            };
        }
        if (ex.Stacktrace is null || r.Results.All(x => x.Frames is null))
        {
            return rewritten;
        }
        var innermostFirst = new List<Frame>();
        foreach (var (frame, result) in r.Frames.Zip(r.Results))
        {
            if (result.Frames is null)
            {
                innermostFirst.Add(frame);
                continue;
            }
            innermostFirst.AddRange(result.Frames.Select(f => ToFrame(frame, f, sourceFiles)));
        }
        innermostFirst.Reverse();
        return rewritten with { Stacktrace = ex.Stacktrace with { Frames = innermostFirst } };
    }

    // The outermost frame of a chain is the frame as sent, renamed, and keeps what the SDK captured with it (its
    // variables and source context). The frames inlined into it carry only their names, so expansion cannot
    // copy a sender's payload once per inlined frame.
    private static Frame ToFrame(Frame sent, RetracedFrame f, Dictionary<string, string?> sourceFiles)
    {
        var file = ProguardRetrace.ToFileName(f.Class, sourceFiles.GetValueOrDefault(f.Class));
        return f.Inlined
            ? new Frame { Module = f.Class, Function = f.Method, Lineno = f.Line, Filename = file, InApp = sent.InApp, Inlined = true }
            : sent with { Module = f.Class, Function = f.Method, Lineno = f.Line, Filename = file, Inlined = false };
    }
}
