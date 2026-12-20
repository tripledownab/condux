// Reads and parses the classes a crash names from its mapping (ADR-0057): the process's cache first, then Postgres,
// within the crash's budget of class characters.
using Condux.Core.Proguard;
using Condux.Storage.Postgres;

namespace Condux.Storage.Proguard;

/// <summary>
/// The crash's sender chooses which classes it names and the mapping's uploader how large each is, so a crash
/// reads at most a budget of class text: the classes named fit in the order named (nearest the crash site
/// first) while their stored lengths fit, decided in Postgres from the names alone, so the answer is the same
/// whatever this process has kept, and a crash groups the same way every time. Only the bodies of classes that
/// fit and are not kept are read. A name the mapping lacks is remembered as missing, since every Android stack
/// names framework classes no app mapping holds.
/// </summary>
public sealed class ProguardClassReader(ProguardMappingRepository mappings, ProguardClassCache cache)
{
    /// <summary>The class characters one crash reads, twice the largest block an upload may hold and many times
    /// what a real crash's classes take.</summary>
    public const long MaxCharsPerCrash = 2L * ProguardMappingFile.MaxBlockChars;

    /// <summary>What the consumer reads to group a crash, inside a drain that handles one event at a time: a
    /// quarter of the largest block, so classes it has not kept cost tens of milliseconds to parse, still many
    /// times a real crash's classes. A frame whose class does not fit groups on its name as sent.</summary>
    public const long MaxCharsForGrouping = ProguardMappingFile.MaxBlockChars / 4;

    /// <summary>The classes of <paramref name="names"/> (obfuscated, or original when
    /// <paramref name="byOriginal"/>) that fit <paramref name="charsLeft"/>, and what is left of it.</summary>
    public async Task<(List<ProguardClass> Classes, long CharsLeft)> ReadAsync(
        ProguardMappingRef mapping, IReadOnlyList<string> names, bool byOriginal, long charsLeft,
        CancellationToken cancellationToken)
    {
        var kept = new Dictionary<string, ProguardClass>(StringComparer.Ordinal);
        var asked = new List<string>();
        foreach (var name in names)
        {
            if (!cache.TryGet(mapping, byOriginal, name, out var cls))
            {
                asked.Add(name);
            }
            else if (cls is not null)
            {
                kept[cls.Obfuscated] = cls;
                asked.Add(name);
            }
        }
        var rows = await mappings.ClassesAsync(mapping.Id, asked, byOriginal, charsLeft, kept.Keys, cancellationToken);
        var classes = new List<ProguardClass>();
        foreach (var row in rows.Where(r => r.Fits))
        {
            var cls = kept.GetValueOrDefault(row.Obfuscated);
            if (cls is null && row.Block is { } block)
            {
                cls = ProguardClass.Parse(block);
                cache.Keep(mapping, cls);
            }
            if (cls is not null)
            {
                classes.Add(cls);
                charsLeft -= cls.Chars;
            }
        }
        var found = rows.Select(r => byOriginal ? r.Original : r.Obfuscated).ToHashSet(StringComparer.Ordinal);
        foreach (var name in asked.Where(n => !found.Contains(n)))
        {
            cache.KeepMissing(mapping, byOriginal, name);
        }
        return (classes, charsLeft);
    }
}
