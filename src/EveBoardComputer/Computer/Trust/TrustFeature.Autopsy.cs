namespace EveBoardComputer.Computer;

/// <summary>Loss autopsy: when the pilot's ship dies (killfeed or ESI killmails), the timeline and a counterfactual.</summary>
public sealed partial class TrustFeature
{
    public const string AutopsiesFile = "autopsies.jsonl";

    private JsonLineStore<Autopsy>? _autopsies;

    /// <summary>Loss autopsies (autopsies.jsonl).</summary>
    public JsonLineStore<Autopsy> Autopsies => _autopsies ??= new JsonLineStore<Autopsy>(_folder, AutopsiesFile, a => a.Id, keep: 50);

    /// <summary>A loss seen while its fight was still running: the debrief marks it when the fight ends.</summary>
    private volatile Tuple<DateTime, string>? _lossMark;

    private static bool Around(DateTime loss, DateTime start, DateTime end)
        => loss >= start - TimeSpan.FromSeconds(30) && loss <= end + TimeSpan.FromMinutes(2);

    partial void OnEvidence(Evidence e)
    {
        if (e is not Evidence.Kill { PilotVictim: true, Pod: false } loss) return;
        var id = loss.KillmailId.ToString();
        lock (_autopsyLock)
        {
            if (Autopsies.Find(id) is not null) return;
            var running = _track;
            var track = running is not null && Around(loss.Time, running.Start, running.LastEvent) ? running
                : _lastFight is { } last && Around(loss.Time, last.Start, last.LastEvent) ? last : null;
            List<FightSample> samples;
            if (track is null) samples = [];
            else lock (track.Samples) samples = track.Samples.ToList();
            var alerts = _bus.Recent(AlertJournal.Keep, loss.Time - AutopsyBuilder.Lookback - TimeSpan.FromSeconds(10));
            var debrief = Debriefs.All().LastOrDefault(d => Around(loss.Time, d.Start, d.End));
            var system = _pilot.Now.Sde?.Systems.GetValueOrDefault(loss.SystemId)?.Name;
            var autopsy = AutopsyBuilder.Build(loss, system, samples, alerts, debrief?.Id);
            Autopsies.Put(autopsy);
            if (debrief is not null) Debriefs.Put(debrief with { Lost = true, AutopsyId = autopsy.Id });
            else if (track is not null) _lossMark = Tuple.Create(loss.Time, autopsy.Id);
            _bus.Raise(1, "debrief", $"Loss autopsy: {autopsy.Ship ?? "ship"} lost{(system is null ? "" : $" in {system}")}. {string.Join(" ", autopsy.Verdict)} {autopsy.Counterfactual}".Trim(),
                "Ship lost. The autopsy is on the phone.", url: loss.KillmailId > 0 ? $"https://zkillboard.com/kill/{loss.KillmailId}/" : null,
                facts: new AlertFacts("autopsy.loss", null, loss.SystemId, autopsy.Ship, new
                {
                    killmail_id = loss.KillmailId, point_of_no_return = autopsy.PointOfNoReturn, debrief = debrief?.Id, fight_recorded = samples.Count > 0
                }));
        }
    }

    private readonly object _autopsyLock = new();

    /// <summary>The debrief of a fight that ended after its loss was seen.</summary>
    private Debrief MarkLoss(Debrief d)
    {
        if (_lossMark is not { } mark || !Around(mark.Item1, d.Start, d.End)) return d;
        _lossMark = null;
        if (Autopsies.Find(mark.Item2) is { } a) Autopsies.Put(a with { DebriefId = d.Id });
        return d with { Lost = true, AutopsyId = mark.Item2 };
    }

    private partial object AutopsiesSnapshot(int count) => Autopsies.All().TakeLast(count).Reverse().Select(a => new
    {
        id = a.Id, at = a.At, ship = a.Ship, system = a.System, attackers = a.Attackers, verdict = a.Verdict, counterfactual = a.Counterfactual,
        point_of_no_return = a.PointOfNoReturn, timeline = a.Timeline.Select(e => new { t = e.At.ToString("HH:mm:ss"), text = e.Text }).ToList(),
        note = a.Note, debrief = a.DebriefId, zkillboard = long.TryParse(a.Id, out var k) && k > 0 ? $"https://zkillboard.com/kill/{k}/" : null
    }).ToList();
}
