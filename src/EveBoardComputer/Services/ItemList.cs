using System.Text.RegularExpressions;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

internal static partial class ItemList
{
    internal sealed record Line(long TypeId, string Name, long Quantity, bool LoadedCharge);

    internal sealed record ParsedItems(List<Line> Lines, List<string> Unknown, string? ShipName)
    {
        internal bool IsFit => ShipName is not null;
        internal List<FitItemResolution> Resolutions { get; init; } = [];
    }

    /// <summary>Parse EFT fits, inventory copy-paste, quantities or comma-separated item names.</summary>
    internal static ParsedItems ParseItems(string text, SdeLite sde, bool fuzzy = true)
    {
        var lines = new List<Line>();
        if (FitEft.HasHeader(text))
        {
            var fit = FitEft.Parse(text, sde);
            if (fit.Hull is { } hull) lines.Add(new(hull.Id, hull.Name, 1, false));
            foreach (var line in fit.Lines)
            {
                if (line.Item is { } item) lines.Add(new(item.Id, item.Name, line.Quantity, false));
                if (line.Charge is { } charge) lines.Add(new(charge.Id, charge.Name, line.Quantity, true));
            }
            return new(lines, fit.Unknown, fit.Hull?.Name ?? fit.HullName) { Resolutions = fit.Resolutions };
        }

        var unknown = new List<string>();
        var raw = text.Replace("\r", "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (raw.Any(l => l.Contains(',') && !l.Contains('\t')))
        {
            var maxNameParts = 1 + sde.TypeByName.Keys.Select(n => n.Count(ch => ch == ',')).DefaultIfEmpty().Max();
            raw = raw.SelectMany(l => l.Contains('\t') ? new[] { l } : SplitItems(l, sde, maxNameParts)).ToList();
        }

        void Add(string name, long qty)
        {
            var hit = sde.TryResolveType(name, fuzzy);
            if (hit is null) { unknown.Add(name); return; }
            if (!fuzzy && qty <= 0) throw new ArgumentException("Quantity must be positive");
            lines.Add(new(hit.Value.Id, hit.Value.Name, Math.Max(1, qty), false));
        }

        foreach (var l in raw)
        {
            if (l.StartsWith("[Empty", StringComparison.OrdinalIgnoreCase)) continue;
            var tab = l.Split('\t');
            if (tab.Length >= 2 && long.TryParse(tab[1].Replace(",", "").Replace(".", "").Replace(" ", ""), out var tq))
                Add(tab[0].Trim(), tq);
            else
            {
                var (name, quantity) = ItemQuantity(l, sde);
                Add(name.Replace("/offline", "").Trim(), quantity);
            }
        }
        return new(lines, unknown, null);
    }

    private static IEnumerable<string> SplitItems(string line, SdeLite sde, int maxNameParts)
    {
        var parts = ItemSeparator().Split(line);
        for (var start = 0; start < parts.Length;)
        {
            var end = Math.Min(start + maxNameParts, parts.Length);
            // Prefer the longest exact name, with or without a quantity.
            for (; end > start + 1; end--)
            {
                var candidate = string.Join(",", parts, start, end - start).Trim();
                if (sde.TypeByName.ContainsKey(ItemQuantity(candidate, sde).Name))
                    break;
            }
            var entry = string.Join(",", parts, start, end - start).Trim();
            if (entry.Length > 0) yield return entry;
            start = end;
        }
    }

    private static (string Name, long Quantity) ItemQuantity(string entry, SdeLite sde)
    {
        if (sde.TypeByName.ContainsKey(entry)) return (entry, 1);
        var suffix = QtySuffix().Match(entry);
        if (suffix.Success && long.TryParse(suffix.Groups[2].Value.Replace(",", ""), out var amount))
            return (suffix.Groups[1].Value.Trim(), amount);
        var prefix = QtyPrefix().Match(entry);
        if (prefix.Success && long.TryParse(prefix.Groups[1].Value.Replace(",", ""), out amount))
            return (prefix.Groups[2].Value.Trim(), amount);
        return (entry, 1);
    }

    [GeneratedRegex(@",(?!(?<=\d,)\d{3}(?!\d))")]
    private static partial Regex ItemSeparator();

    [GeneratedRegex(@"^(.+?)\s+x\s?([\d,]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex QtySuffix();

    [GeneratedRegex(@"^([\d,]+)\s?x\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex QtyPrefix();
}
