using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>Recent clipboard snapshots and comparisons for a known pilot and system.</summary>
public sealed class ScanMemory
{
    internal readonly record struct Scope(long PilotId, long SystemId)
    {
        internal static Scope? For(PilotFix fix) => fix.Who is { CharacterId: > 0 } who && fix.SystemId > 0
            ? new(who.CharacterId, fix.SystemId) : null;
    }

    internal sealed record ScanCapture(Guid Id, DateTime At, IReadOnlyList<string> Lines);

    internal sealed record ScanResult(string Kind, DateTime At, string System, string? Summary,
        bool Warning, IReadOnlyList<string> Findings)
    {
        public Guid CaptureId { get; init; } = Guid.NewGuid();
        public ScanCapture? Previous { get; init; }
        public string? Pilot { get; init; }
        public string? Ship { get; init; }
        public IReadOnlyList<string> ShareLines { get; init; } = [];
        public IReadOnlyList<string> HullCounts { get; init; } = [];

        internal ShareReport Share() => new(Kind, ShareReport.Stamp(At), ShareReport.Clean(Pilot), ShareReport.Clean(Ship),
            ShareReport.Clean(System), ShareLines);
    }

    internal sealed record LocalDiff(List<string> Arrived, List<string> Left);
    private sealed record LocalPaste(HashSet<string> Names, DateTime At);
    private sealed record ScanPaste(Dictionary<string, int> Types, DateTime At);

    private sealed class History
    {
        public DateTime At;
        public long Revision;
        public LocalPaste? Local;
        public ScanPaste? Scan;
        public readonly Dictionary<string, ScanResult> Results = [];
    }

    private readonly object _gate = new();
    private readonly Dictionary<Scope, History> _history = [];
    private long _revision;

    private History HistoryFor(Scope scope, DateTime at)
    {
        if (!_history.TryGetValue(scope, out var history))
        {
            if (_history.Count >= 32)
                _history.Remove(_history.MinBy(pair => pair.Value.At).Key);
            _history.Add(scope, history = new());
        }
        if (at > history.At) history.At = at;
        return history;
    }

    internal void RecordResult(Scope scope, ScanResult result)
    {
        lock (_gate)
        {
            var history = HistoryFor(scope, result.At);
            if (!history.Results.TryGetValue(result.Kind, out var previous) || result.At >= previous.At)
            {
                var comparisonWindow = result.Kind == "D-scan" ? TimeSpan.FromMinutes(3) : TimeSpan.FromMinutes(30);
                var pair = previous is null ? result.Previous
                    : result.At == previous.At ? previous.Previous
                    : result.At - previous.At < comparisonWindow ? new ScanCapture(previous.CaptureId, previous.At, previous.ShareLines)
                    : null;
                history.Results[result.Kind] = result with { Previous = pair };
                history.Revision = ++_revision;
            }
        }
    }

    internal void CompleteResult(Scope scope, ScanResult result)
    {
        lock (_gate)
        {
            if (!_history.TryGetValue(scope, out var history) || !history.Results.TryGetValue(result.Kind, out var pending)
                || pending.CaptureId != result.CaptureId) return;
            history.Results[result.Kind] = result with { Previous = pending.Previous };
            history.Revision = ++_revision;
        }
    }

    internal List<ScanResult> Results(Scope? scope)
    {
        lock (_gate)
            return scope is { } key && _history.TryGetValue(key, out var history)
                ? history.Results.Values.OrderByDescending(result => result.At).ToList() : [];
    }

    internal long Revision(Scope? scope)
    {
        lock (_gate)
            return scope is { } key ? _history.GetValueOrDefault(key)?.Revision ?? 0 : 0;
    }

    internal LocalDiff? Local(Scope scope, IEnumerable<string> names, DateTime now)
    {
        var set = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            var history = HistoryFor(scope, now);
            var prev = history.Local;
            if (prev is not null && now <= prev.At) return null;
            history.Local = new(set, now);
            return prev is not null && now - prev.At < TimeSpan.FromMinutes(30)
                ? new(set.Except(prev.Names, set.Comparer).Order().ToList(),
                    prev.Names.Except(set, set.Comparer).Order().ToList()) : null;
        }
    }

    internal IReadOnlyList<string>? RecentLocal(Scope? scope, DateTime now)
    {
        lock (_gate)
            return scope is { } key && _history.GetValueOrDefault(key)?.Local is { } local
                && now >= local.At && now - local.At < TimeSpan.FromMinutes(10) ? local.Names.Order().ToList() : null;
    }

    internal List<string> Scan(Scope scope, IReadOnlyList<DScanParser.Entry> entries, DateTime now)
    {
        var types = entries.GroupBy(e => e.Type, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            var history = HistoryFor(scope, now);
            var prev = history.Scan;
            if (prev is not null && now <= prev.At) return [];
            history.Scan = new(types, now);
            if (prev is null || now - prev.At >= TimeSpan.FromMinutes(3)) return [];
            // A copy has no range, angle or observer position. Report additions to the copy only.
            return types.Select(pair => (pair.Key, Added: pair.Value - prev.Types.GetValueOrDefault(pair.Key)))
                .Where(x => x.Added > 0).Select(x => x.Added > 1 ? $"{x.Added}× {x.Key}" : x.Key).ToList();
        }
    }
}
