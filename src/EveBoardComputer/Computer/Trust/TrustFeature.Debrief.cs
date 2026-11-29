using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>Debriefs: the fight recorded once a second, summed up when it ends, stored, spoken briefly.</summary>
public sealed partial class TrustFeature
{
    public const string DebriefsFile = "debriefs.jsonl";

    private readonly JsonLineStore<Debrief> _debriefs;

    /// <summary>The last fights' debriefs (debriefs.jsonl).</summary>
    public JsonLineStore<Debrief> Debriefs
    {
        get
        {
            ReconcileDebriefs();
            return _debriefs;
        }
    }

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
    private (long In, long Out) _totals;

    partial void RememberCall(Alert a, FightEncounter? encounter)
    {
        if (encounter is null) return;
        _fightCalls.Add((a, encounter));
        _fightCalls.RemoveAll(c => a.Time - c.Alert.Time > TimeSpan.FromMinutes(30));
    }

    private List<Alert> CallsFor(FightEncounter encounter)
        => _fightCalls.Where(c => c.Encounter == encounter).Select(c => c.Alert).ToList();

    /// <summary>The session's damage totals now (the last ones seen when no session is running).</summary>
    private (long In, long Out)? SessionTotals(DateTime now)
        => _gamelog.Session?.Current(now) is { } r ? (r.DamageTaken, r.DamageDealt) : null;

    partial void AfterStep(DateTime now)
    {
        var totals = SessionTotals(now);
        if (_track is null)
            _totals = totals ?? (0, 0); // a new session starts from zero
        else if (totals is { } t)
            (_track.In, _track.Out) = t;
        else
            _track.DamageObserved = false;
    }

    partial void FightStarted(Track track, FightState.View view, DateTime now)
    {
        (track.BaseIn, track.BaseOut) = _totals;
        var totals = SessionTotals(now);
        track.DamageObserved = totals is not null;
        (track.In, track.Out) = totals ?? _totals;
        track.Ship = view.Ship?.Ship;
    }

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
        var damageIn = Math.Max(0, track.In - track.BaseIn);
        var damageOut = Math.Max(0, track.Out - track.BaseOut);
        var calls = CallsFor(track.Encounter);
        // A brush (a stray hit, a rat on the way past) is not worth a debrief
        if ((track.LastEvent - track.Start).TotalSeconds < 3 && damageIn + damageOut < 200 && calls.Count == 0) return;
        var system = _pilot.Now.Sde?.Systems.GetValueOrDefault(track.SystemId)?.Name;
        var id = $"{track.Encounter.CharacterId}-{track.SystemId}-{track.Start:yyyyMMddHHmmss}";
        var d = MarkLoss(DebriefBuilder.Build(id, track.Start, track.LastEvent, track.Ship, system, damageIn, damageOut,
            track.Samples, calls, left, how, leftAt) with
        {
            Encounter = track.Encounter, Pilot = track.Who?.Name, DamageObserved = track.DamageObserved
        });
        _debriefs.Put(d);
        ReconcileDebriefs();
        d = _debriefs.Find(d.Id) ?? d;
        track.Reaction = ReactionLearning.FromDebrief(d, track.Samples);
        track.Lost |= d.Lost;
        _bus.Raise(1, "debrief", DebriefBuilder.Text(d), DebriefBuilder.Spoken(d),
            facts: new AlertFacts("debrief.fight", null, track.SystemId == 0 ? null : track.SystemId, track.Ship, new
            {
                id = d.Id, summary = string.Join(" · ", new[] { d.Ship, d.System, d.Lost ? "Ship lost" : d.Ending }.OfType<string>()),
                seconds = Math.Round(d.Duration.TotalSeconds), damage_in = d.DamageIn, damage_out = d.DamageOut,
                lowest_pct = d.LowestPct, ending = d.Ending, calls = d.Calls.Count
            }, track.Encounter.CharacterId));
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
