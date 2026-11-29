using System.Text.RegularExpressions;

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

    public static FightSample From(DateTime at, FightState.View v)
    {
        var (pct, tank) = TankOf(v);
        var tackle = v.Tackles.FirstOrDefault(t => t.Kind is "scram" or "point");
        return new FightSample(at, pct, tank, Math.Round(v.IncomingDps, 1), v.TimeToHull is { } t ? Math.Round(t, 1) : null, Math.Round(v.ExitSeconds, 1),
            v.Verdict, tackle is not null, tackle?.Source, v.Target)
        {
            OutgoingDps = v.OutgoingDps,
            Player = v.Attackers.FirstOrDefault(a => a.Player)?.Name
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
/// <param name="Outcome">right, wrong, untested, unresolved, pending (a loss is still being checked for), fact, followed, not followed, advice.</param>
public sealed record DebriefCall(DateTime At, string Rule, string Said, string Outcome, string? Why, string? PredictionId = null);

/// <summary>After each fight: how long, damage both ways, the closest call, the calls and whether they were right, what to change.</summary>
public sealed record Debrief(string Id, DateTime Start, DateTime End, string? Ship, string? System, long DamageIn, long DamageOut,
    double? LowestPct, string? ClosestCall, DateTime? ClosestAt, string Ending, bool Left, DateTime? LeftAt, List<DebriefCall> Calls, List<string> Change)
{
    /// <summary>The ship was lost in this fight (set by the loss autopsy).</summary>
    public bool Lost { get; init; }

    public string? AutopsyId { get; init; }
    public FightEncounter? Encounter { get; init; }
    public string? Pilot { get; init; }
    public bool DamageObserved { get; init; }
    public List<AutopsyEvent> Timeline { get; init; } = [];
    public FightEstimate? Estimate { get; init; }

    public TimeSpan Duration => End - Start;
}

/// <summary>Builds the debrief from what the trust feature recorded during the fight. Pure.</summary>
public static partial class DebriefBuilder
{
    /// <summary>Calls whose claim the ledger scores (their outcome follows later).</summary>
    public static readonly HashSet<string> Scored = ["fight.leave", "fight.losing", "fight.tackled_fading", "fight.duel"];

    /// <summary>Calls that state what the log shows.</summary>
    private static readonly HashSet<string> Facts = ["fight.tackle", "fight.player", "fight.neut", "fight.wave", "fight.trigger", "fight.shield_gone"];

    /// <param name="calls">The fight's alerts (rule IDs starting with "fight."), oldest first.</param>
    /// <param name="leftAt">When a jump or dock was observed, if any.</param>
    public static Debrief Build(string id, DateTime start, DateTime end, string? ship, string? system, long damageIn, long damageOut,
        IReadOnlyList<FightSample> samples, IReadOnlyList<Alert> calls, bool left, string how, DateTime? leftAt)
    {
        var closest = samples.Where(s => s.TankPct is not null).MinBy(s => s.TankPct);
        var list = calls.Select(a => Call(a, samples, left, how, leftAt)).ToList();
        var change = Changes(samples, calls, closest, left, how, leftAt);
        return new Debrief(id, start, end, ship, system, damageIn, damageOut, closest?.TankPct, closest?.Tank, closest?.At, how, left, leftAt, list, change)
        {
            Timeline = FightReview.TurningPoints(samples, list),
            Estimate = FightEstimate.From(samples)
        };
    }

    private static DebriefCall Call(Alert a, IReadOnlyList<FightSample> samples, bool left, string how, DateTime? leftAt)
    {
        var rule = a.RuleId ?? a.Kind;
        var said = a.Speech ?? a.Text;
        if (Scored.Contains(rule))
        {
            var why = rule != "fight.duel" && left && leftAt is { } at && at > a.Time
                ? $"you {how} {(at - a.Time).TotalSeconds:0} s after it" : "Checking loss evidence";
            return new DebriefCall(a.Time, rule, said, "pending", why, PredictionRules.Open(a)?.Id);
        }
        if (Facts.Contains(rule)) return new DebriefCall(a.Time, rule, said, "fact", null);
        if (rule == "fight.kill_order" && Primary().Match(a.Text) is { Success: true } m)
        {
            var target = m.Groups[1].Value.Trim();
            var followed = samples.FirstOrDefault(s => s.At > a.Time && s.At - a.Time <= TimeSpan.FromSeconds(20) && s.Target == target);
            return followed is not null
                ? new DebriefCall(a.Time, rule, said, "followed", $"you switched in {(followed.At - a.Time).TotalSeconds:0} s")
                : new DebriefCall(a.Time, rule, said, "not followed", null);
        }
        return new DebriefCall(a.Time, rule, said, "advice", null);
    }

    /// <summary>What to change, most important first (at most three).</summary>
    private static List<string> Changes(IReadOnlyList<FightSample> samples, IReadOnlyList<Alert> calls, FightSample? closest, bool left, string how, DateTime? leftAt)
    {
        var change = new List<string>();
        var exitCall = calls.FirstOrDefault(c => c.RuleId is "fight.losing" or "fight.leave");
        var fading = calls.FirstOrDefault(c => c.RuleId == "fight.tackled_fading");
        if (fading is not null)
        {
            var tackler = samples.LastOrDefault(s => s.At <= fading.Time && s.Tackler is not null)?.Tackler;
            change.Add($"Tackled with the tank fading: next time kill the tackler{(tackler is null ? "" : $" ({tackler})")} first, or keep range so it cannot hold you.");
        }
        if (exitCall is not null && left && leftAt is { } at)
        {
            var exit = samples.LastOrDefault(s => s.At <= exitCall.Time)?.Exit ?? samples.LastOrDefault()?.Exit;
            var waited = (at - exitCall.Time).TotalSeconds;
            if (exit is { } e && waited > e)
                change.Add($"You left {waited:0} s after “{exitCall.Speech ?? exitCall.Text}”; getting out takes about {e:0} s. Start aligning at the first call.");
        }
        if (closest is { TankPct: < 0.25 } low && exitCall is null && fading is null)
            change.Add($"The tank went down to {low.Tank} with no leave call: pin your HP (“armor sixty”) so the estimate stays honest.");
        foreach (var c in calls.Where(c => c.RuleId == "fight.kill_order"))
            if (Primary().Match(c.Text) is { Success: true } m && !samples.Any(s => s.At > c.Time && s.At - c.Time <= TimeSpan.FromSeconds(20) && s.Target == m.Groups[1].Value.Trim()))
            {
                change.Add($"Kill order: you kept shooting after “{c.Speech ?? c.Text}”.");
                break;
            }
        if (calls.Any(c => c.RuleId == "fight.range")) change.Add("Your hits were grazing: load a longer-range crystal before the next pocket.");
        if (calls.Any(c => c.RuleId == "fight.tracking")) change.Add("Many misses: tracking. Slow your orbit or let them come in.");
        if (calls.Any(c => c.RuleId == "fight.capacitor")) change.Add("Capacitor ran low: pulse the repairer, or fit for longer cap.");
        return change.Take(3).ToList();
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
        var scored = d.Calls.Where(c => Scored.Contains(c.Rule)).ToList();
        return $"Debrief: {Duration(d.Duration)}{(d.Ship is null ? "" : $" in the {d.Ship}")}{(d.System is null ? "" : $" in {d.System}")}, took {d.DamageIn:N0}, dealt {d.DamageOut:N0}"
               + (d.ClosestCall is null ? "" : $", closest call {d.ClosestCall}") + $"; {d.Ending}."
               + (scored.Count > 0 ? $" {scored.Count} call{(scored.Count == 1 ? "" : "s")} to score." : "")
               + (d.Change.Count > 0 ? " " + d.Change[0] : "");
    }

    /// <summary>Short, for the voice: duration, damage, closest call, the first thing to change.</summary>
    public static string Spoken(Debrief d)
    {
        var secs = (int)Math.Round(d.Duration.TotalSeconds);
        var parts = new List<string>
        {
            $"Debrief. {(secs < 90 ? $"{secs} seconds" : $"{secs / 60} minutes")}",
            $"Took {Round(d.DamageIn)}, dealt {Round(d.DamageOut)}"
        };
        if (d.ClosestCall is { } c) parts.Add("Closest call: " + Regex.Replace(c, @"\s*\(band[^)]*\)", "").Replace("%", " percent"));
        if (d.Change.Count > 0) parts.Add("Details on the phone");
        return string.Join(". ", parts) + ".";
    }

    /// <summary>Numbers rounded to tens for speech.</summary>
    private static string Round(long n) => n >= 1000 ? $"{Math.Round(n / 100.0) * 100:N0}" : $"{Math.Round(n / 10.0) * 10:0}";

    [GeneratedRegex(@"^Primary: (.+?) \(")]
    private static partial Regex Primary();
}
