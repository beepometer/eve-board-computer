using System.Text.RegularExpressions;

namespace EveBoardComputer.Computer;

/// <summary>How one rule's claims have fared.</summary>
/// <param name="StatedBand">The hedge word its confidence stands for (the most common band among its claims).</param>
/// <param name="Demotion">Steps its spoken wording is softened (0 none, at most 2), because its hit rate is well under what it says.</param>
/// <param name="Applied">The demotion is applied to speech (false: a safety call, shown but never softened).</param>
/// <param name="Brier">Mean squared error of the stated probability against what happened (0 perfect, 0.25 a coin), when it states one.</param>
public sealed record RuleStats(string RuleId, string? Claim, int Said, int Scored, int Right, int Wrong, int Untested, int Unresolved,
    double? HitRate, double? Low, double? High, double? StatedConfidence, string StatedBand, bool Implied, double? Brier,
    int Demotion, bool Applied, string? SpokenAs, string? Note);

/// <summary>One hedge word across every rule: "When I said 'likely', I was right 84% of the time (61 calls)."</summary>
public sealed record BandStats(string Band, int Scored, int Right, double? HitRate, string Line);

/// <summary>An intel reporter's record (their "hostiles" and "clear" reports).</summary>
public sealed record SourceStats(string Source, int Scored, int Right, double? HitRate);

/// <summary>The calibration on the Trust page: per hedge word, per rule, per intel reporter.</summary>
public sealed record TrustReport(DateTime At, int Settled, int Scored, List<BandStats> Bands, List<RuleStats> Rules, List<SourceStats> Reporters,
    IReadOnlyDictionary<(string Rule, string Band), int> WordingSteps);

/// <summary>
/// Scores the ledger: hit rates with an interval per rule and per hedge word, and self-demotion: a
/// rule that says "likely" but is right far less often gets its spoken hedge stepped down
/// (likely → probably → maybe), and steps back up as its record recovers. Safety calls (leave,
/// tank fading while tackled) are shown with their record but never softened. Pure.
/// </summary>
public static partial class Calibration
{
    /// <summary>Scored claims a rule needs before its wording can change.</summary>
    public const int MinScored = 10;

    /// <summary>Calls never softened, whatever their record: being told to leave late costs a ship.</summary>
    public static readonly HashSet<string> NeverSoften = ["fight.leave", "fight.tackled_fading", "fight.tackle"];

    private static readonly string[] Ladder = ["fact", "likely", "probably", "maybe", "unlikely"];

    /// <summary>Where each hedge word starts (see <see cref="PredictionRules.BandOf"/>).</summary>
    public static double? Floor(string band) => band switch { "fact" => 0.999, "likely" => 0.8, "probably" => 0.6, "maybe" => 0.3, _ => null };

    /// <summary>The Wilson score interval for right out of n (z = 1: about 68%).</summary>
    public static (double Low, double High) Wilson(int right, int n, double z = 1.0)
    {
        if (n == 0) return (0, 1);
        var p = (double)right / n;
        var denom = 1 + z * z / n;
        var centre = (p + z * z / (2 * n)) / denom;
        var half = z * Math.Sqrt(p * (1 - p) / n + z * z / (4.0 * n * n)) / denom;
        return (Math.Max(0, centre - half), Math.Min(1, centre + half));
    }

    /// <summary>
    /// Steps to soften a rule's wording: none until <see cref="MinScored"/> claims are scored; then one
    /// step per hedge band its hit rate sits below what it says, when the rate is more than 5 points
    /// under the band and even the optimistic edge of its interval is under it. At most two.
    /// </summary>
    public static int Demotion(string band, int scored, int right)
    {
        if (scored < MinScored || Floor(band) is not { } floor) return 0;
        var rate = (double)right / scored;
        if (rate >= floor - 0.05 || Wilson(right, scored).High >= floor) return 0;
        var target = Array.IndexOf(Ladder, PredictionRules.BandOf(rate + 0.05));
        return Math.Clamp(target - Array.IndexOf(Ladder, band), 0, 2);
    }

    public static TrustReport Build(IEnumerable<PredictionOutcome> outcomes, DateTime now)
    {
        var all = outcomes.ToList();
        var rules = all.GroupBy(o => o.Prediction.RuleId).Select(g =>
        {
            var list = g.ToList();
            var scored = list.Where(o => o.Scored).ToList();
            var right = scored.Count(o => o.Outcome == PredictionOutcome.Right);
            var band = list.GroupBy(o => o.Prediction.Band).OrderByDescending(b => b.Count()).First().Key;
            var (low, high) = Wilson(right, scored.Count);
            var stated = list.Where(o => o.Prediction.Confidence is not null).Select(o => o.Prediction.Confidence!.Value).DefaultIfEmpty(double.NaN).Average();
            // Camp, gang and reporter confidence estimate presence, activity or reliability.
            // The ledger verifies observable signs of those claims rather than measuring those probabilities.
            var withP = scored.Where(o => o.Prediction.Claim is "duel_win" or "lose_if_stay"
                && o.Prediction.Confidence is not null && o.Happened is not null).ToList();
            double? brier = withP.Count == 0 ? null : withP.Average(o => Math.Pow(o.Prediction.Confidence!.Value - (o.Happened == true ? 1 : 0), 2));
            var sameBand = scored.Where(o => o.Prediction.Band == band).ToList();
            var bandRight = sameBand.Count(o => o.Outcome == PredictionOutcome.Right);
            var demotion = Demotion(band, sameBand.Count, bandRight);
            var applied = demotion > 0 && !NeverSoften.Contains(g.Key);
            var note = sameBand.Count < MinScored ? $"{MinScored - sameBand.Count} more scored '{band}' calls"
                : demotion > 0 && !applied ? "a safety call: shown, never softened"
                : demotion > 0 ? $"'{band}' was right {(double)bandRight / sameBand.Count:P0}; spoken as '{Softened(band, demotion)}'"
                : null;
            return new RuleStats(g.Key, PredictionRules.Claims.GetValueOrDefault(g.Key), list.Count, scored.Count, right, scored.Count - right,
                list.Count(o => o.Outcome == PredictionOutcome.Untested), list.Count(o => o.Outcome == PredictionOutcome.Unresolved),
                scored.Count == 0 ? null : Math.Round((double)right / scored.Count, 3), scored.Count == 0 ? null : Math.Round(low, 3), scored.Count == 0 ? null : Math.Round(high, 3),
                double.IsNaN(stated) ? null : Math.Round(stated, 3), band, list.Any(o => o.Prediction.Implied), brier is { } b ? Math.Round(b, 3) : null,
                demotion, applied, applied ? Softened(band, demotion) : null, note);
        }).OrderByDescending(r => r.Said).ToList();

        var bands = all.Where(o => o.Scored && o.Prediction.Band is not "unrated").GroupBy(o => o.Prediction.Band)
            .OrderBy(g => Array.IndexOf(Ladder, g.Key)).Select(g =>
            {
                var n = g.Count();
                var right = g.Count(o => o.Outcome == PredictionOutcome.Right);
                return new BandStats(g.Key, n, right, Math.Round((double)right / n, 3),
                    $"When I said '{g.Key}', I was right {(double)right / n:P0} of the time ({n} {(n == 1 ? "call" : "calls")}).");
            }).ToList();

        var reporters = all.Where(o => o.Scored && o.Prediction.Source is not null && o.Prediction.RuleId.StartsWith("intel.", StringComparison.Ordinal))
            .GroupBy(o => o.Prediction.Source!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SourceStats(g.Key, g.Count(), g.Count(o => o.Outcome == PredictionOutcome.Right),
                Math.Round((double)g.Count(o => o.Outcome == PredictionOutcome.Right) / g.Count(), 3)))
            .OrderByDescending(s => s.Scored).Take(20).ToList();

        var wording = all.Where(o => o.Scored && !NeverSoften.Contains(o.Prediction.RuleId))
            .GroupBy(o => (o.Prediction.RuleId, o.Prediction.Band))
            .Select(g => (Key: g.Key, Steps: Demotion(g.Key.Band, g.Count(), g.Count(o => o.Outcome == PredictionOutcome.Right))))
            .Where(x => x.Steps > 0).ToDictionary(x => x.Key, x => x.Steps);
        return new TrustReport(now, all.Count, all.Count(o => o.Scored), bands, rules, reporters, wording);
    }

    /// <summary>The hedge word a band becomes after <paramref name="steps"/> demotions.</summary>
    public static string Softened(string band, int steps)
    {
        var i = Array.IndexOf(Ladder, band);
        return i < 0 ? band : Ladder[Math.Min(Ladder.Length - 2, i + steps)]; // never past "maybe"
    }

    /// <summary>
    /// The spoken line with its hedge stepped down: "likely" → "probably" → "maybe", "Probable" →
    /// "Possible"; a line without a hedge word gets "Rough guess." in front.
    /// </summary>
    public static string Soften(string speech, int steps)
    {
        if (steps <= 0 || string.IsNullOrWhiteSpace(speech)) return speech;
        var changed = false;
        var result = Hedge().Replace(speech, m =>
        {
            if (changed) return m.Value;
            changed = true;
            var word = m.Value.ToLowerInvariant();
            var next = word switch
            {
                "probable" => "possible",
                "likely" => steps >= 2 ? "maybe" : "probably",
                "probably" => "maybe",
                _ => word
            };
            return char.IsUpper(m.Value[0]) ? char.ToUpperInvariant(next[0]) + next[1..] : next;
        }, 1);
        return changed ? result : "Rough guess. " + speech;
    }

    [GeneratedRegex(@"\b(?:likely|probably|probable)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Hedge();
}
