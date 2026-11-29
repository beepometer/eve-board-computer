namespace EveBoardComputer.Computer;

/// <summary>The Trust page: calibration per rule and hedge word, and the self-demotion of spoken wording.</summary>
public sealed partial class TrustFeature
{
    private volatile TrustReport? _report;
    private volatile Dictionary<string, int>? _demotions;

    /// <summary>The calibration now (rebuilt after each settled prediction).</summary>
    public TrustReport Report => _report ??= Calibration.Build(Ledger.Outcomes(), Now);

    private void OnSettled(PredictionOutcome o)
    {
        _report = null;
        _demotions = null;
        DebriefSettled(o);
    }

    partial void DebriefSettled(PredictionOutcome o);

    /// <summary>The alert bus's wording hook: a demoted rule's hedge word one or two steps softer.</summary>
    private string Wording(string rule, string speech)
    {
        var demotions = _demotions ??= Report.Demotions();
        return demotions.TryGetValue(rule, out var steps) ? Calibration.Soften(speech, steps) : speech;
    }

    /// <summary>One line for the tray: the busiest hedge word's record, and what waits for the pilot.</summary>
    public string SummaryLine()
    {
        var r = Report;
        var band = r.Bands.OrderByDescending(b => b.Scored).FirstOrDefault();
        var softened = r.Rules.Count(x => x is { Applied: true, Demotion: > 0 });
        var proposals = Proposals().Count;
        var parts = new List<string>
        {
            band is null ? $"Trust: nothing scored yet ({Ledger.Pending().Count} claims being checked)." : "Trust: " + band.Line
        };
        if (softened > 0) parts.Add($"{softened} rule{(softened == 1 ? "" : "s")} speaking more carefully.");
        if (proposals > 0) parts.Add($"{proposals} proposed change{(proposals == 1 ? "" : "s")} waiting (phone: Trust).");
        return string.Join(" ", parts);
    }

    /// <summary>For the phone, the tray and Claude: calibration, proposals, debriefs, autopsies (see <paramref name="part"/>).</summary>
    /// <param name="part">trust (calibration and proposals), debriefs, autopsies, or all.</param>
    public object Snapshot(string part = "all", int count = 10)
    {
        count = Math.Clamp(count, 1, 50);
        return part.Trim().ToLowerInvariant() switch
        {
            "trust" => TrustSnapshot(),
            "debrief" or "debriefs" => DebriefsSnapshot(count),
            "autopsy" or "autopsies" => AutopsiesSnapshot(count),
            "all" or "" => new { trust = TrustSnapshot(), debriefs = DebriefsSnapshot(count), autopsies = AutopsiesSnapshot(Math.Min(count, 3)) },
            _ => throw new ArgumentException("part must be trust, debriefs, autopsies or all.")
        };
    }

    private object TrustSnapshot()
    {
        var r = Report;
        return new
        {
            summary = r.Bands.Count == 0 ? new List<string> { "Nothing scored yet: claims are checked as evidence comes in (kills, your jumps, the fight's end)." } : r.Bands.Select(b => b.Line).ToList(),
            settled = r.Settled,
            scored = r.Scored,
            pending = Ledger.Pending().Count,
            losses_seen_from = LossSource,
            bands = r.Bands.Select(b => new { band = b.Band, scored = b.Scored, right = b.Right, hit_rate = b.HitRate }).ToList(),
            rules = r.Rules.Select(x => new
            {
                rule = x.RuleId, claim = x.Claim, said = x.Said, scored = x.Scored, right = x.Right, wrong = x.Wrong, untested = x.Untested, unresolved = x.Unresolved,
                hit_rate = x.HitRate, low = x.Low, high = x.High, stated = x.StatedConfidence, band = x.StatedBand, implied = x.Implied ? true : (bool?)null,
                brier = x.Brier, demoted = x.Applied ? x.Demotion : 0, spoken_as = x.SpokenAs, note = x.Note
            }).ToList(),
            reporters = r.Reporters.Select(s => new { source = s.Source, scored = s.Scored, right = s.Right, hit_rate = s.HitRate }).ToList(),
            not_scored = PredictionRules.NotScored.Select(kv => new { rule = kv.Key, why = kv.Value }).ToList(),
            recent = Ledger.Outcomes().TakeLast(15).Reverse().Select(o => new
            {
                at = o.Prediction.At, rule = o.Prediction.RuleId, band = o.Prediction.Band, said = o.Prediction.Text, outcome = o.Outcome, evidence = o.Evidence
            }).ToList(),
            reaction = ReactionSnapshot(),
            proposals = Proposals().Select(p => new { id = p.Id, title = p.Title, why = p.Why, setting = p.Setting, from = p.From, to = p.To }).ToList(),
            instructor = InstructorSnapshot()
        };
    }

    // Filled in by the debrief, autopsy and learning parts
    private partial object DebriefsSnapshot(int count);
    private partial object AutopsiesSnapshot(int count);
    private partial object? InstructorSnapshot();

    /// <summary>A settings change the trust feature proposes; applied only when the pilot accepts it.</summary>
    public sealed record Proposal(string Id, string Title, string Why, string Setting, object? From, object To);

    public partial List<Proposal> Proposals();
}
