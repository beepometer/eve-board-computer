using System.Text.Json.Serialization;

namespace EveBoardComputer.Computer;

/// <summary>One moment on a loss's timeline.</summary>
public sealed record AutopsyEvent(DateTime At, string Text, string? Outcome = null, string? Evidence = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Context { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Estimated { get; init; }
}

/// <summary>
/// What happened when the pilot lost a ship: the timeline from the event journal and the recorded
/// fight (game log), and a counterfactual worked out from the same recording. Everything about HP
/// and exit time is the board computer's estimate and says so.
/// </summary>
/// <param name="Id">The killmail ID.</param>
/// <param name="PointOfNoReturn">After this, warping out could no longer have finished before the loss (estimate).</param>
public sealed record Autopsy(string Id, DateTime At, string? Ship, string? System, string? Attackers, List<string> Verdict, string? Counterfactual,
    DateTime? PointOfNoReturn, List<AutopsyEvent> Timeline, string Note, string? DebriefId = null)
{
    public FightEncounter? Encounter { get; init; }
    public long? PilotId { get; init; }
    public long SystemId { get; init; }
    public string? Pilot { get; init; }
    public DateTime? RecordedAt { get; init; }
    public FightEstimate? Estimate { get; init; }
    public FightEvidence? Evidence { get; init; }
    public List<DebriefCall> Duels { get; init; } = [];
}

/// <summary>Builds the loss autopsy. Pure.</summary>
public static class AutopsyBuilder
{
    /// <summary>How far back the timeline reaches before the loss.</summary>
    public static readonly TimeSpan Lookback = TimeSpan.FromMinutes(3);

    private static readonly HashSet<string> ExitCalls = ["fight.losing", "fight.leave"];

    /// <param name="samples">The recorded fight (empty when none was seen).</param>
    /// <param name="alerts">The journal around the loss: fight calls, intel, threats, kills.</param>
    public static Autopsy Build(Evidence.Kill loss, string? system, IReadOnlyList<FightSample> samples, IReadOnlyList<Alert> alerts, string? debriefId = null,
        DateTime? recordedAt = null, IReadOnlyList<AutopsyEvent>? recordedEvents = null)
    {
        var at = loss.Time;
        var from = at - Lookback;
        var fight = samples.Where(s => s.At >= from && s.At <= at).OrderBy(s => s.At).ToList();
        var calls = alerts.Where(a => a.Time >= from && a.Time <= at + TimeSpan.FromSeconds(5)).OrderBy(a => a.Time).ToList();
        var timeline = Timeline(loss, fight, calls);
        var start = recordedAt ?? fight.FirstOrDefault()?.At;
        if (recordedEvents is { } events)
            timeline = timeline.Concat(events).OrderBy(e => e.At).ToList();
        else if (fight.Count == 0 && start is { } contact)
            timeline.Insert(0, new(contact, "Combat logged"));
        var verdict = new List<string>();
        verdict.Add($"Lost{(start is { } s ? $" {(at - s).TotalSeconds:0} s into the fight" : "")}{(loss.Attackers is null ? "" : $" to {loss.Attackers}")}.");

        var exits = calls.Where(c => c.RuleId is { } r && ExitCalls.Contains(r) && c.Time <= at).ToList();
        if (exits.Count > 0)
            verdict.Add(string.Join(", ", exits.Select(c => $"“{c.Speech ?? c.Text}” came {(at - c.Time).TotalSeconds:0} s before the loss")) + ".");
        else if (fight.Count > 0)
            verdict.Add("No leave call came before the loss.");

        var (counterfactual, pnr) = Counterfactual(at, fight, exits);
        return new Autopsy(loss.KillmailId.ToString(), at, loss.VictimShip, system, loss.Attackers, verdict, counterfactual, pnr, timeline,
            start is null
                ? "No fight was recorded before the loss (the game log was not followed, or it was one volley): the timeline is from the journal only."
                : "Times from the game log; the tank and the time getting out takes are the board computer's estimates, not a full simulation.",
            debriefId)
        {
            Encounter = loss.Encounter, PilotId = loss.CharacterId ?? loss.VictimId, SystemId = loss.SystemId,
            RecordedAt = start, Estimate = FightEstimate.From(fight)
        };
    }

    private static List<AutopsyEvent> Timeline(Evidence.Kill loss, List<FightSample> fight, List<Alert> calls)
    {
        var events = new List<AutopsyEvent>();
        if (fight.FirstOrDefault() is { } first)
            events.Add(new(first.At, "Combat logged"));
        FightSample? prev = null;
        var said = new HashSet<string>();
        foreach (var s in fight)
        {
            if (s.Tackled && prev?.Tackled != true) events.Add(new(s.At, $"Tackle attempt · {s.Tackler ?? "Unknown source"}"));
            if (!s.Tackled && prev?.Tackled == true) events.Add(new(s.At, "Tackle signal expired"));
            if (prev is not null && s.Verdict != prev.Verdict && s.Verdict is FightState.Verdict.Thinning or FightState.Verdict.Leave && said.Add("v" + s.Verdict))
                events.Add(new AutopsyEvent(s.At, s.Verdict == FightState.Verdict.Leave ? "The numbers say leave now (estimate)" : "The numbers turn against you (estimate)") { Estimated = true });
            if (s.Tank is { } tank)
            {
                var layer = tank.Split(' ')[0];
                if (prev?.Tank is { } pt && pt.Split(' ')[0] != layer && said.Add("layer" + layer))
                    events.Add(new AutopsyEvent(s.At, $"{(layer == "armor" ? "Shield" : "Armor")} gone, {tank} (estimate)") { Estimated = true });
                if (s.TankPct is < 0.25 && said.Add("quarter"))
                    events.Add(new AutopsyEvent(s.At, $"Under a quarter of the tank left: {tank} (estimate)") { Estimated = true });
            }
            prev = s;
        }
        foreach (var a in calls)
        {
            var rule = a.RuleId ?? a.Kind;
            if (rule == "fight.duel") continue;
            var isCall = rule.StartsWith("fight.", StringComparison.Ordinal);
            var text = isCall ? $"Call: {a.Speech ?? a.Text}"
                : rule.StartsWith("debrief.", StringComparison.Ordinal) ? null
                : $"{char.ToUpperInvariant(a.Kind[0])}{a.Kind[1..]}: {a.Text}";
            if (text is not null) events.Add(new AutopsyEvent(a.Time, text) { Context = !isCall });
        }
        events.Add(new(loss.Time, $"{loss.VictimShip ?? "Ship"} destroyed"));
        return events.OrderBy(e => e.At).ToList();
    }

    /// <summary>Would leaving at the first exit call have worked? And from when was it too late? (estimate)</summary>
    private static (string?, DateTime?) Counterfactual(DateTime loss, List<FightSample> fight, List<Alert> exits)
    {
        if (fight.Count == 0) return (null, null);
        var finalTackle = fight[^1].At == loss && fight[^1].Tackled
            ? fight.Skip(fight.FindLastIndex(s => !s.Tackled) + 1).First()
            : null;
        var pnrText = finalTackle is { } final ? $" Tackle signal from {final.At:HH:mm:ss} UTC through the loss." : "";

        if (exits.FirstOrDefault() is not { } call)
        {
            var said = fight.FirstOrDefault(s => s.Verdict is FightState.Verdict.Leave or FightState.Verdict.Thinning);
            var why = said is not null
                ? $"Tank pressure rose at {said.At:HH:mm:ss} UTC{(said.Tackled ? " during a tackle signal" : "")}."
                : "The tank estimate never showed it coming: check the ship profile, pin your HP (\"armor sixty\"), or it was one big volley.";
            return ($"Estimate: {why}{pnrText}", finalTackle?.At);
        }
        var atCall = fight.LastOrDefault(s => s.At <= call.Time);
        if (atCall?.Tank is null) return (null, finalTackle?.At);
        var exit = atCall.Exit;
        var lead = (loss - call.Time).TotalSeconds;
        var name = call.Speech ?? call.Text;
        var nextTackle = fight.FirstOrDefault(s => s.Tackled && s.At > call.Time && s.At < call.Time.AddSeconds(exit));
        string verdict;
        if (atCall is { Tackled: true } held)
            verdict = $"At “{name}” a tackle attempt from {held.Tackler ?? "an unknown source"} was still recent. If it landed, warp was blocked.";
        else if (nextTackle is { } next)
            verdict = $"A tackle attempt from {next.Tackler ?? "an unknown source"} came {(next.At - call.Time).TotalSeconds:0} s after “{name}”, within the estimated {exit:0} s to warp.";
        else if (lead > exit)
            verdict = $"Leaving at “{name}” ({lead:0} s before the loss; getting out takes about {exit:0} s) would probably have saved the ship.";
        else
            verdict = $"Even “{name}” came too late: {lead:0} s before the loss, and getting out takes about {exit:0} s.";
        return ($"Estimate: {verdict}{pnrText}", finalTackle?.At);
    }
}
