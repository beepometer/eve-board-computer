using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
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
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly ILogger _logger;
    private readonly ThreatField _threats;
    private readonly object _receiptsGate = new();
    private int _killsSeen;

    internal List<GateReport> GateReports(IEnumerable<RouteWatch.Leg> legs, SdeLite sde, DateTime now)
    {
        var camps = RouteCamps(legs, sde, now);
        var reports = new List<GateReport>();
        foreach (var leg in legs)
        {
            foreach (var camp in camps.Where(c => c.Evidence.SystemId == leg.System && leg.Side(sde, c.Evidence.GateId) is not null))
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
        HazardPriorStore? hazard = null, ReporterReliability? reporters = null, ComputerOptions? options = null,
        IEveKillFeed? eveKill = null, IKillHistory? history = null,
        IEveKillStream? eveKillStream = null, IKillmailStream? killmailStream = null, IEveCynoCamps? eveCyno = null)
    {
        _reporters = reporters;
        _time = time ?? TimeProvider.System;
        _threats = new ThreatField(hazard is null ? null : hazard.LogitShift);
        _feed = feed;
        _eveKill = eveKill;
        _eveKillStream = eveKillStream;
        _killmailStream = killmailStream;
        _eveCyno = eveCyno;
        _history = history;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _logger = logger;
        _checkpointPath = options is null ? null : Path.Combine(options.Folder, CheckpointFile);
    }

    public string Name => "killfeed";

    public ThreatField Threats => _threats;

    /// <summary>Try to deliver a route warning for a camp.</summary>
    internal Func<long, long, long?, bool>? WarnRouteCamp { get; set; }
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
        var camps = LocalCamps(now).Where(camp => camp.IsCamp && Jumps(camp.Evidence.SystemId) is <= 10)
            .Select(camp =>
            {
                var c = camp.Evidence;
                return new
                {
                    system = Sys(c.SystemId), gate = sde?.GateName(c.GateId) ?? "a stargate", jumps = Jumps(c.SystemId), probability = c.Probability,
                    verdict = camp.Actionable ? "avoid" : "scout or wait",
                    interceptions = c.Interceptions, kills = c.Kills, pods = c.Pods, pilots = c.Pilots, smartbombs = c.Smartbombs, ships = c.Ships,
                    minutes_ago = Math.Round((now - c.LastKill).TotalMinutes), last_seen = c.LastKill, observed = c.Received, why = c.Reasons,
                    elsewhere = c.Elsewhere is { } id ? Sys(id) : null, elsewhere_at = c.ElsewhereAt
                };
            }).ToList();
        var gangs = _threats.Gangs(now).Where(g => g.Pilots >= 2)
            .Select(g => (g, ap: ThreatField.Approach(g, Jumps)))
            .Where(x => x.ap is { Jumps: <= 10 })
            .OrderBy(x => x.ap!.Value.Jumps)
            .Select(x => new
            {
                pilots = x.g.Pilots, ships = x.g.Ships, last_system = Sys(x.g.LastSystem), jumps = x.ap!.Value.Jumps, probability = x.g.Probability,
                closing = x.ap.Value.Closing, travel_min = Math.Round(x.ap.Value.Travel.TotalMinutes, 1),
                last_sighting_pilots = x.g.LastPilots.Count,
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
        var camp = LocalCamps(now).FirstOrDefault(c => c.Actionable && Jumps(c.Evidence.SystemId) is <= 5)?.Evidence;
        var gangs = _threats.Gangs(now).Where(g => g.Pilots >= 2).Select(g => (g, ap: ThreatField.Approach(g, Jumps)))
            .Where(x => x.ap is { Jumps: <= 5 }).OrderBy(x => x.ap!.Value.Jumps).ToList();
        if (camp is null && gangs.Count == 0) return "No camps or gangs within five jumps.";
        var parts = new List<string>();
        if (camp is { } c)
            parts.Add($"Camp on {fix.Sde?.GateName(c.GateId)} in {fix.Sde?.Systems.GetValueOrDefault(c.SystemId)?.Name}, {Jumps(c.SystemId)} jumps");
        if (gangs.FirstOrDefault() is { } g)
            parts.Add($"Gang last seen {g.ap!.Value.Jumps} {(g.ap.Value.Jumps == 1 ? "jump" : "jumps")} out");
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
        WarnCamp(fix, sighting, sde, jumps.Value, now);

        // At three or four jumps, require a closer sighting before alerting.
        foreach (var gang in _threats.Gangs(now).Where(g => g.LastKill.KillmailId == sighting.KillmailId && g.Pilots >= 2))
        {
            if (ThreatField.Approach(gang, id => JumpsTo(fix, id)) is not { } ap || ap.Jumps > 4 || (!ap.Closing && ap.Jumps > 2) || ap.Jumps == 0) continue;
            var ships = gang.Ships.Count > 0 ? $" ({string.Join(", ", gang.Ships.Take(3))})" : "";
            var latestPilots = gang.LastPilots.Count;
            var group = latestPilots > 1 ? $"{latestPilots}-pilot gang" : "Gang activity";
            var distance = $"{ap.Jumps} {(ap.Jumps == 1 ? "jump" : "jumps")} out";
            var travel = ap.Travel.TotalMinutes < 1 ? "Under a minute" : $"About {Math.Ceiling(ap.Travel.TotalMinutes):0} minutes";
            travel += " of travel.";
            _alerts.Raise(ap.Jumps <= 2 ? 2 : 1, "intel",
                $"{group}{ships} seen in {system}, {distance}. {travel}",
                $"{group} seen {distance}. {travel}",
                key: $"gang:{gang.Key}:{gang.FirstPilot}:{ap.Jumps}", cooldown: TimeSpan.FromMinutes(10),
                facts: new AlertFacts("threat.gang", gang.Probability, esi.SolarSystemId, gang.Key,
                    new { pilots = latestPilots, jumps = ap.Jumps, closing = ap.Closing, travel_min = Math.Round(ap.Travel.TotalMinutes, 1), alliance_id = gang.AllianceId, corporation_id = gang.CorporationId, attacker_ids = gang.LastPilots }, fix.Who?.CharacterId));
        }
    }

    private void WarnCamp(PilotFix fix, ThreatField.Kill sighting, SdeLite sde, int jumps, DateTime now)
    {
        if (sighting.GateId is not long gate || WarnRouteCamp?.Invoke(sighting.SystemId, gate, fix.Who?.CharacterId) == true || jumps > 2
            || RouteCamps([new(0, null, sighting.SystemId, sde.GateDestinations.GetValueOrDefault(gate))], sde, now)
                .Where(camp => camp.Evidence.GateId == gate)
                .FirstOrDefault() is not { IsCamp: true } assessment) return;
        var camp = assessment.Evidence;
        var likely = assessment.Actionable;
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

    internal void ProcessKill(LiveKill kill, bool notify = true, ArrivalSource source = ArrivalSource.Unknown)
    {
        lock (_receiptsGate)
        {
            var observed = Now;
            if (!Valid(kill)) return;
            if (!FirstReceipt(kill.KillmailId, observed, source))
            {
                var fix = _pilot.Now;
                if (fix.Sde is { } sde && _threats.Enrich(kill.KillmailId, GateReport.GateId(sde, kill),
                    kill.Zkb?.Ganked == true, observed) is { } updated && notify && fix.Online
                    && Fresh(kill.Esi!) && JumpsTo(fix, updated.SystemId) is int jumps && jumps <= 10)
                    WarnCamp(fix, updated, sde, jumps, observed);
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
        var fix = _pilot.Now;
        KillSeen?.Invoke(kill);
        if (fix.Sde is not { } sde) return;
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
            url: kill.Url,
            facts: new AlertFacts("killfeed.kill", null, esi.SolarSystemId, victim,
                new { killmail_id = kill.KillmailId, jumps, value_isk = value is { } amount ? Math.Round(amount) : (double?)null, attackers, main_ship = mainShip, on_gate = onGate }, fix.Who?.CharacterId));
    }
}
