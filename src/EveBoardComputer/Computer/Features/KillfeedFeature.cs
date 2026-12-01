using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Live kills near the pilot, and the threats they add up to before contact
/// (flight assistant phase B): probable gate camps and roaming gangs heading the pilot's way.
/// </summary>
public sealed partial class KillfeedFeature : IBoardFeature
{
    private readonly IKillFeed _feed;
    private readonly IEveKillFeed? _eveKill;
    private readonly IKillHistory? _history;
    private readonly AbyssHistory? _abyss;
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly ILogger _logger;
    private readonly ThreatField _threats;
    private readonly object _receiptsGate = new();
    private readonly HashSet<long> _seenKillIds = [];
    private readonly Queue<(long Id, DateTime SeenAt)> _killReceipts = new();
    private int _killsSeen;

    internal List<GateReport> GateReports(IEnumerable<RouteWatch.Leg> legs, SdeLite sde, DateTime now)
    {
        var camps = Threats.Camps(now);
        var reports = new List<GateReport>();
        foreach (var leg in legs)
        {
            foreach (var camp in camps.Where(c => c.SystemId == leg.System && leg.Side(sde, c.GateId) is not null
                && (c.Interceptions >= 2 || (c.Kills > 0 || c.Probability >= 0.5) && now - c.LastKill < TimeSpan.FromMinutes(20))))
            {
                reports.Add(GateReport.FromCamp(camp, leg, sde));
            }
        }
        return reports.OrderByDescending(r => r.Kind == "likely_camp").ThenBy(r => r.Jumps).ThenByDescending(r => r.At).ToList();
    }

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <param name="hazard">The hour-of-week hazard prior for camps and gangs (none: no prior).</param>
    private readonly ReporterReliability? _reporters;

    /// <param name="reporters">Intel reporters whose open reports a kill confirms.</param>
    public KillfeedFeature(IKillFeed feed, SettingsStore settings, AlertBus alerts, IPilotContext pilot, ILogger<KillfeedFeature> logger, TimeProvider? time = null,
        HazardPriorStore? hazard = null, ReporterReliability? reporters = null, ComputerOptions? options = null, IEveKillFeed? eveKill = null, IKillHistory? history = null, AbyssHistory? abyss = null)
    {
        _reporters = reporters;
        _time = time ?? TimeProvider.System;
        _threats = new ThreatField(hazard is null ? null : hazard.LogitShift);
        _feed = feed;
        _eveKill = eveKill;
        _history = history;
        _abyss = abyss;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _logger = logger;
        _checkpointPath = options is null ? null : Path.Combine(options.Folder, CheckpointFile);
    }

    public string Name => "killfeed";

    public ThreatField Threats => _threats;

    /// <summary>Try to deliver a route warning for a camp.</summary>
    internal Func<ThreatField.Camp, long?, bool>? WarnRouteCamp { get; set; }
    /// <summary>Every kill read from the feed, before any filtering (the trust ledger takes its evidence here).</summary>
    public event Action<LiveKill>? KillSeen;

    /// <summary>Kills read from the feed since start.</summary>
    public int KillsSeen => Volatile.Read(ref _killsSeen);

    // ---- threats before contact (flight assistant phase B) ----

    /// <summary>Camps and gangs within 10 jumps, for the phone and voice.</summary>
    public object ThreatSnapshot()
    {
        var now = Now;
        var fix = _pilot.Now;
        var sde = fix.Sde;
        int? Jumps(long id) => JumpsTo(fix, id);
        string Sys(long id) => sde?.Systems.GetValueOrDefault(id)?.Name ?? id.ToString();
        var camps = _threats.Camps(now).Where(c => c.Probability >= 0.4 && Jumps(c.SystemId) is <= 10)
            .Select(c => new
            {
                system = Sys(c.SystemId), gate = sde?.GateName(c.GateId) ?? "a stargate", jumps = Jumps(c.SystemId), probability = c.Probability,
                verdict = c.Probability >= 0.7 ? "avoid" : "scout or wait",
                interceptions = c.Interceptions, kills = c.Kills, pods = c.Pods, pilots = c.Pilots, smartbombs = c.Smartbombs, ships = c.Ships,
                minutes_ago = Math.Round((now - c.LastKill).TotalMinutes), last_seen = c.LastKill, observed = c.Received, why = c.Reasons,
                elsewhere = c.Elsewhere is { } id ? Sys(id) : null, elsewhere_at = c.ElsewhereAt
            }).ToList();
        var gangs = _threats.Gangs(now).Where(g => g.Pilots >= 2)
            .Select(g => (g, ap: ThreatField.Approach(g, Jumps, now)))
            .Where(x => x.ap is { Jumps: <= 10 })
            .OrderBy(x => x.ap!.Value.Jumps)
            .Select(x => new
            {
                pilots = x.g.Pilots, ships = x.g.Ships, last_system = Sys(x.g.LastSystem), jumps = x.ap!.Value.Jumps, probability = x.g.Probability,
                closing = x.ap.Value.Closing, earliest_arrival_min = Math.Round(x.ap.Value.Earliest.TotalMinutes, 1),
                trail = x.g.Trail.Select(t => Sys(t.System)).ToList(), minutes_ago = Math.Round((now - x.g.LastSeen).TotalMinutes), last_seen = x.g.LastSeen
            }).Take(10).ToList();
        return new { kills_tracked = _threats.Count, camps, gangs };
    }

    /// <summary>One spoken line for "threats".</summary>
    public string ThreatSpoken()
    {
        var now = Now;
        var fix = _pilot.Now;
        int? Jumps(long id) => JumpsTo(fix, id);
        var camps = _threats.Camps(now).Where(c => c.Probability >= 0.7 && Jumps(c.SystemId) is <= 5).ToList();
        var gangs = _threats.Gangs(now).Where(g => g.Pilots >= 2).Select(g => (g, ap: ThreatField.Approach(g, Jumps, now)))
            .Where(x => x.ap is { Jumps: <= 5 }).OrderBy(x => x.ap!.Value.Jumps).ToList();
        if (camps.Count == 0 && gangs.Count == 0) return "No camps or gangs within five jumps.";
        var parts = new List<string>();
        if (camps.FirstOrDefault() is { } c)
            parts.Add($"Camp on {fix.Sde?.GateName(c.GateId)} in {fix.Sde?.Systems.GetValueOrDefault(c.SystemId)?.Name}, {Jumps(c.SystemId)} jumps");
        if (gangs.FirstOrDefault() is { } g)
            parts.Add($"{g.g.Pilots} man gang {g.ap!.Value.Jumps} jumps out{(g.ap.Value.Closing ? ", closing" : "")}");
        return string.Join(". ", parts) + ".";
    }

    /// <summary>"the Amamake gate" from a stargate's ID.</summary>
    public string GateName(long gateId) => _pilot.Now.Sde?.GateName(gateId) ?? "a stargate";

    private int? JumpsTo(PilotFix fix, long system) => _pilot is PilotTracker tracker
        ? tracker.JumpsTo(fix, system) : _pilot.JumpsTo(system);

    private void TrackThreats(PilotFix fix, LiveKill kill, LiveKillEsi esi, int? jumps, DateTime observed, bool notify)
    {
        var now = Now;
        if (fix.Sde is not { } sde || esi.KillmailTime > now || now - esi.KillmailTime > ThreatField.Memory) return;
        var sighting = GateReport.Sighting(sde, kill.KillmailId, esi.KillmailTime, esi.SolarSystemId,
            GateReport.GateId(sde, kill), esi.Victim, GateReport.Attackers(sde, esi.Attackers), kill.Zkb, observed);
        _threats.Add(sighting);
        if (!notify || jumps is not <= 10 || !fix.Online || !Fresh(esi)) return;
        var system = sde.Systems.GetValueOrDefault(esi.SolarSystemId)?.Name ?? "?";
        WarnCamp(fix, sighting, jumps.Value);

        // Gangs on this kill heading the pilot's way
        foreach (var gang in _threats.Gangs(now).Where(g => g.LastKill.KillmailId == sighting.KillmailId && g.Pilots >= 2))
        {
            if (ThreatField.Approach(gang, id => JumpsTo(fix, id), now) is not { } ap || ap.Jumps > 4 || (!ap.Closing && ap.Jumps > 2) || ap.Jumps == 0) continue;
            var ships = gang.Ships.Count > 0 ? string.Join(", ", gang.Ships.Take(3)) : "unknown ships";
            var eta = ap.Earliest.TotalMinutes < 1 ? "under a minute" : $"about {Math.Ceiling(ap.Earliest.TotalMinutes):0} minutes";
            _alerts.Raise(ap.Jumps <= 2 ? 2 : 1, "intel",
                $"{gang.Pilots}-pilot gang ({ships}) killed in {system}, {ap.Jumps} jumps from you{(ap.Closing ? ", moving your way" : "")}. Earliest arrival {eta}.",
                $"{gang.Pilots} man gang, {ap.Jumps} jumps out{(ap.Closing ? ", heading your way" : "")}. Earliest arrival {eta}.",
                key: $"gang:{gang.Key}:{gang.FirstPilot}:{ap.Jumps}", cooldown: TimeSpan.FromMinutes(10),
                facts: new AlertFacts("threat.gang", gang.Probability, esi.SolarSystemId, gang.Key,
                    new { pilots = gang.Pilots, jumps = ap.Jumps, closing = ap.Closing, earliest_arrival_min = Math.Round(ap.Earliest.TotalMinutes, 1), alliance_id = gang.AllianceId, corporation_id = gang.CorporationId, attacker_ids = gang.LastPilots }, fix.Who?.CharacterId));
        }
    }

    private void WarnCamp(PilotFix fix, ThreatField.Kill sighting, int jumps)
    {
        if (sighting.GateId is not long gate || _threats.Camps(Now).FirstOrDefault(c => c.GateId == gate)
            is not { Probability: >= 0.5 } camp) return;
        if (WarnRouteCamp?.Invoke(camp, fix.Who?.CharacterId) == true || jumps > 2) return;
        var likely = camp.Probability >= 0.7;
        var verdict = likely ? "Likely camp" : "Possible camp";
        var where = $"on {GateName(gate)} in {fix.Sde?.Systems.GetValueOrDefault(camp.SystemId)?.Name}";
        var evidence = camp.Interceptions switch
        {
            0 => $"{camp.ObservedKills} observed kills",
            1 => "One pilot intercepted",
            _ => $"{camp.Interceptions} pilots intercepted"
        };
        _alerts.Raise(likely && jumps == 0 ? 2 : 1, "intel", $"{verdict} {where} · {camp.Reasons}",
            $"{verdict} {where}. {evidence}.",
            key: $"camp:{gate}:{likely}", cooldown: TimeSpan.FromMinutes(20),
            facts: new AlertFacts(likely ? "threat.camp" : "threat.possible_camp", camp.Probability, camp.SystemId, GateName(gate),
                new { gate_id = gate, jumps, interceptions = camp.Interceptions, kills = camp.Kills, pods = camp.Pods,
                    pilots = camp.Pilots, last_kill = camp.LastKill, smartbombs = camp.Smartbombs }, fix.Who?.CharacterId));
    }

    private bool Fresh(LiveKillEsi esi) => Now - esi.KillmailTime.ToUniversalTime() < TimeSpan.FromMinutes(10);

    private bool FirstReceipt(long id, DateTime now)
    {
        while (_killReceipts.TryPeek(out var old) && now - old.SeenAt > ThreatField.Memory)
        {
            _killReceipts.Dequeue();
            _seenKillIds.Remove(old.Id);
        }
        if (!_seenKillIds.Add(id)) return false;
        _killReceipts.Enqueue((id, now));
        return true;
    }

    internal void ProcessKill(LiveKill kill, bool notify = true)
    {
        lock (_receiptsGate)
        {
            var observed = Now;
            if (!Valid(kill)) return;
            if (!FirstReceipt(kill.KillmailId, observed))
            {
                var fix = _pilot.Now;
                if (fix.Sde is { } sde && _threats.Enrich(kill.KillmailId, GateReport.GateId(sde, kill),
                    kill.Zkb?.Ganked == true, observed) is { } updated && notify && fix.Online
                    && Fresh(kill.Esi!) && JumpsTo(fix, updated.SystemId) is int jumps && jumps <= 10)
                    WarnCamp(fix, updated, jumps);
                return;
            }
            PublishKill(kill, kill.Esi!, observed, notify);
            Interlocked.Increment(ref _killsSeen);
        }
    }

    private static bool Valid(LiveKill? kill) => kill is
        { KillmailId: > 0, Esi: { SolarSystemId: > 0, Attackers: not null } esi } && esi.KillmailTime != default && esi.Attackers.All(attacker => attacker is not null);

    private void PublishKill(LiveKill kill, LiveKillEsi esi, DateTime observed, bool notify)
    {
        KillSeen?.Invoke(kill);
        var fix = _pilot.Now;
        if (fix.Sde is not { } sde) return;
        try { _abyss?.ObserveKill(kill, sde, fix.Who?.CharacterId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _logger.LogWarning(ex, "Abyss kill evidence could not be saved"); }
        // A player kill confirms the intel reports on its system
        if (ZkillAttacker.NpcOnly(esi.Attackers, kill.Zkb)) return;
        _reporters?.Kill(esi.SolarSystemId, esi.KillmailTime.ToUniversalTime(), Now);
        // Follow both the gates and campers' later sightings, including kills outside the alert radius.
        TrackThreats(fix, kill, esi, JumpsTo(fix, esi.SolarSystemId), observed, notify);
        // Offline: keep the picture for the phone, but don't talk about kills the pilot can't act on;
        // nor about old kills (zKillboard sometimes receives killmails hours late)
        if (!notify || !fix.Online || !Fresh(esi) || !fix.Near.TryGetValue(esi.SolarSystemId, out var jumps))
            return;
        if (fix.Who is { } who && esi.Victim?.CharacterId == who.CharacterId)
            return; // The trust feature reports the pilot's own losses.
        var system = sde.Systems.GetValueOrDefault(esi.SolarSystemId)?.Name ?? esi.SolarSystemId.ToString();
        var victim = esi.Victim is { } v ? sde.Types.GetValueOrDefault(v.ShipTypeId)?.Name ?? "ship" : "ship";
        var attackers = esi.Attackers.Count;
        var mainShip = esi.Attackers.Select(a => a.ShipTypeId ?? 0).Where(t => t > 0).GroupBy(t => t)
            .OrderByDescending(g => g.Count()).Select(g => sde.Types.GetValueOrDefault(g.Key)?.Name).FirstOrDefault();
        var onGate = GateReport.GateId(sde, kill) is not null;
        var value = kill.Zkb?.TotalValue;
        var where = jumps == 0 ? "in your system" : $"{jumps} {(jumps == 1 ? "jump" : "jumps")} out";
        var text = $"Kill {where} in {system}: {victim}{(value is { } isk ? $" ({isk / 1e6:0.#}M ISK)" : "")} by {attackers} {(attackers == 1 ? "pilot" : "pilots")}"
                   + (mainShip is null ? "" : $" in {mainShip}") + (onGate ? ", on a stargate" : "") + ".";
        var priority = jumps == 0 ? 2 : jumps <= 2 ? 1 : 0;
        var speech = $"{(onGate ? "Gate kill" : "Kill")} {where}, {system}. {victim}, {attackers} attackers.";
        // One spoken alert per system per 3 minutes; the rest are logged
        _alerts.Raise(priority, "kill", text, speech, key: $"kill:{esi.SolarSystemId}", cooldown: TimeSpan.FromMinutes(3),
            url: kill.FromEveKill ? $"https://eve-kill.com/kill/{kill.KillmailId}" : $"https://zkillboard.com/kill/{kill.KillmailId}/",
            facts: new AlertFacts("killfeed.kill", null, esi.SolarSystemId, victim,
                new { killmail_id = kill.KillmailId, jumps, value_isk = value is { } amount ? Math.Round(amount) : (double?)null, attackers, main_ship = mainShip, on_gate = onGate }, fix.Who?.CharacterId));
    }
}
