namespace EveBoardComputer.Computer;

/// <summary>Loss autopsy: when the pilot's ship dies (killfeed or ESI killmails), the timeline and a counterfactual.</summary>
public sealed partial class TrustFeature
{
    public const string AutopsiesFile = "autopsies.jsonl";

    private JsonLineStore<Autopsy>? _autopsies;

    /// <summary>Loss autopsies (autopsies.jsonl).</summary>
    public JsonLineStore<Autopsy> Autopsies => _autopsies ??= new JsonLineStore<Autopsy>(_folder, AutopsiesFile, a => a.Id, keep: 50);

    partial void OnEvidence(Evidence e)
    {
        if (e is not Evidence.Kill { PilotVictim: true, Pod: false } loss) return;
        var id = loss.KillmailId.ToString();
        if (Autopsies.Find(id) is not null) return;

        var track = TrackFor(loss);
        var debrief = Debriefs.All().LastOrDefault(d => d.Encounter is { } encounter
            && (loss.Encounter is { } matched ? matched == encounter : encounter.Contains(loss, d.End, d.LeftAt)));
        var encounterId = track?.Encounter ?? loss.Encounter ?? debrief?.Encounter;
        var alerts = _bus.Recent(AlertJournal.Keep, loss.Time - AutopsyBuilder.Lookback - TimeSpan.FromSeconds(10))
            .Where(a => a.RuleId?.StartsWith("fight.", StringComparison.Ordinal) != true)
            .ToList();
        if (encounterId is { } fight) alerts.AddRange(CallsFor(fight));
        var system = _pilot.Now.Sde?.Systems.GetValueOrDefault(loss.SystemId)?.Name;
        var autopsy = AutopsyBuilder.Build(loss with { Encounter = encounterId }, system, track is null ? [] : track.Samples, alerts, debrief?.Id);
        Autopsies.Put(autopsy);
        if (debrief is not null) Debriefs.Put(debrief with { Lost = true, AutopsyId = id });

        var age = Now - loss.Time;
        if (loss.Encounter is null || loss.CharacterId != _pilot.Now.Who?.CharacterId
            || age < TimeSpan.Zero || age > PredictionRules.LossGrace + TimeSpan.FromMinutes(2))
            return;
        _bus.Raise(1, "debrief", $"{autopsy.Ship ?? "Ship"} lost{(system is null ? "" : $" in {system}")}.",
            "Ship lost.", url: loss.KillmailId > 0 ? $"https://zkillboard.com/kill/{loss.KillmailId}/" : null,
            facts: new AlertFacts("autopsy.loss", null, loss.SystemId, autopsy.Ship, new
            {
                killmail_id = loss.KillmailId, point_of_no_return = autopsy.PointOfNoReturn, debrief = debrief?.Id, fight_recorded = track?.Samples.Count > 0
            }, loss.CharacterId));
    }

    private Debrief MarkLoss(Debrief d)
    {
        if (d.Encounter is null || Autopsies.All().LastOrDefault(a => a.Encounter == d.Encounter) is not { } loss) return d;
        Autopsies.Put(loss with { DebriefId = d.Id });
        return d with { Lost = true, AutopsyId = loss.Id };
    }

    private partial object AutopsiesSnapshot(int count) => Autopsies.All().TakeLast(count).Reverse().Select(a => new
    {
        id = a.Id, at = a.At, ship = a.Ship, system = a.System, attackers = a.Attackers, verdict = a.Verdict, counterfactual = a.Counterfactual,
        point_of_no_return = a.PointOfNoReturn, timeline = a.Timeline.Select(e => new { t = e.At.ToString("HH:mm:ss"), text = e.Text }).ToList(),
        note = a.Note, debrief = a.DebriefId, zkillboard = long.TryParse(a.Id, out var k) && k > 0 ? $"https://zkillboard.com/kill/{k}/" : null
    }).ToList();
}
