using System.Text.RegularExpressions;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;

namespace EveBoardComputer.Tools;

internal sealed partial class LookupQuery
{
    private static readonly HashSet<string> Stop = new(("a an the and or if is are was were be been being in as at by for from " +
        "with to my of on do does did me i you your we it its this that these those how what which where when whom who why " +
        "can could should would will have has had get got use using one some any about there still than then much many " +
        "make take need like want know better worth cheap tell put just really after before between eve online please explain work works happens would should actually again tonight right now").Split(' '));

    internal LookupQuery(string question)
    {
        Words = Word().Matches(question.ToLowerInvariant()).Select(m => m.Value).ToArray();
        Phrase = " " + string.Join(' ', Words) + " ";
        Terms = Tokens(question);
        var meaningful = Terms.Except(Conversational).ToHashSet();
        if (meaningful.Count > 0) Terms = meaningful;
        Codes = Words.Where(w => ReferenceCode().IsMatch(w)).ToArray();
        if (Has("hole", "holes", "j space")) Terms.Add("wormhole");
        if (Has("grid")) Terms.Add("powergrid");
        Abyss = Has("abyss", "abyssal", "filament", "filaments") || AbyssData.Tiers.Any(t => Has(t))
            || AbyssWeather.Names.Any(w => w != "dark" && Has(w, w + "s")) || Words.Any(w => Regex.IsMatch(w, "^t[0-6]$"));
        Mission = Has("agent", "agents", "mission", "missions", "standings", "rats") || Words.Any(w => Regex.IsMatch(w, "^l[1-5]s?$"));
        Exploration = Has("hole", "holes", "wormhole", "wormholes", "signature", "signatures", "site", "sites", "scanning", "static", "relic", "exploration")
            || Words.Any(w => Regex.IsMatch(w, @"^(?:c[1-6]|j\d{6}|[a-z]\d{3})$"));
    }

    // Retain these words for a question consisting only of one of them, but don't
    // retrieve unrelated patch paragraphs solely because they say "changed" or "lead".
    private static readonly string[] Conversational =
        ["lead", "mean", "change", "changed", "patch", "work", "ship", "fit", "fits", "ii"];
    internal string[] Codes { get; }
    internal string[] Words { get; }
    internal string Phrase { get; }
    internal HashSet<string> Terms { get; }
    internal bool Abyss { get; }
    internal bool Mission { get; }
    internal bool Exploration { get; }
    internal bool Has(params string[] names) => names.Any(n => Phrase.Contains(" " + n.ToLowerInvariant() + " ", StringComparison.Ordinal));
    internal bool Mentions(string name) => Has(string.Join(' ', Word().Matches(name).Select(m => m.Value)));

    internal static IEnumerable<string> Lexemes(string text) => Word().Matches(text.ToLowerInvariant()).Select(m => m.Value)
        .Where(w => w.Length > 1 && !Stop.Contains(w)).Select(w => w switch
        {
            _ when w.Length > 5 && w.EndsWith("ies") => w[..^3] + "y",
            _ when w.EndsWith("ches") || w.EndsWith("sses") => w[..^2],
            _ when w.Length > 4 && w.EndsWith('s') && !w.EndsWith("ss") => w[..^1],
            _ => w
        });

    internal static HashSet<string> Tokens(string text) => Lexemes(text).ToHashSet(StringComparer.Ordinal);

    internal IReadOnlyList<FitItemResolver.Match> Items(SdeLite sde)
    {
        var resolver = FitItemResolver.For(sde);
        var matches = new List<FitItemResolver.Match>();
        for (int i = 0; i < Words.Length && matches.Count < 12; i++)
        {
            for (int n = Math.Min(14, Words.Length - i); n > 0; n--)
            {
                var phrase = string.Join(' ', Words, i, n);
                if (n == 1 && (phrase.Length < 2 || Stop.Contains(phrase) || !phrase.Any(char.IsLetter))) continue;
                if (resolver.Lookup(phrase) is not { } hit || !sde.Types[hit.Id].Published) continue;
                if (matches.All(m => m.Id != hit.Id)) matches.Add(hit);
                i += n - 1;
                break;
            }
        }
        return matches;
    }

    internal string[] WikiQueries(IReadOnlyList<FitItemResolver.Match> items, string? mission)
    {
        List<string> queries = [];
        if (mission is not null) queries.Add(mission);
        if (Codes.Length > 0) queries.Add(Codes[0].ToUpperInvariant());
        if (Abyss) queries.Add("Abyssal Deadspace");
        if (Exploration)
            queries.Add(Has("relic", "data site", "hacking") ? "Relic and data sites"
                : Has("hole", "holes", "wormhole", "wormholes", "static") ? "Wormholes" : "Exploration");
        if (Mission && Has("standing", "standings")) queries.Add("NPC standings");
        if (items.Count > 0) queries.Add(items[0].Name);
        // Keep natural-language requests short enough for the wiki's AND search.
        var keywords = Words.Where(w => w.Length > 1 && !Stop.Contains(w)).Distinct().ToArray();
        if (keywords.Length > 0) queries.Add(string.Join(' ', keywords.Take(4)));
        if (queries.Count < 2 && keywords.Length > 1) queries.Add(string.Join(' ', keywords.Take(2)));
        return queries.Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
    }

    [GeneratedRegex(@"^(?:j\d{6}|[a-z]\d{3})$")]
    private static partial Regex ReferenceCode();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}
