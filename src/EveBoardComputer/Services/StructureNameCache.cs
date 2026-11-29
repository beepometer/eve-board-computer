using System.Collections.Concurrent;

namespace EveBoardComputer.Services;

/// <summary>
/// Player structures looked up through ESI (system and name), kept for a while instead of for the
/// life of the process: structures are renamed, unanchored, and docking access is granted or lost.
/// A structure we could not see into is asked again sooner than a known one.
/// </summary>
public sealed class StructureNameCache
{
    public static readonly TimeSpan KnownFor = TimeSpan.FromHours(6);
    public static readonly TimeSpan UnknownFor = TimeSpan.FromMinutes(30);
    private const int MaxEntries = 5000;

    private readonly ConcurrentDictionary<long, (DateTime At, (long System, string Name)? Value)> _entries = new();
    private readonly Func<DateTime> _now;

    public StructureNameCache() : this(() => DateTime.UtcNow) { }

    internal StructureNameCache(Func<DateTime> now) => _now = now;

    /// <summary>True with the cached answer (null = no access) while it is fresh.</summary>
    public bool TryGet(long structureId, out (long System, string Name)? value)
    {
        value = null;
        if (!_entries.TryGetValue(structureId, out var e)) return false;
        if (_now() - e.At >= (e.Value is null ? UnknownFor : KnownFor))
        {
            _entries.TryRemove(structureId, out _);
            return false;
        }
        value = e.Value;
        return true;
    }

    public void Set(long structureId, (long System, string Name)? value)
    {
        if (_entries.Count >= MaxEntries)
        {
            var now = _now();
            foreach (var (id, e) in _entries)
                if (now - e.At >= (e.Value is null ? UnknownFor : KnownFor))
                    _entries.TryRemove(id, out _);
            if (_entries.Count >= MaxEntries) _entries.Clear();
        }
        _entries[structureId] = (_now(), value);
    }

    public void Clear() => _entries.Clear();
}
