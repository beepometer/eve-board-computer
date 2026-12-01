using EveBoardComputer.Logs;
using Microsoft.Extensions.Logging;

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
        var prior = Autopsies.Find(id);
        if (prior is not null && (prior.Evidence is not null || loss.AbyssNpcs is not { Count: > 0 })) return;

        var track = TrackFor(loss);
        var recorded = Debriefs.All();
        var now = Now;
        var debrief = recorded.LastOrDefault(d => d.Encounter is { } encounter
            && (loss.Encounter is null || loss.Encounter == encounter)
            && (d.AbyssEntry is null && loss.Encounter is not null ||
                d.MatchesLoss(loss.CharacterId, loss.SystemId, loss.Time, now))
            && (d.AbyssEntry is null || d.AutopsyId is null || d.AutopsyId == id));
        var encounterId = track?.Encounter ?? loss.Encounter ?? debrief?.Encounter;
        var alerts = _bus.Recent(AlertJournal.Keep, loss.Time - AutopsyBuilder.Lookback - TimeSpan.FromSeconds(10))
            .Where(a => a.RuleId?.StartsWith("fight.", StringComparison.Ordinal) != true).ToList();
        if (encounterId is { } fight) alerts.AddRange(CallsFor(fight));
        var fix = _pilot.FixFor(loss.CharacterId);
        var system = fix.Sde?.Systems.GetValueOrDefault(loss.SystemId)?.Name;
        var evidence = LossEvidence(loss.Time, track, debrief, encounterId);
        var recovered = loss.AbyssNpcs is { Count: > 0 } ? RecoverAbyssFight(loss) : null;
        if (recovered is not null && (evidence is null || evidence.HasLogGap || evidence.Start > recovered.Evidence.Start ||
            evidence.End < recovered.Evidence.Damage.LastOrDefault()?.At))
        {
            evidence = recovered.Evidence;
            encounterId = new(loss.CharacterId, loss.SystemId, evidence.Start);
            if (debrief is null)
            {
                // The stale location can leave a truncated debrief with the same first combat line.
                var previous = recorded.Where(d => d.Encounter?.CharacterId == loss.CharacterId && d.Start == evidence.Start
                    && d.LeftAt is null && d.AutopsyId is null).Take(2).ToArray();
                if (previous.Length == 1)
                    debrief = previous[0] with
                    {
                        Encounter = encounterId, End = evidence.End, Ship = loss.VictimShip, System = system,
                        DamageIn = evidence.DamageIn, DamageOut = evidence.DamageOut,
                        Timeline = recovered.Timeline.ToList(), Evidence = evidence,
                        Estimate = null, Calls = [], Change = [], LowestPct = null, ClosestCall = null, ClosestAt = null
                    };
            }
        }
        else recovered = null;

        var analysis = AutopsyBuilder.Build(loss with { Encounter = encounterId }, system,
            track is null || evidence?.HasLogGap == true || recovered is not null ? [] : track.Samples, alerts, debrief?.Id,
            evidence?.Start, recovered?.Timeline);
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
        if (debrief is not null) Debriefs.Put(debrief.ConfirmLoss(id, loss.Time));

        var age = now - loss.Time;
        if (prior is not null || debrief?.AbyssEntry is not null || loss.CharacterId != fix.Who?.CharacterId
            || age < TimeSpan.Zero || age > PredictionRules.LossGrace + TimeSpan.FromMinutes(2))
            return;
        _bus.Raise(1, "debrief", $"{autopsy.Ship ?? "Ship"} lost{(system is null ? "" : $" in {system}")}.",
            "Ship lost.", url: loss.KillmailId > 0 ? $"https://zkillboard.com/kill/{loss.KillmailId}/" : null,
            facts: new AlertFacts("autopsy.loss", null, loss.SystemId, autopsy.Ship, new
            {
                killmail_id = loss.KillmailId, debrief = debrief?.Id, fight_recorded = evidence is not null
            }, loss.CharacterId));
    }

    private AbyssLossRecording? RecoverAbyssFight(Evidence.Kill loss)
    {
        if (_logs is null || loss.CharacterId is not { } pilot) return null;
        try
        {
            return _logs.ListFiles([LogKind.Game], 100)
                .Where(file => file.CharacterId == pilot && file.SessionStarted <= loss.Time &&
                    file.LastWriteUtc >= loss.Time - AbyssLossRecording.ClockTolerance)
                .Select(file => AbyssLossRecording.Replay(loss,
                    _logs.ReadEntries(_logs.Resolve(LogKind.Game, file.File), LogKind.Game), file.Listener))
                .OfType<AbyssLossRecording>().MaxBy(recording => recording.Evidence.Damage.LastOrDefault()?.At);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogDebug(ex, "Abyss loss recording unavailable");
            return null;
        }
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
        var now = Now;
        var loss = losses.LastOrDefault(a => a.Encounter == encounter
                && (d.AbyssEntry is null || d.MatchesLoss(a.PilotId, a.SystemId, a.At, now)))
            ?? losses.LastOrDefault(a => a.Encounter is null && a.DebriefId is null
                && d.MatchesLoss(a.PilotId, a.SystemId, a.At, now));
        if (loss is null) return d;
        if (loss.DebriefId is { } linked && linked != d.Id) return d;
        Autopsies.Put(loss with { DebriefId = d.Id, Encounter = encounter });
        return d.ConfirmLoss(loss.Id, loss.At);
    }

    private partial object AutopsiesSnapshot(int count) => Autopsies.All().TakeLast(count).Reverse().Select(a => new
    {
        id = a.Id, at = a.At, ship = a.Ship, system = a.System, attackers = a.Attackers, verdict = a.Verdict, counterfactual = a.Counterfactual,
        point_of_no_return = a.PointOfNoReturn, timeline = a.Timeline.Select(e => new { t = e.At.ToString("HH:mm:ss"), text = e.Text }).ToList(),
        note = a.Note, debrief = a.DebriefId, zkillboard = long.TryParse(a.Id, out var k) && k > 0 ? $"https://zkillboard.com/kill/{k}/" : null
    }).ToList();
}
