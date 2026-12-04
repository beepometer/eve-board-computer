namespace EveBoardComputer.Computer;

/// <summary>Loss autopsy: when the pilot's ship dies (killfeed or ESI killmails), the timeline and a counterfactual.</summary>
public sealed partial class TrustFeature
{
    public const string AutopsiesFile = "autopsies.jsonl";

    /// <summary>Loss autopsies (autopsies.jsonl).</summary>
    public JsonLineStore<Autopsy> Autopsies { get; }

    partial void OnEvidence(Evidence e)
    {
        if (e is not Evidence.Kill { PilotVictim: true, Pod: false } loss) return;
        var id = loss.KillmailId.ToString();
        if (Autopsies.Find(id) is not null) return;

        var track = TrackFor(loss);
        var debrief = loss.Encounter is { } encounter
            ? Debriefs.All().LastOrDefault(d => d.Encounter == encounter)
            : Debriefs.All().LastOrDefault(d => d.MatchesLoss(loss.CharacterId, loss.SystemId, loss.Time));
        var encounterId = track?.Encounter ?? loss.Encounter ?? debrief?.Encounter;
        var alerts = _bus.Recent(AlertJournal.Keep, loss.Time - AutopsyBuilder.Lookback - TimeSpan.FromSeconds(10))
            .Where(a => a.RuleId?.StartsWith("fight.", StringComparison.Ordinal) != true).ToList();
        if (encounterId is { } fight) alerts.AddRange(CallsFor(fight));
        var fix = _pilot.FixFor(loss.CharacterId);
        var system = fix.Sde?.Systems.GetValueOrDefault(loss.SystemId)?.Name;
        var evidence = LossEvidence(loss.Time, track, debrief, encounterId);
        var analysis = AutopsyBuilder.Build(loss with { Encounter = encounterId }, system,
            track is null || evidence?.HasLogGap == true ? [] : track.Samples, alerts, debrief?.Id, evidence?.Start);
        var autopsy = analysis with
        {
            Pilot = track?.Who?.Name ?? debrief?.Pilot ?? (fix.Who?.CharacterId == loss.CharacterId ? fix.Who?.Name : null),
            Evidence = evidence,
            RecordedAt = evidence?.Start ?? analysis.RecordedAt,
            Note = evidence is null ? analysis.Note : evidence.HasLogGap ? "Partial combat log." : "Combat log and killmail.",
            Duels = alerts.Where(a => a.RuleId == "fight.duel" && a.Time <= loss.Time)
                .Select(a => new DebriefCall(a.Time, "fight.duel", a.Text, "fact", null)).ToList()
        };
        Autopsies.Put(autopsy);
        if (debrief is not null) Debriefs.Put(debrief with { Lost = true, AutopsyId = id });

        var age = Now - loss.Time;
        if (loss.CharacterId != fix.Who?.CharacterId
            || age < TimeSpan.Zero || age > PredictionRules.LossGrace + TimeSpan.FromMinutes(2))
            return;
        _bus.Raise(1, "debrief", $"{autopsy.Ship ?? "Ship"} lost{(system is null ? "" : $" in {system}")}.",
            "Ship lost.", url: loss.KillmailId > 0 ? $"https://zkillboard.com/kill/{loss.KillmailId}/" : null,
            facts: new AlertFacts("autopsy.loss", null, loss.SystemId, autopsy.Ship, new
            {
                killmail_id = loss.KillmailId, debrief = debrief?.Id, fight_recorded = evidence is not null
            }, loss.CharacterId));
    }

    private FightEvidence? LossEvidence(DateTime at, Track? track, Debrief? debrief, FightEncounter? encounter)
    {
        if (track is null && debrief?.Evidence is { } saved) return saved.Through(at, FightMarker.Loss);
        var state = track?.State ?? (encounter?.CharacterId is { } id ? _gamelog.FightFor(id) : _gamelog.Fight);
        lock (state)
        {
            if (track is not null) return track.Recording.At(track.Start, at, FightMarker.Loss);
            if (encounter is null || CurrentEncounter(state.Recording) != encounter)
                return null;
            return state.Recording.At(encounter.Start, at, FightMarker.Loss);
        }
    }

    private Debrief MarkLoss(Debrief d)
    {
        if (d.Encounter is not { } encounter) return d;
        var losses = Autopsies.All();
        var loss = losses.LastOrDefault(a => a.Encounter == encounter)
            ?? losses.LastOrDefault(a => a.Encounter is null && a.DebriefId is null
                && d.MatchesLoss(a.PilotId, a.SystemId, a.At));
        if (loss is null) return d;
        if (loss.DebriefId is { } linked && linked != d.Id) return d;
        Autopsies.Put(loss with { DebriefId = d.Id, Encounter = encounter });
        return d with { Lost = true, AutopsyId = loss.Id };
    }

    private partial object AutopsiesSnapshot(int count) => Autopsies.All().TakeLast(count).Reverse().Select(a => new
    {
        id = a.Id, at = a.At, ship = a.Ship, system = a.System, attackers = a.Attackers, verdict = a.Verdict, counterfactual = a.Counterfactual,
        point_of_no_return = a.PointOfNoReturn, timeline = a.Timeline.Select(e => new { t = e.At.ToString("HH:mm:ss"), text = e.Text }).ToList(),
        note = a.Note, debrief = a.DebriefId, zkillboard = long.TryParse(a.Id, out var k) && k > 0 ? $"https://zkillboard.com/kill/{k}/" : null
    }).ToList();
}
