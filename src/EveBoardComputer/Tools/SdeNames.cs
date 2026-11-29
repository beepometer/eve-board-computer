using System.Globalization;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tools;

/// <summary>
/// Names in CCP's static data, the same way in every tool: an ID or the exact in-game name
/// (case-insensitive) always works; <c>fuzzy</c> also takes the shortest published name containing
/// the text ("Hobgoblin" finds "Hobgoblin I"). A miss is one <see cref="NotFoundException"/> with
/// the closest names ("did you mean").
/// </summary>
public static class SdeNames
{
    /// <summary>The type's name, or its ID when the static data does not know it.</summary>
    public static string TypeName(this SdeLite sde, long typeId)
        => sde.Types.TryGetValue(typeId, out var t) ? t.Name : typeId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The solar system's name, or its ID when unknown.</summary>
    public static string SystemName(this SdeLite sde, long systemId)
        => sde.Systems.TryGetValue(systemId, out var s) ? s.Name : systemId.ToString(CultureInfo.InvariantCulture);

    /// <summary>A type by ID or exact published name; with <paramref name="fuzzy"/> also by the shortest published name containing the text.</summary>
    public static (long Id, string Name)? TryResolveType(this SdeLite sde, string text, bool fuzzy = false)
    {
        var t = text.Trim();
        if (t.Length == 0)
            return null;
        if (long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && sde.Types.TryGetValue(id, out var byId))
            return (id, byId.Name);
        if (sde.TypeByName.TryGetValue(t, out id))
            return (id, sde.Types[id].Name);
        if (!fuzzy)
            return null;
        // A name that starts with the text, else one with a word that does ("navy comet"), shortest first.
        // Never a match inside a word: "Rifer" must not become "'Thurifer' Large Cap Battery" (a typo
        // gets a "did you mean" from ResolveType instead of a silent, possibly expensive, wrong item).
        var published = sde.Types.Where(kv => kv.Value.Published).Select(kv => (Id: kv.Key, kv.Value.Name)).ToList();
        static bool WordStarts(string name, string text)
            => name.StartsWith(text, StringComparison.OrdinalIgnoreCase)
               || name.Split(' ', '-', '\'', '(').Any(w => w.StartsWith(text, StringComparison.OrdinalIgnoreCase))
               || (text.Contains(' ') && name.Contains(" " + text, StringComparison.OrdinalIgnoreCase));
        var hit = published.Where(p => p.Name.StartsWith(t, StringComparison.OrdinalIgnoreCase))
            .Concat(published.Where(p => WordStarts(p.Name, t)))
            .OrderBy(p => p.Name.StartsWith(t, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(p => p.Name.Length).ThenBy(p => p.Id)
            .FirstOrDefault();
        return hit.Id == 0 ? null : (hit.Id, hit.Name);
    }

    /// <summary>Like <see cref="TryResolveType"/>, or a "did you mean" error naming what was looked for (<paramref name="kind"/>: item, ship, booster...).</summary>
    public static (long Id, string Name) ResolveType(this SdeLite sde, string text, bool fuzzy = false, string kind = "item")
        => sde.TryResolveType(text, fuzzy)
           ?? throw new NotFoundException(kind, text, Suggest(sde.TypeByName.Keys, text));

    /// <summary>A solar system by ID or exact name (case-insensitive).</summary>
    public static long? TryResolveSystem(this SdeLite sde, string text)
    {
        var t = text.Trim();
        if (long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && sde.Systems.ContainsKey(id))
            return id;
        return sde.SystemByName.TryGetValue(t, out id) ? id : null;
    }

    /// <summary>Like <see cref="TryResolveSystem"/>, or a "did you mean" error.</summary>
    public static long ResolveSystem(this SdeLite sde, string text)
        => sde.TryResolveSystem(text) ?? throw new NotFoundException("system", text, Suggest(sde.SystemByName.Keys, text));

    /// <summary>
    /// Up to <paramref name="max"/> names close to what was typed: names that start with or contain it first
    /// (shortest first), then small typos (edit distance up to a third of the length).
    /// </summary>
    public static List<string> Suggest(IEnumerable<string> names, string query, int max = 3)
    {
        var q = query.Trim();
        if (q.Length < 2)
            return [];
        var all = names as ICollection<string> ?? names.ToList();
        var containing = all.Where(n => n.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(n => n.Length).ThenBy(n => n, StringComparer.Ordinal)
            .Take(max).ToList();
        if (containing.Count >= max)
            return containing;
        var limit = Math.Max(1, q.Length / 3);
        var lower = q.ToLowerInvariant();
        var close = all.Where(n => Math.Abs(n.Length - q.Length) <= limit && !containing.Contains(n))
            .Select(n => (Name: n, Distance: Distance(lower, n.ToLowerInvariant(), limit)))
            .Where(x => x.Distance <= limit)
            .OrderBy(x => x.Distance).ThenBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.Ordinal)
            .Select(x => x.Name);
        return containing.Concat(close).Take(max).ToList();
    }

    /// <summary>Levenshtein distance, giving up (returning limit + 1) once it must exceed <paramref name="limit"/>.</summary>
    private static int Distance(string a, string b, int limit)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var rowMin = current[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                rowMin = Math.Min(rowMin, current[j]);
            }
            if (rowMin > limit) return limit + 1;
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
