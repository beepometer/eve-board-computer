using System.Text.Json;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

internal sealed record GateReport(string System, string Gate, int Jumps, string Side, string Kind,
    DateTime? At, string? Evidence = null);

/// <summary>
/// Live kills near the pilot (zKillboard R2Z2), and the threats they add up to before contact
/// (flight assistant phase B): probable gate camps and roaming gangs heading the pilot's way.
/// </summary>
public sealed class KillfeedFeature : IBoardFeature
{
    private readonly IKillFeed _feed;
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly ILogger _logger;
    private readonly ThreatField _threats;
    private readonly HashSet<long> _seenKillIds = [];
    private readonly Queue<(long Id, DateTime SeenAt)> _killReceipts = new();
    private long _killSequence;
    private int _killsSeen;
    private int _misses;
    private TimeSpan _backoff;
    internal sealed record FeedCoverage(DateTime From, DateTime Through);
    private volatile FeedCoverage? _coverage;
    internal FeedCoverage? Coverage => _coverage;
    private volatile FeedCoverage? _lastCoverage;

    internal sealed record CoverageStatus(string State, DateTime? From, DateTime? Through);

    internal CoverageStatus PhoneCoverage()
    {
        var config = _settings.Current;
        var coverage = _coverage;
        var state = !config.Enabled || !config.Killfeed ? "off"
            : _pilot.Now.Near.Count == 0 ? "unavailable"
            : coverage is not null && Now - coverage.Through <= TimeSpan.FromSeconds(45) ? "live" : "gap";
        return new(state, coverage?.From, _lastCoverage?.Through);
    }

    internal List<GateReport> GateReports(IEnumerable<RouteWatch.Leg> legs, SdeLite sde, DateTime now)
    {
        var camps = Threats.Camps(now);
        var kills = Threats.Recent(now.AddMinutes(-20));
        var reports = new List<GateReport>();
        foreach (var leg in legs)
        {
            var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
            var onRoute = camps.Where(c => c.SystemId == leg.System && c.Probability >= 0.5 && leg.Side(sde, c.GateId) is not null)
                .ToDictionary(c => c.GateId);
            foreach (var camp in onRoute.Values)
                reports.Add(new(system, sde.GateName(camp.GateId)!, leg.Jumps, leg.Side(sde, camp.GateId)!,
                    camp.Probability >= 0.7 ? "likely_camp" : "possible_camp", camp.LastKill, camp.Reasons));
            foreach (var group in kills.Where(k => k.SystemId == leg.System && k.GateId is { } gate
                && !onRoute.ContainsKey(gate) && leg.Side(sde, gate) is not null).GroupBy(k => k.GateId!.Value))
            {
                if (group.All(k => k.Pod)) continue;
                reports.Add(new(system, sde.GateName(group.Key)!, leg.Jumps, leg.Side(sde, group.Key)!, "gate_kill",
                    group.Max(k => k.Time)));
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
        HazardPriorStore? hazard = null, ReporterReliability? reporters = null)
    {
        _reporters = reporters;
        _time = time ?? TimeProvider.System;
        _threats = new ThreatField(hazard is null ? null : hazard.LogitShift);
        _feed = feed;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _logger = logger;
    }

    public string Name => "killfeed";

    public ThreatField Threats => _threats;

    /// <summary>Try to deliver a route warning for a camp.</summary>
    internal Func<ThreatField.Camp, long?, bool>? WarnRouteCamp { get; set; }
    /// <summary>Every kill read from the feed, before any filtering (the trust ledger takes its evidence here).</summary>
    public event Action<LiveKill>? KillSeen;

    /// <summary>Kills read from the feed since start.</summary>
    public int KillsSeen => Volatile.Read(ref _killsSeen);

    /// <summary>
    /// Follow zKillboard's live feed (R2Z2): one small file per kill, numbered in sequence. Be a
    /// polite client: wait 6 s when caught up (30 s while the pilot is offline), and when the
    /// service says "too many requests" or fails, back off (its Retry-After, else 1 minute doubling
    /// to 15), then resume from the same sequence.
    /// </summary>
    public async Task RunAsync(CancellationToken stop)
    {
        _misses = 0;
        _backoff = TimeSpan.Zero;
        while (!stop.IsCancellationRequested)
        {
            var wait = await StepAsync(stop);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, _time, stop);
        }
    }

    /// <summary>One look at the feed (at most one kill); returns how long to wait before the next look.</summary>
    internal async Task<TimeSpan> StepAsync(CancellationToken stop)
    {
        var config = _settings.Current;
        if (!config.Enabled || !config.Killfeed || _pilot.Now.Near.Count == 0)
        {
            _coverage = null;
            _killSequence = 0;
            _misses = 0;
            return TimeSpan.FromSeconds(10);
        }
        try
        {
            if (_killSequence == 0)
            {
                _killSequence = await _feed.LiveSequenceAsync(stop) + 1;
                _logger.LogInformation("Killfeed: following R2Z2 from sequence {Sequence}, {Systems} systems in range", _killSequence, _pilot.Now.Near.Count);
            }
            var online = _pilot.Now.Online;
            // A sequence can disappear after a long gap. Resync after ~3 minutes of 404s.
            // Try the head query again if it was throttled, keeping the current sequence meanwhile.
            if (_misses >= (online ? 30 : 6))
            {
                var next = await _feed.LiveSequenceAsync(stop) + 1;
                if (next != _killSequence) _coverage = null;
                _killSequence = next;
                _misses = 0;
            }

            LiveKill? kill;
            try { kill = await _feed.LiveKillAsync(_killSequence, stop); }
            catch (JsonException ex)
            {
                _coverage = null;
                _logger.LogWarning("Killfeed: unreadable entry {Sequence} ({Error}); skipping it", _killSequence, ex.Message);
                _killSequence++;
                return TimeSpan.Zero;
            }

            if (_backoff > TimeSpan.Zero)
            {
                _logger.LogInformation("Killfeed: zKillboard answers again");
                _backoff = TimeSpan.Zero;
            }
            if (kill is null)
            {
                _misses++;
                var now = Now;
                var from = _coverage is { } coverage && now - coverage.Through <= TimeSpan.FromSeconds(45) ? coverage.From : now;
                _lastCoverage = _coverage = new FeedCoverage(from, now);
                return TimeSpan.FromSeconds(online ? 6 : 30);
            }
            _misses = 0;
            _killSequence++;
            if (kill.Esi is null) _coverage = null;
            if (Interlocked.Increment(ref _killsSeen) % 100 == 0)
                _logger.LogInformation("Killfeed: {Count} kills processed (at {Sequence})", _killsSeen, _killSequence);
            ProcessKill(kill);
            return TimeSpan.Zero;
        }
        catch (ZkillBusyException busy) when (!stop.IsCancellationRequested)
        {
            _coverage = null;
            _backoff = busy.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra
                : _backoff == TimeSpan.Zero ? TimeSpan.FromMinutes(1) : TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, TimeSpan.FromMinutes(15).Ticks));
            _logger.LogWarning("Killfeed: zKillboard answered {Status}; pausing {Minutes:0.#} min", busy.Status, _backoff.TotalMinutes);
            return _backoff;
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _coverage = null;
            // Network or unreadable sequence response. Keep the current cursor.
            _backoff = _backoff == TimeSpan.Zero ? TimeSpan.FromMinutes(1) : TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, TimeSpan.FromMinutes(15).Ticks));
            _logger.LogWarning("Killfeed: {Error}; pausing {Minutes:0.#} min", ex.Message, _backoff.TotalMinutes);
            return _backoff;
        }
    }

    // ---- threats before contact (flight assistant phase B) ----

    /// <summary>Camps and gangs within 10 jumps, for the phone and voice.</summary>
    public object ThreatSnapshot()
    {
        var now = Now;
        var sde = _pilot.Now.Sde;
        string Sys(long id) => sde?.Systems.GetValueOrDefault(id)?.Name ?? id.ToString();
        var camps = _threats.Camps(now).Where(c => c.Probability >= 0.4 && _pilot.JumpsTo(c.SystemId) is <= 10)
            .Select(c => new
            {
                system = Sys(c.SystemId), gate = GateName(c.GateId), jumps = _pilot.JumpsTo(c.SystemId), probability = c.Probability,
                verdict = c.Probability >= 0.7 ? "avoid" : "scout or wait",
                kills = c.Kills, pods = c.Pods, pilots = c.Pilots, smartbombs = c.Smartbombs, ships = c.Ships,
                minutes_ago = Math.Round((now - c.LastKill).TotalMinutes), last_seen = c.LastKill, why = c.Reasons
            }).ToList();
        var gangs = _threats.Gangs(now).Where(g => g.Pilots >= 2)
            .Select(g => (g, ap: ThreatField.Approach(g, _pilot.JumpsTo, now)))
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
        var camps = _threats.Camps(now).Where(c => c.Probability >= 0.7 && _pilot.JumpsTo(c.SystemId) is <= 5).ToList();
        var gangs = _threats.Gangs(now).Where(g => g.Pilots >= 2).Select(g => (g, ap: ThreatField.Approach(g, _pilot.JumpsTo, now)))
            .Where(x => x.ap is { Jumps: <= 5 }).OrderBy(x => x.ap!.Value.Jumps).ToList();
        if (camps.Count == 0 && gangs.Count == 0) return "No camps or gangs within five jumps.";
        var parts = new List<string>();
        if (camps.FirstOrDefault() is { } c)
            parts.Add($"Camp on {GateName(c.GateId)} in {_pilot.Now.Sde?.Systems.GetValueOrDefault(c.SystemId)?.Name}, {_pilot.JumpsTo(c.SystemId)} jumps");
        if (gangs.FirstOrDefault() is { } g)
            parts.Add($"{g.g.Pilots} man gang {g.ap!.Value.Jumps} jumps out{(g.ap.Value.Closing ? ", closing" : "")}");
        return string.Join(". ", parts) + ".";
    }

    /// <summary>"the Amamake gate" from a stargate's ID.</summary>
    public string GateName(long gateId) => _pilot.Now.Sde?.GateName(gateId) ?? "a stargate";

    private void TrackThreats(PilotFix fix, LiveKill kill, LiveKillEsi esi, int jumps, bool speak)
    {
        if (fix.Sde is not { } sde || kill.Zkb?.Npc == true) return;
        long Group(long? type) => type is { } t && sde.Types.TryGetValue(t, out var ty) ? ty.GroupId : 0;
        var victimGroup = Group(esi.Victim?.ShipTypeId);
        var attackers = esi.Attackers.Select(a => new ThreatField.Attacker(a.CharacterId, a.CorporationId, a.AllianceId,
            a.ShipTypeId is null ? null : Group(a.ShipTypeId), a.ShipTypeId is { } st ? sde.Types.GetValueOrDefault(st)?.Name : null,
            Group(a.WeaponTypeId) == 72)).ToList();
        var gate = kill.Zkb?.LocationId is >= 50_000_000 and < 60_000_000 ? kill.Zkb.LocationId : null;
        var sighting = new ThreatField.Kill(esi.KillmailTime, esi.SolarSystemId, gate, victimGroup,
            sde.Types.GetValueOrDefault(esi.Victim?.ShipTypeId ?? 0)?.Name ?? "ship", victimGroup == ThreatField.CapsuleGroup, attackers);
        _threats.Add(sighting);
        var now = Now;
        var system = sde.Systems.GetValueOrDefault(esi.SolarSystemId)?.Name ?? "?";
        if (!speak) return;

        // A camp in or next to the pilot's system
        if (gate is { } g && _threats.Camps(now).FirstOrDefault(c => c.SystemId == esi.SolarSystemId && c.GateId == g) is { Probability: >= 0.7 } camp
            && WarnRouteCamp?.Invoke(camp, fix.Who?.CharacterId) != true && jumps <= 2)
        {
            var where = $"on {GateName(g)} in {system}";
            _alerts.Raise(jumps == 0 ? 2 : 1, "intel",
                $"Probable gate camp {where} ({camp.Probability:P0}): {camp.Kills} kills{(camp.Pods > 0 ? $" and {camp.Pods} pods" : "")} by {camp.Pilots} pilots{(camp.Ships.Count > 0 ? $" in {string.Join(", ", camp.Ships)}" : "")}; {camp.Reasons}.",
                $"Probable camp {where}. {camp.Kills} kills, {(camp.Smartbombs ? "smartbombs" : $"{camp.Pilots} pilots")}.",
                key: $"camp:{g}", cooldown: TimeSpan.FromMinutes(20),
                facts: new AlertFacts("threat.camp", camp.Probability, esi.SolarSystemId, GateName(g),
                    new { gate_id = g, jumps, kills = camp.Kills, pods = camp.Pods, pilots = camp.Pilots, last_kill = camp.LastKill, smartbombs = camp.Smartbombs }, fix.Who?.CharacterId));
        }

        // Gangs on this kill heading the pilot's way
        foreach (var gang in _threats.Gangs(now).Where(g => ReferenceEquals(g.LastKill, sighting) && g.Pilots >= 2))
        {
            if (ThreatField.Approach(gang, _pilot.JumpsTo, now) is not { } ap || ap.Jumps > 4 || (!ap.Closing && ap.Jumps > 2) || ap.Jumps == 0) continue;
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

    private bool Fresh(LiveKillEsi esi) => Now - esi.KillmailTime.ToUniversalTime() < TimeSpan.FromMinutes(10);

    private bool FirstReceipt(long id, DateTime now)
    {
        lock (_seenKillIds)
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
    }

    /// <summary>One kill from the feed: threats within 10 jumps, an alert when it is near and fresh.</summary>
    internal void ProcessKill(LiveKill kill)
    {
        if (kill.Esi is not { } wideEsi || !FirstReceipt(kill.KillmailId, Now)) return;
        KillSeen?.Invoke(kill);
        var fix = _pilot.Now;
        if (fix.Sde is not { } sde) return;
        // A player kill confirms the intel reports on its system
        if (kill.Zkb?.Npc != true)
            _reporters?.Kill(wideEsi.SolarSystemId, wideEsi.KillmailTime.ToUniversalTime(), Now);
        if (_pilot.JumpsTo(wideEsi.SolarSystemId) is { } far && far <= 10)
            TrackThreats(fix, kill, wideEsi, far, speak: fix.Online && Fresh(wideEsi));
        // Offline: keep the picture for the phone, but don't talk about kills the pilot can't act on;
        // nor about old kills (zKillboard sometimes receives killmails hours late)
        if (!fix.Online || kill.Esi is not { } esi || !Fresh(esi) || !fix.Near.TryGetValue(esi.SolarSystemId, out var jumps))
            return;
        if (kill.Zkb?.Npc == true)
            return;
        if (fix.Who is { } who && esi.Victim?.CharacterId == who.CharacterId)
            return; // The trust feature reports the pilot's own losses.
        var system = sde.Systems.GetValueOrDefault(esi.SolarSystemId)?.Name ?? esi.SolarSystemId.ToString();
        var victim = esi.Victim is { } v ? sde.Types.GetValueOrDefault(v.ShipTypeId)?.Name ?? "ship" : "ship";
        var attackers = esi.Attackers.Count;
        var mainShip = esi.Attackers.Select(a => a.ShipTypeId ?? 0).Where(t => t > 0).GroupBy(t => t)
            .OrderByDescending(g => g.Count()).Select(g => sde.Types.GetValueOrDefault(g.Key)?.Name).FirstOrDefault();
        var onGate = kill.Zkb?.LocationId is >= 50_000_000 and < 60_000_000;
        var value = kill.Zkb?.TotalValue ?? 0;
        var where = jumps == 0 ? "in your system" : $"{jumps} {(jumps == 1 ? "jump" : "jumps")} out";
        var text = $"Kill {where} in {system}: {victim} ({value / 1e6:0.#}M ISK) by {attackers} {(attackers == 1 ? "pilot" : "pilots")}"
                   + (mainShip is null ? "" : $" in {mainShip}") + (onGate ? ", on a stargate" : "") + ".";
        var priority = jumps == 0 ? 2 : jumps <= 2 ? 1 : 0;
        var speech = $"{(onGate ? "Gate kill" : "Kill")} {where}, {system}. {victim}, {attackers} attackers.";
        // One spoken alert per system per 3 minutes; the rest are logged
        _alerts.Raise(priority, "kill", text, speech, key: $"kill:{esi.SolarSystemId}", cooldown: TimeSpan.FromMinutes(3),
            url: $"https://zkillboard.com/kill/{kill.KillmailId}/",
            facts: new AlertFacts("killfeed.kill", null, esi.SolarSystemId, victim,
                new { killmail_id = kill.KillmailId, jumps, value_isk = Math.Round(value), attackers, main_ship = mainShip, on_gate = onGate }, fix.Who?.CharacterId));
    }
}
