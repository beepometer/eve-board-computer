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

    private async Task KillfeedLoop(CancellationToken stop)
    {
        var misses = 0;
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
                if (kill is null)
                {
                    // Caught up: wait for the next kill. Resync if the feed skipped ahead.
                    if (++misses > 30)
                    {
                        var latest = await _zkill.LiveSequenceAsync(stop);
                        if (latest > _killSequence) _killSequence = latest;
                        misses = 0;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), stop);
                    continue;
                }
                misses = 0;
                _killSequence++;
                if (++_killsSeen % 100 == 0)
                    _logger.LogInformation("Killfeed: {Count} kills processed (at {Sequence})", _killsSeen, _killSequence);
                ProcessKill(kill);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !stop.IsCancellationRequested)
            {
                _logger.LogWarning("Killfeed: {Error} at sequence {Sequence}; skipping it", ex.Message, _killSequence);
                _killSequence++; // never get stuck on one bad entry
                await Task.Delay(TimeSpan.FromSeconds(3), stop);
            }
        }
    }

    private void ProcessKill(LiveKill kill)
    {
        if (_sde is null || kill.Esi is not { } esi || !_near.TryGetValue(esi.SolarSystemId, out var jumps))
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
