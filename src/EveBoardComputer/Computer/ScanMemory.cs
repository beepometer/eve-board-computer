using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>
/// Remembers the last Local and d-scan pastes so the next one can say what changed: who arrived
/// in Local, what is new on scan, and what is closing in (the distance column of two scans a few
/// seconds apart gives a speed: a ship covering AU per second is in warp, most likely toward you
/// if it was far and is now near). Pure; the clipboard watcher feeds it.
/// </summary>
public sealed class ScanMemory
{
    public const double KmPerAu = DScanParser.KmPerAu;

    // Replaced whole (the clipboard thread writes, the duel reads): read it once into a local
    private volatile LocalPaste? _local;

    private sealed record LocalPaste(HashSet<string> Names, long System, DateTime Time);
    private (List<DScanParser.Entry> Entries, DateTime Time)? _scan;
    private readonly object _resultsGate = new();
    private readonly Dictionary<(long? PilotId, string Kind), ScanResult> _results = [];

    internal sealed record ScanResult(string Kind, DateTime At, string? System, int Count,
        int? Arrived, int? Left, bool Warning, IReadOnlyList<string> Findings);

    internal void RecordResult(long? pilotId, ScanResult result)
    {
        lock (_resultsGate)
        {
            var key = (pilotId, result.Kind);
            if (!_results.TryGetValue(key, out var previous) || result.At >= previous.At)
                _results[key] = result;
        }
    }

    internal List<ScanResult> Results(long? pilotId)
    {
        lock (_resultsGate)
            return _results.Where(entry => entry.Key.PilotId == pilotId).Select(entry => entry.Value)
                .OrderByDescending(result => result.At).ToList();
    }

    public sealed record LocalDiff(List<string> Arrived, List<string> Left, TimeSpan Since);

    /// <summary>Remember a Local paste; the difference to the previous one in the same system within 30 minutes.</summary>
    public LocalDiff? Local(IEnumerable<string> names, long systemId, DateTime now)
    {
        var set = names.Select(n => n.Trim()).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        LocalDiff? diff = null;
        if (_local is { } prev && prev.System == systemId && now - prev.Time < TimeSpan.FromMinutes(30))
            diff = new LocalDiff(set.Except(prev.Names, StringComparer.OrdinalIgnoreCase).Order().ToList(),
                prev.Names.Except(set, StringComparer.OrdinalIgnoreCase).Order().ToList(), now - prev.Time);
        _local = new LocalPaste(set, systemId, now);
        return diff;
    }

    /// <summary>The names of the last Local paste, if it was in this system within <paramref name="maxAge"/> (default 10 minutes).</summary>
    public IReadOnlyList<string>? RecentLocal(long systemId, DateTime now, TimeSpan? maxAge = null)
        => _local is { } l && l.System == systemId && systemId != 0 && now - l.Time < (maxAge ?? TimeSpan.FromMinutes(10)) ? l.Names.Order().ToList() : null;

    public sealed record Closing(string Name, string Type, double FromAu, double ToAu, double AuPerSecond);
    public sealed record ScanDiff(List<string> NewTypes, List<Closing> Closing, bool CombatProbes, TimeSpan Since);

    /// <summary>Remember a d-scan paste; what is new and what is closing compared with the previous one (within 3 minutes).</summary>
    public ScanDiff Scan(string text, DateTime now)
    {
        var entries = DScanParser.Parse(text);
        var probes = entries.Any(e => e.Type.Contains("Combat Scanner Probe", StringComparison.OrdinalIgnoreCase));
        var diff = new ScanDiff([], [], probes, TimeSpan.Zero);
        if (_scan is { } prev && now - prev.Time < TimeSpan.FromMinutes(3))
        {
            var dt = Math.Max(1, (now - prev.Time).TotalSeconds);
            var before = prev.Entries.GroupBy(e => e.Type).ToDictionary(g => g.Key, g => g.Count());
            var newTypes = entries.GroupBy(e => e.Type).Where(g => g.Count() > before.GetValueOrDefault(g.Key))
                .Select(g => g.Count() - before.GetValueOrDefault(g.Key) is var n && n > 1 ? $"{n}× {g.Key}" : g.Key).ToList();
            // Same name and type in both scans (player ship names are usually unique enough)
            var closing = new List<Closing>();
            foreach (var e in entries.Where(e => e.Km is not null))
                if (prev.Entries.FirstOrDefault(p => p.Name == e.Name && p.Type == e.Type && p.Km is not null) is { Km: { } was } && was - e.Km!.Value > 0.5 * KmPerAu)
                {
                    var auPerS = (was - e.Km.Value) / KmPerAu / dt;
                    closing.Add(new Closing(e.Name, e.Type, Math.Round(was / KmPerAu, 1), Math.Round(e.Km.Value / KmPerAu, 1), Math.Round(auPerS, 2)));
                }
            diff = new ScanDiff(newTypes, closing.OrderBy(c => c.ToAu).ToList(), probes, now - prev.Time);
        }
        _scan = (entries, now);
        return diff;
    }
}
