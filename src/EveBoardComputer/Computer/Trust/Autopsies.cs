namespace EveBoardComputer.Computer;

/// <summary>One moment on a loss's timeline.</summary>
public sealed record AutopsyEvent(DateTime At, string Text);

/// <summary>
/// What happened when the pilot lost a ship: the timeline from the event journal and the recorded
/// fight (game log), and a counterfactual worked out from the same recording. Everything about HP
/// and exit time is the board computer's estimate and says so.
/// </summary>
/// <param name="Id">The killmail ID.</param>
/// <param name="PointOfNoReturn">After this, warping out could no longer have finished before the loss (estimate).</param>
public sealed record Autopsy(string Id, DateTime At, string? Ship, string? System, string? Attackers, List<string> Verdict, string? Counterfactual,
    DateTime? PointOfNoReturn, List<AutopsyEvent> Timeline, string Note, string? DebriefId = null);

/// <summary>Builds the loss autopsy. Pure.</summary>
public static class AutopsyBuilder
{
    /// <summary>How far back the timeline reaches before the loss.</summary>
    public static readonly TimeSpan Lookback = TimeSpan.FromMinutes(3);

    private static readonly HashSet<string> ExitCalls = ["fight.losing", "fight.leave"];

    /// <param name="samples">The recorded fight (empty when none was seen).</param>
    /// <param name="alerts">The journal around the loss: fight calls, intel, threats, kills.</param>
    public static Autopsy Build(Evidence.Kill loss, string? system, IReadOnlyList<FightSample> samples, IReadOnlyList<Alert> alerts, string? debriefId = null)
    {
        var at = loss.Time;
        var from = at - Lookback;
        var fight = samples.Where(s => s.At >= from && s.At <= at + TimeSpan.FromSeconds(5)).ToList();
        var calls = alerts.Where(a => a.Time >= from && a.Time <= at + TimeSpan.FromSeconds(5)).OrderBy(a => a.Time).ToList();
        var timeline = Timeline(loss, fight, calls);
        var verdict = new List<string>();
        var start = fight.FirstOrDefault()?.At;
        verdict.Add($"Lost{(start is { } s ? $" {(at - s).TotalSeconds:0} s into the fight" : "")}{(loss.Attackers is null ? "" : $" to {loss.Attackers}")}.");

        var exits = calls.Where(c => c.RuleId is { } r && ExitCalls.Contains(r) && c.Time <= at).ToList();
        if (exits.Count > 0)
            verdict.Add(string.Join(", ", exits.Select(c => $"“{c.Speech ?? c.Text}” came {(at - c.Time).TotalSeconds:0} s before the loss")) + ".");
        else if (fight.Count > 0)
            verdict.Add("No leave call came before the loss.");

        var (counterfactual, pnr) = Counterfactual(at, fight, exits, calls);
        return new Autopsy(loss.KillmailId.ToString(), at, loss.VictimShip, system, loss.Attackers, verdict, counterfactual, pnr, timeline,
            fight.Count == 0
                ? "No fight was recorded before the loss (the game log was not followed, or it was one volley): the timeline is from the journal only."
                : "Times from the game log; the tank and the time getting out takes are the board computer's estimates, not a full simulation.",
            debriefId);
    }

    private static List<AutopsyEvent> Timeline(Evidence.Kill loss, List<FightSample> fight, List<Alert> calls)
    {
        var events = new List<AutopsyEvent>();
        if (fight.FirstOrDefault() is { } first)
            events.Add(new(first.At, $"Fight starts: {first.IncomingDps:0} damage a second incoming{(first.Tank is null ? "" : $", {first.Tank}")}"));
        FightSample? prev = null;
        var said = new HashSet<string>();
        foreach (var s in fight)
        {
            if (s.Tackled && prev?.Tackled != true) events.Add(new(s.At, $"Tackled by {s.Tackler ?? "someone"}"));
            if (prev is not null && s.Verdict != prev.Verdict && s.Verdict is FightState.Verdict.Thinning or FightState.Verdict.Leave && said.Add("v" + s.Verdict))
                events.Add(new(s.At, s.Verdict == FightState.Verdict.Leave ? "The numbers say leave now (estimate)" : "The numbers turn against you (estimate)"));
            if (s.Tank is { } tank)
            {
                var layer = tank.Split(' ')[0];
                if (prev?.Tank is { } pt && pt.Split(' ')[0] != layer && said.Add("layer" + layer))
                    events.Add(new(s.At, $"{(layer == "armor" ? "Shield" : "Armor")} gone, {tank} (estimate)"));
                if (s.TankPct is < 0.25 && said.Add("quarter"))
                    events.Add(new(s.At, $"Under a quarter of the tank left: {tank} (estimate)"));
            }
            prev = s;
        }
        foreach (var a in calls)
        {
            var rule = a.RuleId ?? a.Kind;
            var text = rule.StartsWith("fight.", StringComparison.Ordinal) ? $"Call: {a.Speech ?? a.Text}"
                : rule.StartsWith("debrief.", StringComparison.Ordinal) ? null
                : $"{char.ToUpperInvariant(a.Kind[0])}{a.Kind[1..]}: {a.Text}";
            if (text is not null) events.Add(new(a.Time, text));
        }
        events.Add(new(loss.Time, $"{loss.VictimShip ?? "Ship"} destroyed"));
        return events.OrderBy(e => e.At).ToList();
    }

    /// <summary>Would leaving at the first exit call have worked? And from when was it too late? (estimate)</summary>
    private static (string?, DateTime?) Counterfactual(DateTime loss, List<FightSample> fight, List<Alert> exits, List<Alert> calls)
    {
        if (fight.Count == 0) return (null, null);
        double ExitAt(DateTime t) => fight.LastOrDefault(s => s.At <= t)?.Exit ?? fight[0].Exit;
        var firstTackle = fight.FirstOrDefault(s => s.Tackled)?.At;
        var tackler = fight.FirstOrDefault(s => s.Tackled)?.Tackler;
        var lastExit = ExitAt(loss);
        // Committed: a scram holds you, or too little time is left for the warp to finish
        var lastChance = loss - TimeSpan.FromSeconds(lastExit);
        DateTime? pnr = firstTackle is { } ft && ft < lastChance ? ft : lastChance;
        var pnrText = firstTackle is { } t && t <= lastChance ? $"You were committed from {t:HH:mm:ss}, when {tackler ?? "someone"} tackled you."
            : $"You were committed from about {lastChance:HH:mm:ss}: after that a warp ({lastExit:0} s to get out) could not finish before the loss.";

        if (exits.FirstOrDefault() is not { } call)
        {
            var said = fight.FirstOrDefault(s => s.Verdict is FightState.Verdict.Leave or FightState.Verdict.Thinning);
            var why = said is not null
                ? $"The numbers turned at {said.At:HH:mm:ss}{(said.Tackled ? ", but you were already tackled, so no leave call" : "")}."
                : "The tank estimate never showed it coming: check the ship profile, pin your HP (\"armor sixty\"), or it was one big volley.";
            return ($"Estimate: {why} {pnrText}", pnr);
        }
        var exit = ExitAt(call.Time);
        var lead = (loss - call.Time).TotalSeconds;
        var name = call.Speech ?? call.Text;
        string verdict;
        if (fight.LastOrDefault(s => s.At <= call.Time) is { Tackled: true } held)
            verdict = $"At “{name}” you were already tackled by {held.Tackler ?? "someone"}: warping out was not possible; the way out was killing the tackler.";
        else if (firstTackle is { } ft2 && ft2 > call.Time && ft2 < call.Time + TimeSpan.FromSeconds(exit))
            verdict = $"Leaving at “{name}” would probably not have worked: {tackler ?? "someone"} tackled you {(ft2 - call.Time).TotalSeconds:0} s later, before a warp could finish (about {exit:0} s).";
        else if (lead > exit)
            verdict = $"Leaving at “{name}” ({lead:0} s before the loss; getting out takes about {exit:0} s) would probably have saved the ship.";
        else
            verdict = $"Even “{name}” came too late: {lead:0} s before the loss, and getting out takes about {exit:0} s.";
        return ($"Estimate: {verdict} {pnrText}", pnr);
    }
}
