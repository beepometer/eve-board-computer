using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tools;

internal sealed record LookupExcerpt(string source, string title, string url, string excerpt,
    string? date = null, string? version = null, string? conflict = null);

internal static partial class LookupEvidence
{
    internal const string Patch = "CCP patch notes", Wiki = "EVE University wiki (CC BY-SA)";

    // The archive returns the same immutable snapshot until refresh. Build postings once per
    // snapshot so subsequent questions only visit paragraphs containing a query term.
    private sealed class PatchIndex
    {
        internal readonly List<(PatchArticle Article, PatchParagraph Row)> Rows = [];
        internal readonly Dictionary<string, List<(int Id, int Frequency)>> Postings = new(StringComparer.Ordinal);

        internal PatchIndex(PatchArticle[] articles)
        {
            foreach (var article in articles)
            foreach (var row in article.Paragraphs)
            {
                foreach (var (term, frequency) in LookupQuery.Lexemes(row.Section + " " + row.Text).CountBy(t => t))
                {
                    if (!Postings.TryGetValue(term, out var hits)) Postings[term] = hits = [];
                    hits.Add((Rows.Count, frequency));
                }
                Rows.Add((article, row));
            }
        }
    }

    private static readonly ConditionalWeakTable<PatchArticle[], PatchIndex> Indexes = new();

    internal static LookupExcerpt[] SearchPatches(PatchArticle[] articles, LookupQuery query)
    {
        var index = Indexes.GetValue(articles, static a => new PatchIndex(a));
        var scores = new Dictionary<int, (double Weight, int Matches)>();
        foreach (var term in query.Terms)
        {
            if (!index.Postings.TryGetValue(term, out var hits)) continue;
            var rarity = Math.Log(1 + (double)index.Rows.Count / hits.Count);
            foreach (var (id, frequency) in hits)
            {
                var score = scores.GetValueOrDefault(id);
                scores[id] = (score.Weight + rarity * (1 + .25 * Math.Log(frequency)), score.Matches + 1);
            }
        }
        bool wantsFixes = query.Has("bug", "bugs", "fix", "fixed", "issue", "error", "broken");
        var ranked = scores.Select(hit =>
        {
            var (article, row) = index.Rows[hit.Key];
            var score = hit.Value.Weight * (1 + Math.Min(4, hit.Value.Matches) * .2);
            if (!wantsFixes && row.Text.StartsWith("Fixed ", StringComparison.OrdinalIgnoreCase)) score *= .7;
            return (Article: article, Row: row, Score: score / (1 + Math.Max(0, row.Text.Length - 500) / 2200d));
        }).OrderByDescending(r => r.Score).ThenByDescending(r => r.Row.Date, StringComparer.Ordinal)
            .ThenBy(r => r.Article.Url, StringComparer.Ordinal).Take(8).ToArray();
        if (ranked.Length == 0) return [];
        return ranked.TakeWhile(r => r.Score >= ranked[0].Score * .55)
            .Select(r => new LookupExcerpt(Patch, r.Row.Section, r.Article.Url +
                (r.Row.Anchor.Length > 0 ? "#" + Uri.EscapeDataString(r.Row.Anchor) : ""),
                Excerpt(r.Row.Text, query), r.Row.Date, r.Article.Version)).ToArray();
    }

    internal static string Excerpt(string text, LookupQuery query, int length = 750)
    {
        if (text.Length <= length) return text;
        // Pick the most relevant window so a late match isn't lost to a long introduction.
        var start = Enumerable.Range(0, 1 + (text.Length - 1) / (length / 2)).Select(i => i * (length / 2))
            .OrderByDescending(i => LookupQuery.Tokens(text.Substring(i, Math.Min(length, text.Length - i))).Count(query.Terms.Contains))
            .First();
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        return (start > 0 ? "…" : "") + ToolOutput.Excerpt(text[start..], length);
    }

    internal static LookupExcerpt[] Merge(IEnumerable<LookupExcerpt> inputs)
    {
        var rows = inputs.Distinct().ToArray();
        var conflicts = new Dictionary<LookupExcerpt, string>();
        foreach (var patch in rows.Where(r => r.source == Patch))
        foreach (var other in rows.Where(r => r != patch && r.url != patch.url))
        {
            if (!RelatedChange(patch, other)) continue;
            string otherName = other.source == Wiki ? "wiki" : other.source;
            string label = $"Patch {patch.version} ({patch.date})";
            string note = other.date is null
                ? $"{label} changes the rule quoted by {otherName}; its date is unknown."
                : string.CompareOrdinal(patch.date, other.date) > 0
                    ? $"{label} supersedes the older {otherName} value ({other.date})."
                    : $"{otherName} ({other.date}) and {label} give different rules. Check the newer source.";
            conflicts.TryAdd(patch, note);
            conflicts.TryAdd(other, note);
        }
        // Two references may give different values directly, without either describing
        // a transition. Require a named subject, the same metric, and comparable units.
        var measurements = rows.Select(r => (Row: r, Values: Measurements(r.excerpt))).Where(r => r.Values.Count > 0).ToArray();
        for (int i = 0; i < measurements.Length; i++)
        foreach (var right in measurements.Skip(i + 1))
        {
            var left = measurements[i];
            if (left.Row.source == right.Row.source || !SameSubject(left.Row, right.Row)) continue;
            foreach (var (metric, value) in left.Values)
            {
                if (!right.Values.TryGetValue(metric, out var other) || value == other) continue;
                var note = $"Possible conflict: {left.Row.source} and {right.Row.source} give different values for {metric}.";
                conflicts.TryAdd(left.Row, note);
                conflicts.TryAdd(right.Row, note);
            }
        }
        // Surface competing evidence together, then one result from each source before second choices.
        var mixed = rows.GroupBy(r => r.source).SelectMany(g => g.Select((r, index) => (Row: r, Index: index)))
            .OrderBy(r => r.Index).Select(r => r.Row);
        return conflicts.Keys.OrderByDescending(r => r.date, StringComparer.Ordinal)
            .Select(r => r with { conflict = conflicts[r] }).Concat(mixed.Where(r => !conflicts.ContainsKey(r))).ToArray();
    }

    private static bool SameSubject(LookupExcerpt a, LookupExcerpt b)
    {
        static bool Names(LookupExcerpt row, string name) => name.Length >= 3 &&
            (row.title.Equals(name, StringComparison.OrdinalIgnoreCase) ||
             row.excerpt.Contains(name, StringComparison.OrdinalIgnoreCase));
        return Names(a, b.title) || Names(b, a.title);
    }

    private static Dictionary<string, decimal> Measurements(string text)
    {
        var values = new Dictionary<string, decimal>();
        var ambiguous = new HashSet<string>();
        foreach (Match m in Measurement().Matches(text.ToLowerInvariant()))
        {
            var key = m.Groups[1].Value + " (" + m.Groups[3].Value + ")";
            if (!decimal.TryParse(m.Groups[2].Value.Replace(',', '.'), CultureInfo.InvariantCulture, out var value)) continue;
            if (values.TryGetValue(key, out var previous) && previous != value) ambiguous.Add(key);
            values[key] = value;
        }
        foreach (var key in ambiguous) values.Remove(key);
        return values;
    }

    [GeneratedRegex(@"\b(optimal range|activation range|range|capacity|volume|mass|duration|lifetime|cycle time|recharge time|sales tax)\s*(?:(?:is|of|now|to|increased|reduced|decreased)\s+|[:=]\s*)*(\d+(?:[.,]\d+)?)\s*(%|km|m³|kg|au|seconds?|minutes?|hours?)")]
    private static partial Regex Measurement();

    private static bool RelatedChange(LookupExcerpt patch, LookupExcerpt other)
    {
        var text = other.title + " " + other.excerpt;
        var words = LookupQuery.Tokens(text);
        // Compare a change's subject and previous value. Two unrelated fitting stats on
        // the same hull can easily share a number, as can coincidentally similar dates.
        var change = OldValue().Match(patch.excerpt);
        if (change.Success)
        {
            var subject = LookupQuery.Tokens(patch.excerpt[..change.Index]);
            var prior = change.Groups[1].Value;
            var current = change.Groups[2].Value;
            if (subject.Intersect(words).Count() >= 2 && HasValue(other.excerpt, prior) && !HasValue(other.excerpt, current))
                return true;
        }
        // A named replacement has a comparable old predicate even without a number.
        var permission = PermissionChange().Match(patch.excerpt);
        if (!permission.Success) return false;
        var action = permission.Groups[2].Value.Trim().TrimEnd('.');
        var actor = LookupQuery.Tokens(patch.excerpt[..permission.Index]);
        return actor.Overlaps(words) && text.Contains(action, StringComparison.OrdinalIgnoreCase)
            && (permission.Groups[1].Success != Negative().IsMatch(other.excerpt));
    }

    private static bool HasValue(string text, string value) => Regex.IsMatch(text,
        @"(?<![\d.])" + Regex.Escape(value) + @"(?!\d|\.\d)");

    [GeneratedRegex(@"\bfrom\s+(\d+(?:\.\d+)?%?)\s+to\s+(\d+(?:\.\d+)?%?)", RegexOptions.IgnoreCase)]
    private static partial Regex OldValue();
    [GeneratedRegex(@"\b(?:can (no longer)|can now)\s+([\w -]{4,80})", RegexOptions.IgnoreCase)]
    private static partial Regex PermissionChange();
    [GeneratedRegex(@"\b(?:cannot|can't|can not|no longer)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Negative();
}
