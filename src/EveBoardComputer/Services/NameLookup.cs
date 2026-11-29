using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>Resolved names and compact diagnostics for the IDs that still have no name.</summary>
internal sealed class NameLookup
{
    private readonly Dictionary<string, List<long>> _failures = [];

    internal Dictionary<long, UniverseName> Entries { get; } = [];

    internal void Add(long id, string name, string category)
        => Entries[id] = new UniverseName { Id = id, Name = name, Category = category };

    internal string? Name(long id) => Entries.GetValueOrDefault(id)?.Name;

    internal string DisplayName(long id) => Name(id) ?? $"Unknown (ID {id})";

    internal void Report(IEnumerable<long> ids, string reason)
    {
        if (!_failures.TryGetValue(reason, out var failed))
            _failures[reason] = failed = [];
        failed.AddRange(ids);
    }

    internal List<string>? Unavailable
    {
        get
        {
            const int sampleSize = 8;
            var problems = new List<string>();
            foreach (var (reason, ids) in _failures)
            {
                var missing = ids.Where(id => !Entries.ContainsKey(id)).Distinct().ToArray();
                if (missing.Length == 0)
                    continue;
                var sample = string.Join(", ", missing.Take(sampleSize));
                var more = missing.Length > sampleSize ? $" (+{missing.Length - sampleSize} more)" : "";
                problems.Add($"{reason} for ID(s) {sample}{more}");
            }
            return problems.Count == 0 ? null : problems;
        }
    }
}
