using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>
/// One checkable claim the board computer made (flight assistant phase E): "probable camp on this
/// gate", "Tama has hostiles", "you lose this if you stay", "about 30 percent against that Sabre".
/// Opened from an alert in the event journal (<see cref="PredictionRules.Open"/>), scored later from
/// evidence (<see cref="PredictionRules.Resolve"/>): kills on the killfeed, the pilot's own killmails,
/// the game log (jumps, docking, the fight ending, players shooting).
/// </summary>
/// <param name="Claim">What would make it right: camp, hostiles, clear, gang_closing, duel_win, lose_if_stay.</param>
/// <param name="Confidence">The rule's own measure (camp probability, duel win chance), or the one its wording implies (see <see cref="Implied"/>); null: a report with no stated confidence.</param>
/// <param name="Band">The hedge word the confidence stands for: fact, likely, probably, maybe, unlikely, unrated.</param>
/// <param name="Due">After this the claim is no longer checked (unresolved if nothing settled it).</param>
/// <param name="GateId">Camp: the gate.</param>
/// <param name="GateTo">Camp: the system on the other side of the gate (to see the pilot pass it).</param>
/// <param name="Source">Intel: who reported it.</param>
/// <param name="Ship">Duel: the enemy hull.</param>
public sealed record Prediction(
    string Id, DateTime At, string RuleId, string Claim, double? Confidence, string Band,
    long? SystemId, string? Subject, DateTime Due, string Text,
    long? GateId = null, long? GateTo = null, string? Source = null, string? Ship = null, bool Implied = false)
{
    /// <summary>Gang: the player attackers observed in the closing sighting.</summary>
    public long[]? GangPilots { get; init; }

    /// <summary>Camp and intel: the pilot went through the gate or the system at this time.</summary>
    public DateTime? PassedAt { get; init; }

    /// <summary>Fight claims: the fight the call was about ended (its last combat line).</summary>
    public DateTime? FightEndedAt { get; init; }

    /// <summary>Fight claims: the pilot left (jumped, docked, warped out) rather than staying to the end.</summary>
    public bool? Left { get; init; }

    public string? LeftHow { get; init; }

    /// <summary>Fight claims: a loss would have been seen (ESI killmails readable, or the killfeed on with the pilot online).</summary>
    public bool? LossCheck { get; init; }
}

/// <summary>A prediction once settled.</summary>
/// <param name="Outcome">right, wrong, untested (the pilot acted on it, so it was never put to the test), unresolved (no evidence either way).</param>
/// <param name="Happened">Did the claimed event happen (duel: did you win)? Null when untested or unresolved. Used for the Brier score.</param>
/// <param name="Evidence">What settled it, in a sentence.</param>
public sealed record PredictionOutcome(Prediction Prediction, string Outcome, DateTime ResolvedAt, string Evidence, bool? Happened = null)
{
    public const string Right = "right", Wrong = "wrong", Untested = "untested", Unresolved = "unresolved";

    /// <summary>Counts for calibration (right or wrong); untested and unresolved do not.</summary>
    public bool Scored => Outcome is Right or Wrong;
}

/// <summary>Something seen after a prediction that may settle it.</summary>
public abstract record Evidence(DateTime Time)
{
    /// <summary>A kill (killfeed or the pilot's ESI killmails), at its killmail time.</summary>
    /// <param name="AttackerIds">The player attackers, for matching the sighting to a gang.</param>
    /// <param name="JumpsFromPilot">Jumps from the pilot when it was seen (null: far or unknown).</param>
    /// <param name="Attackers">"3 attackers (Thrasher, Atron)", for the loss autopsy.</param>
    public sealed record Kill(DateTime Time, long SystemId, long? GateId, bool Npc, bool PilotVictim, bool PilotAttacker, bool Pod,
        string? VictimShip, IReadOnlyCollection<long> AttackerIds, int? JumpsFromPilot, long KillmailId = 0, string? Attackers = null) : Evidence(Time);

    /// <summary>The pilot entered a system (a jump in the game log).</summary>
    public sealed record Arrived(DateTime Time, long FromSystemId, long SystemId) : Evidence(Time);

    /// <summary>A player shot at the pilot (combat log).</summary>
    public sealed record PlayerEngaged(DateTime Time, long SystemId, string Pilot) : Evidence(Time);

    /// <summary>The fight ended at its last combat line.</summary>
    /// <param name="Left">The pilot left before the end (jumped, docked, or warped out while losing: inferred).</param>
    /// <param name="LossCheck">A loss would show up (ESI killmails readable, or the killfeed on and the pilot online).</param>
    public sealed record FightEnded(DateTime Time, bool Left, string How, bool LossCheck) : Evidence(Time);

    /// <summary>Time passing (expiry, grace periods).</summary>
    public sealed record Clock(DateTime Time) : Evidence(Time);
}

/// <summary>
/// Which alerts are predictions, and what settles each kind. Pure: alerts and evidence in,
/// predictions and outcomes out, so every rule is tested on its own.
/// </summary>
public static class PredictionRules
{
    /// <summary>After a fight ends, how long a loss may take to show up (killfeed delay, ESI's 5-minute cache).</summary>
    public static readonly TimeSpan LossGrace = TimeSpan.FromMinutes(6);

    /// <summary>After passing a camp's gate or entering a reported system: how long without a player shooting means "nobody there".</summary>
    public static readonly TimeSpan PassQuiet = TimeSpan.FromSeconds(90);

    /// <summary>Confidence the wording of a fight call implies (the calls carry no number of their own).</summary>
    public static readonly IReadOnlyDictionary<string, double> ImpliedConfidence = new Dictionary<string, double>
    {
        ["fight.leave"] = 0.85,          // "Warp out now": staying loses the ship, likely
        ["fight.tackled_fading"] = 0.8,  // "Tank fading. N seconds."
        ["fight.losing"] = 0.7,          // "Losing. Plan exit.": probably
    };

    /// <summary>Rules the ledger scores, with what they claim (for the Trust page).</summary>
    public static readonly IReadOnlyDictionary<string, string> Claims = new Dictionary<string, string>
    {
        ["threat.camp"] = "the gate is camped: more kills on it, or a player on you when you pass, within 30 minutes",
        ["threat.gang"] = "the gang comes within one jump of you within 30 minutes",
        ["intel.report"] = "hostiles in the system: a kill there or a player on you there within 20 minutes",
        ["intel.clear"] = "the system stays clear: no kill there and nobody on you there for 15 minutes",
        ["fight.duel"] = "the win chance: you kill that ship, or it kills you",
        ["fight.losing"] = "staying loses the ship",
        ["fight.leave"] = "staying loses the ship",
        ["fight.tackled_fading"] = "the tank runs out unless the tackler dies first",
    };

    /// <summary>Claims without ground truth in the logs, listed on the Trust page as not scored.</summary>
    public static readonly IReadOnlyDictionary<string, string> NotScored = new Dictionary<string, string>
    {
        ["fight.range"] = "the range estimate: the logs never say the real distance",
        ["fight.shield_gone"] = "the HP estimate: the logs never say your real HP (pin it with \"armor sixty\")",
        ["fight.capacitor"] = "capacitor time: the logs never say your real capacitor",
    };

    /// <summary>The hedge word for a confidence: fact, likely (≥ 80%), probably (60–80%), maybe (30–60%), unlikely, unrated (none).</summary>
    public static string BandOf(double? confidence) => confidence switch
    {
        null => "unrated",
        >= 0.999 => "fact",
        >= 0.8 => "likely",
        >= 0.6 => "probably",
        >= 0.3 => "maybe",
        _ => "unlikely"
    };

    /// <summary>The prediction an alert makes, or null when it makes none the logs can check.</summary>
    /// <param name="gateDestination">A stargate's other side (static data), to see the pilot pass a camp.</param>
    public static Prediction? Open(Alert a, Func<long, long?>? gateDestination = null)
    {
        var rule = a.RuleId ?? a.Kind;
        var id = $"{a.Time:yyyyMMddHHmmss}-{rule}-{(uint)HashCode.Combine(a.Text, a.Subject):x8}";
        Prediction Make(string claim, double? confidence, TimeSpan window, bool implied = false, string? band = null) =>
            new(id, a.Time, rule, claim, confidence, band ?? BandOf(confidence), a.SystemId, a.Subject, a.Time + window, a.Text, Implied: implied);
        switch (rule)
        {
            case "threat.camp" when Long(a.Payload, "gate_id") is { } gate:
                return Make("camp", a.Confidence, TimeSpan.FromMinutes(30)) with { GateId = gate, GateTo = gateDestination?.Invoke(gate) };
            case "threat.gang" when Bool(a.Payload, "closing") == true && Longs(a.Payload, "attacker_ids") is { Length: > 0 } pilots:
                return Make("gang_closing", a.Confidence, TimeSpan.FromMinutes(30)) with { GangPilots = pilots };
            case "intel.report" when a.SystemId is not null:
                return Make("hostiles", a.Confidence, TimeSpan.FromMinutes(20)) with { Source = Str(a.Payload, "speaker") };
            case "intel.clear" when a.SystemId is not null:
                return Make("clear", a.Confidence, TimeSpan.FromMinutes(15)) with { Source = Str(a.Payload, "speaker") };
            case "fight.duel" when a.Confidence is { } win:
                // The band is about the more likely side: "about 30 percent" says "you probably lose"
                return Make("duel_win", win, TimeSpan.FromMinutes(20), band: BandOf(Math.Max(win, 1 - win))) with { Ship = Str(a.Payload, "ship") };
            case "fight.losing" or "fight.leave" or "fight.tackled_fading":
                return Make("lose_if_stay", a.Confidence ?? ImpliedConfidence[rule], TimeSpan.FromMinutes(20), implied: a.Confidence is null);
            default:
                return null;
        }
    }

    /// <summary>What one piece of evidence does to an open prediction: nothing, an update, or an outcome.</summary>
    public readonly record struct Step(Prediction? Updated, PredictionOutcome? Done)
    {
        public static readonly Step None = new(null, null);
        public static Step Update(Prediction p) => new(p, null);
    }

    public static Step Resolve(Prediction p, Evidence e) => p.Claim switch
    {
        "camp" => Camp(p, e),
        "hostiles" => Hostiles(p, e),
        "clear" => Clear(p, e),
        "gang_closing" => Gang(p, e),
        "duel_win" => Duel(p, e),
        "lose_if_stay" => LoseIfStay(p, e),
        _ => e.Time > p.Due ? Settle(p, e, PredictionOutcome.Unresolved, "no rule checks this claim") : Step.None
    };

    private static Step Settle(Prediction p, Evidence e, string outcome, string why, bool? happened = null)
        => new(null, new PredictionOutcome(p, outcome, e.Time, why, happened));

    private static string T(DateTime t) => t.ToString("HH:mm:ss");

    private static Step Camp(Prediction p, Evidence e)
    {
        switch (e)
        {
            case Evidence.Kill k when !k.Npc && k.Time > p.At && k.Time <= p.Due && k.GateId == p.GateId:
                return Settle(p, e, PredictionOutcome.Right,
                    $"another {(k.Pod ? "pod " : "")}kill on {p.Subject ?? "the gate"} at {T(k.Time)}{(k.PilotVictim ? " (yours)" : "")}", true);
            case Evidence.Arrived ar when p.PassedAt is null && ar.Time > p.At && ar.Time <= p.Due && p.GateTo is { } other && p.SystemId is { } sys
                                          && ((ar.FromSystemId == sys && ar.SystemId == other) || (ar.FromSystemId == other && ar.SystemId == sys)):
                return Step.Update(p with { PassedAt = ar.Time });
            case Evidence.PlayerEngaged pe when p.PassedAt is { } passed && pe.Time >= passed && pe.Time - passed <= PassQuiet
                                                && (pe.SystemId == p.SystemId || pe.SystemId == p.GateTo):
                return Settle(p, e, PredictionOutcome.Right, $"{pe.Pilot} engaged you {(pe.Time - passed).TotalSeconds:0} s after you went through the gate", true);
            case Evidence.Clock c when p.PassedAt is { } passed && c.Time - passed > PassQuiet:
                return Settle(p, e, PredictionOutcome.Wrong, $"you went through the gate at {T(passed)} and no player engaged you", false);
            case Evidence.Clock c when c.Time > p.Due:
                return Settle(p, e, PredictionOutcome.Unresolved, "no more kills on the gate, and you did not go through it");
        }
        return Step.None;
    }

    private static Step Hostiles(Prediction p, Evidence e)
    {
        switch (e)
        {
            // A kill just before the report is what the reporter saw
            case Evidence.Kill k when !k.Npc && k.SystemId == p.SystemId && k.Time > p.At - TimeSpan.FromMinutes(2) && k.Time <= p.Due:
                return Settle(p, e, PredictionOutcome.Right, $"a kill in {p.Subject ?? "the system"} at {T(k.Time)}", true);
            case Evidence.PlayerEngaged pe when pe.SystemId == p.SystemId && pe.Time >= p.At && pe.Time <= p.Due:
                return Settle(p, e, PredictionOutcome.Right, $"{pe.Pilot} engaged you in {p.Subject ?? "the system"} at {T(pe.Time)}", true);
            case Evidence.Arrived ar when p.PassedAt is null && ar.SystemId == p.SystemId && ar.Time >= p.At && ar.Time <= p.Due:
                return Step.Update(p with { PassedAt = ar.Time });
            case Evidence.Clock c when p.PassedAt is { } passed && c.Time - passed > PassQuiet:
                return Settle(p, e, PredictionOutcome.Wrong, $"you were in {p.Subject ?? "the system"} at {T(passed)}: no kill, no player on you", false);
            case Evidence.Clock c when c.Time > p.Due:
                return Settle(p, e, PredictionOutcome.Unresolved, "no kill there, and you did not go there");
        }
        return Step.None;
    }

    private static Step Clear(Prediction p, Evidence e)
    {
        switch (e)
        {
            case Evidence.Kill k when !k.Npc && k.SystemId == p.SystemId && k.Time > p.At && k.Time <= p.Due:
                return Settle(p, e, PredictionOutcome.Wrong, $"a kill in {p.Subject ?? "the system"} at {T(k.Time)}", false);
            case Evidence.PlayerEngaged pe when pe.SystemId == p.SystemId && pe.Time >= p.At && pe.Time <= p.Due:
                return Settle(p, e, PredictionOutcome.Wrong, $"{pe.Pilot} engaged you there at {T(pe.Time)}", false);
            case Evidence.Clock c when c.Time > p.Due:
                return Settle(p, e, PredictionOutcome.Right, $"no kill in {p.Subject ?? "the system"} and nobody on you there for {(p.Due - p.At).TotalMinutes:0} minutes", true);
        }
        return Step.None;
    }

    private static Step Gang(Prediction p, Evidence e)
    {
        switch (e)
        {
            case Evidence.Kill k when !k.Npc && k.Time > p.At && k.Time <= p.Due && k.JumpsFromPilot is <= 1
                                      && p.GangPilots is { } pilots && k.AttackerIds.Any(pilots.Contains):
                return Settle(p, e, PredictionOutcome.Right, $"the gang killed {(k.JumpsFromPilot == 0 ? "in your system" : "one jump from you")} at {T(k.Time)}", true);
            case Evidence.Clock c when c.Time > p.Due:
                return Settle(p, e, PredictionOutcome.Wrong, "the gang did not come within one jump of you in 30 minutes", false);
        }
        return Step.None;
    }

    private static Step Duel(Prediction p, Evidence e)
    {
        var said = p.Confidence ?? 0.5;
        switch (e)
        {
            case Evidence.Kill k when k.PilotAttacker && !k.PilotVictim && !k.Pod && k.Time >= p.At - TimeSpan.FromMinutes(1) && k.Time <= p.Due
                                      && p.Ship is { } ship && string.Equals(k.VictimShip, ship, StringComparison.OrdinalIgnoreCase):
                return Settle(p, e, said >= 0.5 ? PredictionOutcome.Right : PredictionOutcome.Wrong, $"you killed the {ship} at {T(k.Time)}", true);
            case Evidence.Kill k when k.PilotVictim && !k.Pod && k.Time >= p.At - TimeSpan.FromSeconds(10) && k.Time <= p.Due:
                return Settle(p, e, said < 0.5 ? PredictionOutcome.Right : PredictionOutcome.Wrong, $"you lost your {k.VictimShip ?? "ship"} at {T(k.Time)}", false);
            case Evidence.FightEnded fe when p.FightEndedAt is null && fe.Time >= p.At - TimeSpan.FromMinutes(1):
                return Step.Update(p with { FightEndedAt = fe.Time, Left = fe.Left, LeftHow = fe.How, LossCheck = fe.LossCheck });
            case Evidence.Clock c when (p.FightEndedAt is { } end && c.Time - end > LossGrace) || c.Time > p.Due:
                return Settle(p, e, PredictionOutcome.Unresolved, "neither ship died (disengaged)");
        }
        return Step.None;
    }

    private static Step LoseIfStay(Prediction p, Evidence e)
    {
        switch (e)
        {
            case Evidence.Kill k when k.PilotVictim && !k.Pod && k.Time >= p.At - TimeSpan.FromSeconds(5)
                                      && (p.FightEndedAt is not { } end || k.Time <= end + TimeSpan.FromSeconds(60)) && k.Time <= p.Due:
                return Settle(p, e, PredictionOutcome.Right,
                    $"you lost your {k.VictimShip ?? "ship"} at {T(k.Time)}, {(k.Time - p.At).TotalSeconds:0} s after the call{(p.Left == true ? $" (you had {p.LeftHow})" : "")}", true);
            case Evidence.FightEnded fe when p.FightEndedAt is null && fe.Time >= p.At - TimeSpan.FromSeconds(5):
                return Step.Update(p with { FightEndedAt = fe.Time, Left = fe.Left, LeftHow = fe.How, LossCheck = fe.LossCheck });
            case Evidence.Clock c when p.FightEndedAt is { } end && c.Time - end >= LossGrace:
                if (p.Left == true)
                    return Settle(p, e, PredictionOutcome.Untested, $"you {p.LeftHow} {(end - p.At).TotalSeconds:0} s after the call and kept the ship: the call was heeded, not tested");
                if (p.LossCheck != true)
                    return Settle(p, e, PredictionOutcome.Unresolved, "you stayed and the fight ended, but a loss could not be checked (no ESI killmails, killfeed off or offline)");
                return Settle(p, e, PredictionOutcome.Wrong, "you stayed, the fight ended, and no loss showed up: the tank held", false);
            case Evidence.Clock c when p.FightEndedAt is null && c.Time > p.Due:
                return Settle(p, e, PredictionOutcome.Unresolved, "the fight's end was never seen");
        }
        return Step.None;
    }

    private static long[] Longs(JsonElement? payload, string name)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(name, out var values)
            || values.ValueKind != JsonValueKind.Array) return [];
        var ids = new List<long>();
        foreach (var value in values.EnumerateArray())
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id) && id > 0) ids.Add(id);
        return ids.ToArray();
    }

    private static long? Long(JsonElement? payload, string name)
        => payload is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;

    private static bool? Bool(JsonElement? payload, string name)
        => payload is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static string? Str(JsonElement? payload, string name)
        => payload is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
