// The classes of R8 mappings a process has read and parsed, and the names they lack, kept so a crash that
// repeats neither reads its classes from Postgres nor parses them again (ADR-0057). One per process, shared by the read pass and the
// consumer's grouping pass.
using Condux.Core.Proguard;
using Condux.Storage.Postgres;
using Microsoft.Extensions.Caching.Memory;

namespace Condux.Storage.Proguard;

/// <summary>
/// Keyed by the mapping's id and upload time as well as the class name, since an upload of the same build
/// keeps the row's id and replaces its classes. Bounded by estimated bytes: a class's author chooses its size,
/// and the crash's sender chooses which names are asked for.
/// </summary>
public sealed class ProguardClassCache : IDisposable
{
    /// <summary>The estimated bytes all kept entries may take.</summary>
    private const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>An entry past this is not kept. The largest class an upload may hold fits: a method line is at
    /// least 11 characters with its newline (<c>v m() -> a</c>), so it holds at most about 91,000, which the
    /// estimate below puts under 32 MB.</summary>
    private const long MaxEntryBytes = 32L * 1024 * 1024;

    // Per entry: the cache's entry, the tuple key and the string headers, besides the characters.
    private const long EntryOverhead = 400;

    // Per parsed method: its record, its strings' headers, its list slot and, when its name is its own, an entry
    // and a list in the class's index by name, besides the characters, which the class's own length stands for.
    // Measured against the heap (heap minus fragmentation), a parsed class held less than its estimate in every
    // shape tried, at most 0.91 of it: distinct names, qualified or not, one name, one-character names,
    // short lines, ranges, and outline positions, rules or the synthesized marker on every method.
    private const long MemberOverhead = 320;

    // Per outline position or rewrite rule a method holds: a dictionary entry with its share of the buckets, or a
    // rule's record and its descriptor's header.
    private const long RuleOverhead = 96;

    // Stands for a name the mapping does not hold.
    private static readonly object Missing = new();

    private readonly MemoryCache _blocks = new(new MemoryCacheOptions { SizeLimit = MaxBytes });

    /// <summary>Whether this name was kept, looked up by its obfuscated name (<paramref name="byOriginal"/>
    /// false) or its original name; <paramref name="cls"/> is null for a name the mapping lacks.</summary>
    public bool TryGet(ProguardMappingRef mapping, bool byOriginal, string name, out ProguardClass? cls)
    {
        cls = null;
        if (!_blocks.TryGetValue(ToKey(mapping, byOriginal, name), out var kept))
        {
            return false;
        }
        // An original name keeps only the obfuscated name it stands for, so a class is held and charged once.
        if (kept is string obfuscated && !_blocks.TryGetValue(ToKey(mapping, false, obfuscated), out kept))
        {
            return false;
        }
        cls = kept as ProguardClass;
        return cls is not null || ReferenceEquals(kept, Missing);
    }

    public void Keep(ProguardMappingRef mapping, ProguardClass cls)
    {
        var size = EntryOverhead + MemberOverhead * cls.Members.Count
            + RuleOverhead * cls.Members.Sum(m => (long)(m.OutlineCallsite?.Count ?? 0) + m.Rewrites.Count)
            + 2L * (cls.Chars + cls.Original.Length + cls.Obfuscated.Length);
        if (size > MaxEntryBytes)
        {
            return;
        }
        _blocks.Set(ToKey(mapping, false, cls.Obfuscated), cls, new MemoryCacheEntryOptions { Size = size });
        _blocks.Set(ToKey(mapping, true, cls.Original), cls.Obfuscated,
            new MemoryCacheEntryOptions { Size = EntryOverhead + 2L * cls.Original.Length });
    }

    public void KeepMissing(ProguardMappingRef mapping, bool byOriginal, string name)
    {
        var size = EntryOverhead + 2L * name.Length;
        if (size <= MaxEntryBytes)
        {
            _blocks.Set(ToKey(mapping, byOriginal, name), Missing, new MemoryCacheEntryOptions { Size = size });
        }
    }

    public void Dispose() => _blocks.Dispose();

    private static (Guid, DateTimeOffset, bool, string) ToKey(ProguardMappingRef mapping, bool byOriginal, string name) =>
        (mapping.Id, mapping.UploadedAt, byOriginal, name);
}
