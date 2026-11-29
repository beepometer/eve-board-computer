using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;


namespace EveBoardComputer.Computer;

/// <summary>Board computer: live kills near the pilot (zKillboard R2Z2).</summary>
public sealed partial class BoardComputer
{
    // ---- killfeed ----

    /// <summary>
    /// Follow zKillboard's live feed (R2Z2): one small file per kill, numbered in sequence. Be a
    /// polite client: wait 6 s when caught up (30 s while the pilot is offline), and when the
    /// service says "too many requests" or fails, back off (its Retry-After, else 1 minute doubling
    /// to 15) without skipping ahead, then rejoin at the live head.
    /// </summary>
    private async Task KillfeedLoop(CancellationToken stop)
    {
        var misses = 0;
        var backoff = TimeSpan.Zero;
        while (!stop.IsCancellationRequested)
        {
            if (!_config.Enabled || !_config.Killfeed || _near.Count == 0)
            {
                _killSequence = 0;
                await Task.Delay(TimeSpan.FromSeconds(10), stop);
                continue;
            }
            try
            {
                if (_killSequence == 0)
                {
                    _killSequence = await _zkill.LiveSequenceAsync(stop) + 1;
                    _logger.LogInformation("Killfeed: following R2Z2 from sequence {Sequence}, {Systems} systems in range", _killSequence, _near.Count);
                }
                var kill = await _zkill.LiveKillAsync(_killSequence, stop);
                if (backoff > TimeSpan.Zero)
                {
                    _logger.LogInformation("Killfeed: zKillboard answers again");
                    backoff = TimeSpan.Zero;
                }
                if (kill is null)
                {
                    // Caught up: wait for the next kill. Every ~3 minutes check where the feed is,
                    // both ways (the sequence can also be ahead of it after a gap)
                    if (++misses >= (_online ? 30 : 6))
                    {
                        var latest = await _zkill.LiveSequenceAsync(stop);
                        if (latest + 1 > _killSequence || _killSequence > latest + 1) _killSequence = latest + 1;
                        misses = 0;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(_online ? 6 : 30), stop);
                    continue;
                }
                misses = 0;
                _killSequence++;
                if (++_killsSeen % 100 == 0)
                    _logger.LogInformation("Killfeed: {Count} kills processed (at {Sequence})", _killsSeen, _killSequence);
                ProcessKill(kill);
            }
            catch (ZkillBusyException busy) when (!stop.IsCancellationRequested)
            {
                // Never skip ahead here: wait as told (or back off), then rejoin at the live head
                backoff = busy.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra
                    : backoff == TimeSpan.Zero ? TimeSpan.FromMinutes(1) : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, TimeSpan.FromMinutes(15).Ticks));
                _logger.LogWarning("Killfeed: zKillboard answered {Status}; pausing {Minutes:0.#} min", busy.Status, backoff.TotalMinutes);
                await Task.Delay(backoff, stop);
                _killSequence = 0; // rejoin at the head: kills from the pause are old news
            }
            catch (JsonException ex)
            {
                _logger.LogWarning("Killfeed: unreadable entry {Sequence} ({Error}); skipping it", _killSequence, ex.Message);
                _killSequence++; // a broken entry: never get stuck on it
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
            {
                // The network or the service is down: wait (1 min doubling to 15), never skip ahead
                backoff = backoff == TimeSpan.Zero ? TimeSpan.FromMinutes(1) : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, TimeSpan.FromMinutes(15).Ticks));
                _logger.LogWarning("Killfeed: {Error}; pausing {Minutes:0.#} min", ex.Message, backoff.TotalMinutes);
                await Task.Delay(backoff, stop);
                _killSequence = 0; // rejoin at the live head
            }
        }
    }

    // ---- threats before contact (flight assistant phase B) ----

    private readonly ThreatField _threats = new();
    private (long System, Dictionary<long, int> Jumps) _wide = (0, []);

    public ThreatField Threats => _threats;

    /// <summary>Last Local and d-scan pastes, to report what changed.</summary>
    public ScanMemory Scans { get; } = new();

    /// <summary>Camps and gangs within 10 jumps, for the phone and voice.</summary>
    public object ThreatSnapshot()
    {
        var now = DateTime.UtcNow;
        string Sys(long id) => _sde?.Systems.GetValueOrDefault(id)?.Name ?? id.ToString();
        var camps = _threats.Camps(now).Where(c => c.Probability >= 0.4 && JumpsTo(c.SystemId) is <= 10)
            .Select(c => new
            {
                system = Sys(c.SystemId), gate = GateName(c.GateId), jumps = JumpsTo(c.SystemId), probability = c.Probability,
                verdict = c.Probability >= 0.7 ? "avoid" : "scout or wait",
                kills = c.Kills, pods = c.Pods, pilots = c.Pilots, smartbombs = c.Smartbombs, ships = c.Ships,
                minutes_ago = Math.Round((now - c.LastKill).TotalMinutes), why = c.Reasons
            }).ToList();
        var gangs = _threats.Gangs(now).Where(g => g.Pilots >= 2)
            .Select(g => (g, ap: ThreatField.Approach(g, JumpsTo, now)))
            .Where(x => x.ap is { Jumps: <= 10 })
            .OrderBy(x => x.ap!.Value.Jumps)
            .Select(x => new
            {
                pilots = x.g.Pilots, ships = x.g.Ships, last_system = Sys(x.g.LastSystem), jumps = x.ap!.Value.Jumps,
                closing = x.ap.Value.Closing, earliest_arrival_min = Math.Round(x.ap.Value.Earliest.TotalMinutes, 1),
                trail = x.g.Trail.Select(t => Sys(t.System)).ToList(), minutes_ago = Math.Round((now - x.g.LastSeen).TotalMinutes)
            }).Take(10).ToList();
        return new { kills_tracked = _threats.Count, camps, gangs };
    }

    /// <summary>One spoken line for "threats".</summary>
    public string ThreatSpoken()
    {
        var now = DateTime.UtcNow;
        var camps = _threats.Camps(now).Where(c => c.Probability >= 0.7 && JumpsTo(c.SystemId) is <= 5).ToList();
        var gangs = _threats.Gangs(now).Where(g => g.Pilots >= 2).Select(g => (g, ap: ThreatField.Approach(g, JumpsTo, now)))
            .Where(x => x.ap is { Jumps: <= 5 }).OrderBy(x => x.ap!.Value.Jumps).ToList();
        if (camps.Count == 0 && gangs.Count == 0) return "No camps or gangs within five jumps.";
        var parts = new List<string>();
        if (camps.FirstOrDefault() is { } c)
            parts.Add($"Camp on {GateName(c.GateId)} in {_sde?.Systems.GetValueOrDefault(c.SystemId)?.Name}, {JumpsTo(c.SystemId)} jumps");
        if (gangs.FirstOrDefault() is { } g)
            parts.Add($"{g.g.Pilots} man gang {g.ap!.Value.Jumps} jumps out{(g.ap.Value.Closing ? ", closing" : "")}");
        return string.Join(". ", parts) + ".";
    }

    /// <summary>The pilot's current system (0 = unknown).</summary>
    public long SystemId => _systemId;

    /// <summary>Jumps from the pilot to a system, up to 12 (null: farther or unknown).</summary>
    public int? JumpsTo(long systemId)
    {
        if (_sde is null || _systemId == 0) return null;
        if (_wide.System != _systemId) _wide = (_systemId, Galaxy.Distances(_sde, _systemId, 12, false));
        return _wide.Jumps.TryGetValue(systemId, out var j) ? j : null;
    }

    /// <summary>"the Amamake gate" from a stargate's ID.</summary>
    public string GateName(long gateId)
    {
        if (_tables?.Find("mapStargates", gateId) is { } g && g.TryGetProperty("destination", out var d)
            && SdeTables.Long(d, "solarSystemID") is { } to && _sde?.Systems.GetValueOrDefault(to)?.Name is { } name)
            return $"the {name} gate";
        return "a stargate";
    }

    private void TrackThreats(LiveKill kill, LiveKillEsi esi, int jumps, bool speak)
    {
        if (_sde is null || kill.Zkb?.Npc == true) return;
        long Group(long? type) => type is { } t && _sde.Types.TryGetValue(t, out var ty) ? ty.GroupId : 0;
        var victimGroup = Group(esi.Victim?.ShipTypeId);
        var attackers = esi.Attackers.Select(a => new ThreatField.Attacker(a.CharacterId, a.CorporationId, a.AllianceId,
            a.ShipTypeId is null ? null : Group(a.ShipTypeId), a.ShipTypeId is { } st ? _sde.Types.GetValueOrDefault(st)?.Name : null,
            Group(a.WeaponTypeId) == 72)).ToList();
        var gate = kill.Zkb?.LocationId is >= 50_000_000 and < 60_000_000 ? kill.Zkb.LocationId : null;
        _threats.Add(new ThreatField.Kill(esi.KillmailTime, esi.SolarSystemId, gate, victimGroup,
            _sde.Types.GetValueOrDefault(esi.Victim?.ShipTypeId ?? 0)?.Name ?? "ship", victimGroup == ThreatField.CapsuleGroup, attackers));
        var now = DateTime.UtcNow;
        var system = _sde.Systems.GetValueOrDefault(esi.SolarSystemId)?.Name ?? "?";
        if (!speak) return;

        // A camp in or next to the pilot's system
        if (gate is { } g && jumps <= 2 && _threats.Camps(now).FirstOrDefault(c => c.GateId == g) is { Probability: >= 0.7 } camp)
        {
            var where = $"on {GateName(g)} in {system}";
            Raise(jumps == 0 ? 2 : 1, "intel",
                $"Probable gate camp {where} ({camp.Probability:P0}): {camp.Kills} kills{(camp.Pods > 0 ? $" and {camp.Pods} pods" : "")} by {camp.Pilots} pilots{(camp.Ships.Count > 0 ? $" in {string.Join(", ", camp.Ships)}" : "")}; {camp.Reasons}.",
                $"Probable camp {where}. {camp.Kills} kills, {(camp.Smartbombs ? "smartbombs" : $"{camp.Pilots} pilots")}.",
                key: $"camp:{g}", cooldown: TimeSpan.FromMinutes(20));
        }

        // Gangs on this kill heading the pilot's way
        var keys = attackers.Where(a => a.CharacterId is not null).Select(a => a.AllianceId is { } al ? $"a{al}" : $"c{a.CorporationId}").ToHashSet();
        foreach (var gang in _threats.Gangs(now).Where(x => keys.Contains(x.Key) && x.Pilots >= 2))
        {
            if (ThreatField.Approach(gang, JumpsTo, now) is not { } ap || ap.Jumps > 4 || (!ap.Closing && ap.Jumps > 2) || ap.Jumps == 0) continue;
            var ships = gang.Ships.Count > 0 ? string.Join(", ", gang.Ships.Take(3)) : "unknown ships";
            var eta = ap.Earliest.TotalMinutes < 1 ? "under a minute" : $"about {Math.Ceiling(ap.Earliest.TotalMinutes):0} minutes";
            Raise(ap.Jumps <= 2 ? 2 : 1, "intel",
                $"{gang.Pilots}-pilot gang ({ships}) killed in {system}, {ap.Jumps} jumps from you{(ap.Closing ? ", moving your way" : "")}. Earliest arrival {eta}.",
                $"{gang.Pilots} man gang, {ap.Jumps} jumps out{(ap.Closing ? ", heading your way" : "")}. Earliest arrival {eta}.",
                key: $"gang:{gang.Key}:{ap.Jumps}", cooldown: TimeSpan.FromMinutes(10));
        }
    }

    private static bool Fresh(LiveKillEsi esi) => DateTime.UtcNow - esi.KillmailTime.ToUniversalTime() < TimeSpan.FromMinutes(10);

    private void ProcessKill(LiveKill kill)
    {
        if (_sde is null || kill.Esi is not { } wideEsi) return;
        if (JumpsTo(wideEsi.SolarSystemId) is { } far && far <= 10)
            TrackThreats(kill, wideEsi, far, speak: _online && Fresh(wideEsi));
        // Offline: keep the picture for the phone, but don't talk about kills the pilot can't act on;
        // nor about old kills (zKillboard sometimes receives killmails hours late)
        if (!_online || kill.Esi is not { } esi || !Fresh(esi) || !_near.TryGetValue(esi.SolarSystemId, out var jumps))
            return;
        if (kill.Zkb?.Npc == true)
            return;
        var system = _sde.Systems.GetValueOrDefault(esi.SolarSystemId)?.Name ?? esi.SolarSystemId.ToString();
        var victim = esi.Victim is { } v ? _sde.Types.GetValueOrDefault(v.ShipTypeId)?.Name ?? "ship" : "ship";
        var mine = esi.Victim?.CharacterId == _who?.CharacterId;
        var attackers = esi.Attackers.Count;
        var mainShip = esi.Attackers.Select(a => a.ShipTypeId ?? 0).Where(t => t > 0).GroupBy(t => t)
            .OrderByDescending(g => g.Count()).Select(g => _sde.Types.GetValueOrDefault(g.Key)?.Name).FirstOrDefault();
        var onGate = kill.Zkb?.LocationId is >= 50_000_000 and < 60_000_000;
        var value = kill.Zkb?.TotalValue ?? 0;
        var where = jumps == 0 ? "in your system" : $"{jumps} {(jumps == 1 ? "jump" : "jumps")} out";
        var text = $"Kill {where} in {system}: {victim} ({value / 1e6:0.#}M ISK) by {attackers} {(attackers == 1 ? "pilot" : "pilots")}"
                   + (mainShip is null ? "" : $" in {mainShip}") + (onGate ? ", on a stargate" : "") + ".";
        var priority = mine ? 2 : jumps == 0 ? 2 : jumps <= 2 ? 1 : 0;
        var speech = mine ? $"Ship lost. Your {victim} was destroyed in {system}."
            : $"{(onGate ? "Gate kill" : "Kill")} {where}, {system}. {victim}, {attackers} attackers.";
        // One spoken alert per system per 3 minutes; the rest are logged
        Raise(priority, "kill", text, speech, key: mine ? null : $"kill:{esi.SolarSystemId}", cooldown: TimeSpan.FromMinutes(3),
            url: $"https://zkillboard.com/kill/{kill.KillmailId}/");
    }
}
