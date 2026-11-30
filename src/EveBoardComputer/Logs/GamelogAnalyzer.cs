using System.Globalization;
using System.Text.RegularExpressions;

namespace EveBoardComputer.Logs;

/// <summary>
/// Turns raw gamelog lines into session statistics: income (bounties),
/// combat (damage dealt/taken, hit quality, who), and mining yield.
/// Parsing is best-effort: lines it does not recognize are only counted.
/// </summary>
public static partial class GamelogAnalyzer
{
    public sealed record Summary(
        DateTime? From, DateTime? To, int Lines,
        Dictionary<string, int> Categories,
        double BountyIsk, int BountyEvents,
        CombatSide DamageDealt, CombatSide DamageTaken,
        Dictionary<string, long> MinedUnits,
        List<string> Warnings);

    public sealed record CombatSide(long Total, int Hits, int Misses, double AveragePerHit,
        Dictionary<string, long> ByCounterparty, Dictionary<string, int> HitQuality);

    public static Summary Analyze(IEnumerable<LogLine> lines)
    {
        var categories = new Dictionary<string, int>();
        double bounty = 0;
        int bountyEvents = 0, total = 0;
        DateTime? from = null, to = null;
        var dealt = new Tally();
        var taken = new Tally();
        var mined = new Dictionary<string, long>();
        var warnings = new List<string>();

        foreach (var line in lines)
        {
            total++;
            if (from is null || line.Time < from.Value) from = line.Time;
            if (to is null || line.Time > to.Value) to = line.Time;
            var cat = line.Category ?? "other";
            categories[cat] = categories.GetValueOrDefault(cat) + 1;

            switch (cat)
            {
                case "bounty":
                    if (TryParseIsk(line.Text, out var isk))
                    {
                        bounty += isk;
                        bountyEvents++;
                    }
                    break;

                case "combat":
                    if (TryReadHit(line.Text) is { } hit)
                        (hit.Incoming ? taken : dealt).Hit(hit.Actor, hit.Amount, hit.Quality);
                    else if (line.Text.Contains("misses you", StringComparison.OrdinalIgnoreCase))
                        taken.Miss();
                    else if (line.Text.StartsWith("Your ", StringComparison.OrdinalIgnoreCase)
                             && line.Text.Contains("misses", StringComparison.OrdinalIgnoreCase))
                        dealt.Miss();
                    break;

                case "mining":
                    var m = Mined().Match(line.Text);
                    if (m.Success && long.TryParse(m.Groups[1].Value.Replace(",", "").Replace(".", "").Replace(" ", ""),
                            NumberStyles.Integer, CultureInfo.InvariantCulture, out var units))
                    {
                        var ore = m.Groups[2].Value.Trim();
                        mined[ore] = mined.GetValueOrDefault(ore) + units;
                    }
                    break;

                case "warning" or "notify" when line.Text.Length < 300:
                    if (warnings.Count < 10 && !warnings.Contains(line.Text))
                        warnings.Add(line.Text);
                    break;
            }
        }

        return new Summary(from, to, total, categories, Math.Round(bounty, 2), bountyEvents,
            dealt.ToSide(), taken.ToSide(), mined, warnings);
    }

    /// <summary>Parse "12,345.67 ISK" (also tolerates space or dot thousands separators).</summary>
    internal static bool TryParseIsk(string text, out double isk)
    {
        isk = 0;
        var m = Isk().Match(text);
        if (!m.Success)
            return false;
        var digits = m.Groups[1].Value.Replace(" ", "").Replace(" ", "");
        // If both separators occur, the last one is the decimal separator
        var lastComma = digits.LastIndexOf(',');
        var lastDot = digits.LastIndexOf('.');
        if (lastComma >= 0 && lastDot >= 0)
            digits = lastDot > lastComma ? digits.Replace(",", "") : digits.Replace(".", "").Replace(',', '.');
        else if (lastComma >= 0)
            digits = digits.Length - lastComma == 3 ? digits.Replace(',', '.') : digits.Replace(",", "");
        else if (lastDot >= 0 && digits.Length - lastDot == 4)
            digits = digits.Replace(".", ""); // "1.234" as thousands
        return double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out isk);
    }

    private static string LastSegment(string text)
    {
        var parts = text.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 ? parts[^1] : text.Trim();
    }

    private sealed class Tally
    {
        private long _total;
        private int _hits, _misses;
        private readonly Dictionary<string, long> _by = new();
        private readonly Dictionary<string, int> _quality = new();

        public void Hit(string who, long amount, string quality)
        {
            _total += amount;
            _hits++;
            _by[who] = _by.GetValueOrDefault(who) + amount;
            if (quality.Length > 0)
                _quality[quality] = _quality.GetValueOrDefault(quality) + 1;
        }

        public void Miss() => _misses++;

        public CombatSide ToSide() => new(_total, _hits, _misses,
            _hits == 0 ? 0 : Math.Round((double)_total / _hits, 1),
            _by.OrderByDescending(kv => kv.Value).Take(10).ToDictionary(kv => kv.Key, kv => kv.Value),
            _quality);
    }

    internal static (long Amount, bool Incoming, string Actor, string Quality)? TryReadHit(string text)
    {
        var hit = CombatHit().Match(text);
        return hit.Success && long.TryParse(hit.Groups[1].Value, CultureInfo.InvariantCulture, out var amount)
            ? (amount, hit.Groups[2].Value == "from", hit.Groups[3].Value.Trim(),
                hit.Groups[4].Success ? LastSegment(hit.Groups[4].Value) : "") : null;
    }

    // "52 to Guristas Despoiler - Light Missile - Hits" / "34 from Guristas Despoiler - Smashes"
    [GeneratedRegex(@"^(\d+)\s+(to|from)\s+(.+?)(?:\s+-\s+(.*))?$")]
    private static partial Regex CombatHit();

    [GeneratedRegex(@"([\d][\d,\.\s ]*)\s*ISK", RegexOptions.IgnoreCase)]
    private static partial Regex Isk();

    // "You mined 233 units of Veldspar" (newer clients: "... units of Veldspar II-Grade")
    [GeneratedRegex(@"mined\s+([\d,\.\s]+?)\s+units? of\s+(.+?)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex Mined();
}
