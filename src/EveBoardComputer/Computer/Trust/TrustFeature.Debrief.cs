using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>Debriefs: the fight recorded once a second, summed up when it ends, stored, spoken briefly.</summary>
public sealed partial class TrustFeature
{
    public const string DebriefsFile = "debriefs.jsonl";

    private readonly JsonLineStore<Debrief> _debriefs;
    private readonly List<(string Id, Task<bool> ShipSurvived)> _pendingAbyssDebriefs = [];

    /// <summary>The last fights' debriefs (debriefs.jsonl).</summary>
    public JsonLineStore<Debrief> Debriefs => _debriefs;

    private const int RetainedFightShares = 256;
    private readonly AssistantFile _fightShares;
    internal sealed record FightShare(Guid Id, string Encounter, long PilotId, DateTime At, string Evidence, FightShareFields Fields);

    internal Guid CreateFightShare(FightReview fight, FightShareFields fields)
    {
        if (fight.PilotId is not { } pilot) throw new ArgumentException("Encounter unavailable.");
        var evidence = ShareReport.Fight(fight).Text(fields);
        return _fightShares.Locked(path =>
        {
            var shares = AssistantFile.Read<List<FightShare>>(path) ?? [];
            if (shares.Find(s => s.Encounter == fight.Id && s.PilotId == pilot && s.Fields == fields && s.Evidence == evidence) is { } known)
                return known.Id;
            var id = Guid.NewGuid();
            shares.Add(new(id, fight.Id, pilot, fight.At, evidence, fields));
            AssistantFile.Write(path, shares.TakeLast(RetainedFightShares).ToArray());
            return id;
        });
    }

    internal FightShare? SharedFight(Guid shareId) => _fightShares.Locked(path =>
        AssistantFile.Read<List<FightShare>>(path)?.Find(share => share.Id == shareId));

    internal FightReview? Review(string id)
    {
        lock (_reviewLock)
        {
            if (id.StartsWith(FightReview.LossPrefix, StringComparison.Ordinal))
            {
                if (Autopsies.Find(id[FightReview.LossPrefix.Length..]) is not { } loss) return null;
                return FightReview.Build(loss.DebriefId is { } key ? Debriefs.Find(key) : null, loss);
            }
            var fight = Debriefs.Find(id);
            var linked = fight?.AutopsyId is { } mail ? Autopsies.Find(mail) : Autopsies.All().LastOrDefault(a => a.DebriefId == id);
            return fight is not null || linked is not null ? FightReview.Build(fight, linked) : null;
        }
    }

    internal FightReview? LatestReview(long? pilotId)
    {
        if (pilotId is null) return null;
        lock (_reviewLock)
        {
            var fight = Debriefs.All().Where(d => d.Encounter?.CharacterId == pilotId).MaxBy(d => d.LeftAt ?? d.End);
            var loss = Autopsies.All().Where(a => a.PilotId == pilotId).MaxBy(a => a.At);
            if (loss is not null && (fight is null || loss.At >= (fight.LeftAt ?? fight.End)))
                return FightReview.Build(loss.DebriefId is { } key ? Debriefs.Find(key) : null, loss);
            return fight is null ? null : FightReview.Build(fight, fight.AutopsyId is { } mail ? Autopsies.Find(mail) : null);
        }
    }

    internal sealed record EncounterSummary(string Id, long? PilotId, string? Pilot, string? Ship, string? System, DateTime At, string Outcome);

    internal EncounterSummary[] Encounters()
    {
        lock (_reviewLock)
        {
            var losses = Autopsies.All();
            var byMail = losses.ToDictionary(a => a.Id);
            var byDebrief = losses.Where(a => a.DebriefId is not null).ToLookup(a => a.DebriefId!);
            var linked = new HashSet<string>();
            var rows = new List<EncounterSummary>();
            foreach (var fight in Debriefs.All())
            {
                var loss = fight.AutopsyId is { } mail ? byMail.GetValueOrDefault(mail) : byDebrief[fight.Id].LastOrDefault();
                if (loss is not null) linked.Add(loss.Id);
                rows.Add(new(fight.Id, fight.Encounter?.CharacterId ?? loss?.PilotId, fight.Pilot ?? loss?.Pilot,
                    fight.Ship ?? loss?.Ship, fight.System ?? loss?.System, loss?.At ?? fight.LeftAt ?? fight.End,
                    loss is not null || fight.Lost ? "Ship lost" : fight.Ending));
            }
            foreach (var loss in losses.Where(a => !linked.Contains(a.Id)))
                rows.Add(new(FightReview.LossPrefix + loss.Id, loss.PilotId, loss.Pilot, loss.Ship, loss.System, loss.At, "Ship lost"));
            return rows.OrderByDescending(row => row.At).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
        }
    }

    internal static string? ReviewId(Alert alert)
    {
        if (alert.Payload is not { ValueKind: JsonValueKind.Object } payload) return null;
        return alert.RuleId switch
        {
            "debrief.fight" when payload.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String => id.GetString(),
            "autopsy.loss" when payload.TryGetProperty("killmail_id", out var mail) && mail.ValueKind == JsonValueKind.Number
                && mail.TryGetInt64(out var number) => FightReview.LossPrefix + number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null
        };
    }

    internal static string InboxText(Alert alert)
        => alert.RuleId == "debrief.fight" && alert.Payload is { ValueKind: JsonValueKind.Object } payload
            && payload.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String
            ? summary.GetString()! : alert.Text;

    // The fight's calls: alerts with a fight.* rule, kept a while (a call is often raised in the same
    // moment the fight starts, before this feature's next look)
    private readonly List<(Alert Alert, FightEncounter Encounter)> _fightCalls = [];

    partial void RememberCall(Alert a, FightEncounter? encounter)
    {
        if (encounter is null) return;
        _fightCalls.Add((a, encounter));
        _fightCalls.RemoveAll(c => a.Time - c.Alert.Time > TimeSpan.FromMinutes(30));
    }

    private List<Alert> CallsFor(FightEncounter encounter)
        => _fightCalls.Where(c => c.Encounter == encounter).Select(c => c.Alert).ToList();

    partial void RecordSample(Track track, FightState.View view, FightState.View? eventView, DateTime now)
    {
        track.Ship ??= view.Ship?.Ship;
        if (eventView is not null)
        {
            var sample = FightSample.From(track.LastEvent, eventView);
            var before = track.Samples.FindLastIndex(s => s.At <= sample.At);
            track.Samples.Insert(before + 1, sample);
            track.SampledEvent = track.LastEvent;
        }
        if (track.Samples.Count > 0 && now > track.Samples[^1].At)
        {
            var observation = FightSample.From(now, view);
            var previous = track.Samples[^1];
            if (observation.Tackled != previous.Tackled || observation.Tackler != previous.Tackler)
                track.Samples.Add(observation);
        }
        if (track.Samples.Count > 3600) track.Samples.RemoveRange(0, track.Samples.Count - 3600);
    }

    partial void FightEnded(Track track, bool left, string how, DateTime? leftAt, DateTime now)
    {
        FightEvidence evidence;
        lock (track.State)
        {
            var graphEnd = leftAt ?? track.Recording.LogGaps.Extend(track.LastEvent, now);
            var marker = track.Recording.AbyssExit?.Outcome switch
            {
                AbyssOutcome.Lost => FightMarker.Loss,
                AbyssOutcome.LikelyLost => null,
                _ => leftAt is null ? null : FightMarker.Exit
            };
            evidence = track.Recording.At(track.Start, graphEnd, marker, track.LastEvent);
        }
        var calls = CallsFor(track.Encounter);
        // A brush (a stray hit, a rat on the way past) is not worth a debrief
        if ((track.LastEvent - track.Start).TotalSeconds < 3 && evidence.Damage.Sum(d => d.In + d.Out) < 200 && calls.Count == 0) return;
        var system = track.Recording.Site?.SystemName;
        var id = $"{track.Encounter.CharacterId}-{track.SystemId}-{track.Start:yyyyMMddHHmmss}";
        var d = MarkLoss(DebriefBuilder.Build(id, track.Start, track.LastEvent, track.Ship, system, evidence.DamageIn, evidence.DamageOut,
            evidence.HasLogGap ? [] : track.Samples, calls, left, how, leftAt) with
        {
            Encounter = track.Encounter, Pilot = track.Who?.Name, Evidence = evidence,
            AbyssEntry = track.Recording.AbyssEntry,
            Lost = track.Recording.AbyssExit is { Outcome: AbyssOutcome.Lost }
        });
        _debriefs.Put(d);
        ReconcileDebriefs();
        d = _debriefs.Find(d.Id) ?? d;
        track.Reaction = evidence.HasLogGap ? null : ReactionLearning.FromDebrief(d, track.Samples);
        track.Lost |= d.Lost;
        if (!d.Lost && track.Recording.AbyssExit?.ShipSurvived is { } check && !check.IsCompleted)
            _pendingAbyssDebriefs.Add((d.Id, check));
        else
            PublishDebrief(d, track.Recording.AbyssExit?.ShipSurvived);
    }

    private void PublishAbyssDebriefs()
    {
        foreach (var pending in _pendingAbyssDebriefs.ToArray())
        {
            var debrief = _debriefs.Find(pending.Id);
            if (!pending.ShipSurvived.IsCompleted && debrief is { Lost: false }) continue;
            _pendingAbyssDebriefs.Remove(pending);
            if (debrief is not null) PublishDebrief(debrief, pending.ShipSurvived);
        }
    }

    private void PublishDebrief(Debrief d, Task<bool>? shipSurvived)
    {
        if (!d.Lost && shipSurvived is { IsCompletedSuccessfully: true, Result: true } && d.LeftAt is { } at)
        {
            d = d with { Left = true, Ending = AbyssExit.Left, Evidence = d.Evidence?.Through(at, FightMarker.Exit) };
            _debriefs.Put(d);
        }
        _bus.Raise(1, "debrief", DebriefBuilder.Text(d),
            url: d.AutopsyId is { } mail && long.TryParse(mail, out var kill) && kill > 0 ? $"https://zkillboard.com/kill/{kill}/" : null,
            facts: new AlertFacts("debrief.fight", null, d.Encounter?.SystemId is > 0 and var system ? system : null, d.Ship, new
            {
                id = d.Id, summary = string.Join(" · ", new[] { d.Ship, d.System, d.Lost ? "Ship lost" : d.Ending }.OfType<string>()),
                seconds = Math.Round(d.Duration.TotalSeconds), damage_in = d.DamageIn, damage_out = d.DamageOut,
                ending = d.Ending, calls = d.Calls.Count
            }, d.Encounter?.CharacterId));
    }

    /// <summary>A call the debrief listed as pending was settled: show its outcome there.</summary>
    partial void DebriefSettled(PredictionOutcome o) => ReconcileDebriefs();

    private void ReconcileDebriefs()
    {
        (Dictionary<string, PredictionOutcome> Settled, HashSet<string> Open)? status = null;
        _debriefs.UpdateAll(d =>
        {
            if (!d.Calls.Any(c => c.Outcome == "pending")) return d;
            status ??= Ledger.CallStatus();
            if (status is not { } known) return d;
            List<DebriefCall>? calls = null;
            for (var i = 0; i < d.Calls.Count; i++)
            {
                var call = d.Calls[i];
                if (call.Outcome != "pending") continue;
                if (call.PredictionId is { } id && known.Settled.TryGetValue(id, out var outcome))
                    (calls ??= [.. d.Calls])[i] = call with { Outcome = outcome.Outcome, Why = outcome.Evidence };
                else if (call.PredictionId is null || !known.Open.Contains(call.PredictionId))
                    (calls ??= [.. d.Calls])[i] = call with { Outcome = PredictionOutcome.Unresolved, Why = "Evidence check unavailable" };
            }
            return calls is null ? d : d with { Calls = calls };
        });
    }

    private partial object DebriefsSnapshot(int count) => Debriefs.All().TakeLast(count).Reverse().Select(d => new
    {
        id = d.Id, start = d.Start, end = d.End, duration = DebriefBuilder.Duration(d.Duration), system = d.System, ship = d.Ship,
        damage_in = d.DamageIn, damage_out = d.DamageOut,
        closest_call = d.ClosestCall is null ? null : $"{d.ClosestCall}{(d.ClosestAt is { } at ? $" at {at:HH:mm:ss}" : "")}",
        ending = d.Lost ? "ship lost" : d.Ending, lost = d.Lost,
        calls = d.Calls.Select(c => new { at = c.At, rule = c.Rule, said = c.Said, outcome = c.Outcome, why = c.Why }).ToList(),
        change = d.Change, autopsy = d.AutopsyId
    }).ToList();
}
