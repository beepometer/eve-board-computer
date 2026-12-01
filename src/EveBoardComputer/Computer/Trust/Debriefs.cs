namespace EveBoardComputer.Computer;

/// <summary>The fight at one moment, kept for the debrief and the loss autopsy.</summary>
/// <param name="TankPct">Shield + armor + hull left (middle estimate) as a share of the ship's total; null without a ship profile.</param>
/// <param name="Tank">"armor about 22% (band 12–35%)".</param>
/// <param name="Exit">Seconds getting out takes (align + reaction + margin).</param>
public sealed record FightSample(DateTime At, double? TankPct, string? Tank, double IncomingDps, double? TimeToHull, double Exit,
    FightState.Verdict Verdict, bool Tackled, string? Tackler, string? Target)
{
    public double? OutgoingDps { get; init; }
    public string? Player { get; init; }
    internal RangeInverter.RangeEstimate? Range { get; init; }
    internal FightState.HitMix? Shots { get; init; }
    internal IReadOnlyList<EnemyCounter.EnemyCount>? EnemyCounts { get; init; }
    internal FightState.CapEstimate? Capacitor { get; init; }
    internal double NeutralizedGj { get; init; }
    internal string? NpcDamage { get; init; }

    public static FightSample From(DateTime at, FightState.View v)
    {
        var (pct, tank) = TankOf(v);
        var tackle = v.Tackles.FirstOrDefault(t => t.Kind is "scram" or "point");
        return new FightSample(at, pct, tank, Math.Round(v.IncomingDps, 1), v.TimeToHull is { } t ? Math.Round(t, 1) : null, Math.Round(v.ExitSeconds, 1),
            v.Verdict, tackle is not null, tackle?.Source, v.Target)
        {
            OutgoingDps = v.OutgoingDps,
            Player = v.Attackers.FirstOrDefault(a => a.Player)?.Name,
            Range = v.Range,
            Shots = v.Shots,
            EnemyCounts = v.EnemyCounts,
            Capacitor = v.Capacitor,
            NeutralizedGj = v.NeutralizedGj,
            NpcDamage = v.NpcDamage
        };
    }

    /// <summary>The tank left, and the layer it is in, from the HP band.</summary>
    internal static (double? Pct, string? Label) TankOf(FightState.View v)
    {
        if (v.Ship is not { } s || s.Shield + s.Armor + s.Hull <= 0) return (null, null);
        var e = v.Hp;
        var pct = Math.Clamp((e.ShieldMid + e.ArmorMid + e.HullMid) / (s.Shield + s.Armor + s.Hull), 0, 1);
        static string Layer(string name, double low, double mid, double high, double max)
        {
            var m = Math.Round(Math.Clamp(mid / max, 0, 1) * 100);
            return high - low >= 0.1 * max
                ? $"{name} about {m:0}% (band {Math.Clamp(low / max, 0, 1) * 100:0}–{Math.Clamp(high / max, 0, 1) * 100:0}%)"
                : $"{name} about {m:0}%";
        }
        var label = s.Shield > 0 && e.ShieldMid >= 0.01 * s.Shield ? Layer("shield", e.ShieldLow, e.ShieldMid, e.ShieldHigh, s.Shield)
            : s.Armor > 0 && e.ArmorMid >= 0.01 * s.Armor ? Layer("armor", e.ArmorLow, e.ArmorMid, e.ArmorHigh, s.Armor)
            : s.Hull > 0 ? Layer("hull", e.HullLow, e.HullMid, e.HullHigh, s.Hull) : null;
        return (Math.Round(pct, 3), label);
    }
}

/// <summary>One call made during the fight, and how it turned out.</summary>
/// <param name="Outcome">right, wrong, untested, unresolved, pending (a loss is still being checked for), fact, estimate.</param>
public sealed record DebriefCall(DateTime At, string Rule, string Said, string Outcome, string? Why, string? PredictionId = null);

/// <summary>After each fight: how long, damage both ways, the closest call, the calls and whether they were right, findings.</summary>
public sealed record Debrief(string Id, DateTime Start, DateTime End, string? Ship, string? System, long? DamageIn, long? DamageOut,
    double? LowestPct, string? ClosestCall, DateTime? ClosestAt, string Ending, bool Left, DateTime? LeftAt, List<DebriefCall> Calls, List<string> Change)
{
    /// <summary>The ship was lost in this fight (set by the loss autopsy).</summary>
    public bool Lost { get; init; }

    public DateTime? AbyssEntry { get; init; }
    public string? AutopsyId { get; init; }
    public FightEncounter? Encounter { get; init; }
    public string? Pilot { get; init; }
    public FightEvidence? Evidence { get; init; }
    public List<AutopsyEvent> Timeline { get; init; } = [];
    public FightEstimate? Estimate { get; init; }

    public TimeSpan Duration => End - Start;

    internal bool MatchesLoss(long? pilot, long system, DateTime at, DateTime now)
        => Encounter is { } encounter && (AbyssEntry is null || LeftAt is not { } exit || now <= exit + AbyssExit.LossWindow)
            && encounter.Contains(pilot, system, at, End, LeftAt);

    internal Debrief ConfirmLoss(string id, DateTime at)
        => AbyssEntry is null ? this with { Lost = true, AutopsyId = id }
            : this with { Lost = true, AutopsyId = id, Left = false, Ending = "ship lost", Evidence = Evidence?.Through(at, FightMarker.Loss) };
}

/// <summary>Builds the debrief from what the trust feature recorded during the fight. Pure.</summary>
public static class DebriefBuilder
{
    /// <summary>Calls that state what the log shows.</summary>
    private static readonly HashSet<string> Facts = ["fight.tackle", "fight.under_fire", "fight.player", "fight.neut", "fight.wave", "fight.trigger", "fight.duel"];

    /// <param name="calls">The fight's alerts (rule IDs starting with "fight."), oldest first.</param>
    /// <param name="leftAt">When a jump or dock was observed, if any.</param>
    public static Debrief Build(string id, DateTime start, DateTime end, string? ship, string? system, long? damageIn, long? damageOut,
        IReadOnlyList<FightSample> samples, IReadOnlyList<Alert> calls, bool left, string how, DateTime? leftAt)
    {
        var closest = samples.Where(s => s.TankPct is not null).MinBy(s => s.TankPct);
        var list = calls.Where(a => !FightCallText.Retired(a.RuleId)).Select(a => Call(a, left, how, leftAt)).ToList();
        var findings = Findings(samples, calls, closest, left, how, leftAt);
        return new Debrief(id, start, end, ship, system, damageIn, damageOut, closest?.TankPct, closest?.Tank, closest?.At, how, left, leftAt, list, findings)
        {
            Timeline = FightReview.TurningPoints(samples, list),
            Estimate = FightEstimate.From(samples)
        };
    }

    private static DebriefCall Call(Alert a, bool left, string how, DateTime? leftAt)
    {
        var rule = a.RuleId ?? a.Kind;
        var said = FightCallText.ReviewText(a);
        if (PredictionRules.ImpliedConfidence.ContainsKey(rule))
        {
            var why = left && leftAt is { } at && at > a.Time
                ? $"you {how} {(at - a.Time).TotalSeconds:0} s after it" : "Checking loss evidence";
            return new DebriefCall(a.Time, rule, said, "pending", why, PredictionRules.Open(a)?.Id);
        }
        return new DebriefCall(a.Time, rule, said, Facts.Contains(rule) ? "fact" : "estimate", null);
    }

    private static List<string> Findings(IReadOnlyList<FightSample> samples, IReadOnlyList<Alert> calls, FightSample? closest,
        bool left, string how, DateTime? leftAt)
    {
        var findings = new List<string>();
        var pressure = calls.FirstOrDefault(c => FightCallText.IsTankWarning(c.RuleId));
        var fading = calls.FirstOrDefault(c => c.RuleId is "fight.tank_fading_tackled" or "fight.tackled_fading");
        if (fading is not null)
        {
            var tackler = samples.LastOrDefault(s => s.At <= fading.Time && s.Tackler is not null)?.Tackler;
            findings.Add(tackler is null ? "Tank fading after a tackle attempt." : $"Tank fading after a tackle attempt from {tackler}.");
        }
        if (pressure is not null && left && leftAt is { } at)
        {
            var waited = (at - pressure.Time).TotalSeconds;
            if (waited > 0)
                findings.Add($"You {how} {waited:0} s after the first tank warning.");
        }
        if (closest is { TankPct: < 0.25, Tank: { } tank } && pressure is null && fading is null)
            findings.Add($"Lowest tank estimate: {tank}.");
        foreach (var call in calls.Where(c => c.RuleId is "fight.range" or "fight.tracking"))
            findings.Add(FightCallText.ForDisplay(call.RuleId, call.Text));
        return findings.Take(3).ToList();
    }

    /// <summary>"2 min 12 s", "45 s".</summary>
    public static string Duration(TimeSpan t)
    {
        var s = (int)Math.Round(t.TotalSeconds);
        return s < 90 ? $"{s} s" : s < 3600 ? $"{s / 60} min {s % 60} s" : $"{s / 3600} h {s % 3600 / 60} min";
    }

    /// <summary>The journal line.</summary>
    public static string Text(Debrief d)
    {
        var pending = d.Calls.Count(c => c.Outcome == "pending");
        var damage = d.DamageIn is { } incoming && d.DamageOut is { } outgoing ? $", logged {incoming:N0} in, {outgoing:N0} out" : "";
        return $"Debrief: {Duration(d.Duration)}{(d.Ship is null ? "" : $" in the {d.Ship}")}{(d.System is null ? "" : $" in {d.System}")}{damage}; {d.Ending}."
               + (pending > 0 ? $" {pending} call{(pending == 1 ? "" : "s")} to score." : "");
    }
}
