using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Who is flying and where: picks the followed character, checks ESI's online status and location,
/// keeps the <see cref="PilotFix"/> current (the game log moves it too, at once) and reports each
/// new system (player kills, gate kills, the hour's usual danger).
/// </summary>
public sealed class PositionFeature : IBoardFeature
{
    private readonly EveSsoService _sso;
    private readonly CharacterDataService _me;
    private readonly SdeService _sdeService;
    private readonly UniverseService _universe;
    private readonly ZkillClient _zkill;
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly PilotTracker _pilot;
    private readonly EveClientProbe _client;
    private readonly DangerBaselineStore _dangerBaseline;
    private readonly ILogger _logger;

    // Wakes the position loop for an online check now (a new game log: someone is logging in)
    private readonly SemaphoreSlim _wake = new(0);
    private volatile bool _onlineCheckNow;
    private DateTime _systemFromLogAt;
    private DateTime _sdeTried;
    private PilotFix? _pendingReport;
    private (long System, DateTime At) _lastReport;
    private readonly object _reportLock = new();

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public PositionFeature(EveSsoService sso, CharacterDataService me, SdeService sdeService, UniverseService universe, ZkillClient zkill,
        SettingsStore settings, AlertBus alerts, PilotTracker pilot, EveClientProbe client, ILogger<PositionFeature> logger,
        DangerBaselineStore? dangerBaseline = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _sso = sso;
        _me = me;
        _sdeService = sdeService;
        _universe = universe;
        _zkill = zkill;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _client = client;
        _logger = logger;
        _dangerBaseline = dangerBaseline ?? DangerBaselineStore.Shared;
    }

    public string Name => "position";

    /// <summary>The pilot just came online (the watchers go back to the in-game pace at once).</summary>
    public event Action? CameOnline;

    /// <summary>The followed character: the configured one, else the only (or first) logged-in one.</summary>
    public StoredCharacter? PickCharacter() => PickCharacter(_sso.Characters, _settings.Current);

    private static StoredCharacter? PickCharacter(IReadOnlyList<StoredCharacter> all, ComputerConfig config)
        => config.Character is { } name
            ? all.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            : all.FirstOrDefault();

    internal StoredCharacter[] TradingPilots(bool requireOrdersScope = true)
    {
        var all = _sso.Characters;
        var config = _settings.Current;
        var followed = PickCharacter(all, config);
        return all.Where(c => (!requireOrdersScope || c.Scopes.Contains(TradingOrderService.OrdersScope)) &&
            (c.CharacterId == followed?.CharacterId || config.TradingAlts.Contains(c.CharacterId))).ToArray();
    }

    /// <summary>Someone is logging in (a new game log appeared): check ESI's online status now.</summary>
    public void CheckOnlineSoon()
    {
        _onlineCheckNow = true;
        _wake.Release();
    }

    /// <summary>The game log saw a jump or an undock into this system (the ESI poll confirms later).</summary>
    internal void MovedByLog(long systemId, long? from, DateTime at, bool undocked)
    {
        var old = _pilot.Now.SystemId;
        _systemFromLogAt = Now;
        _pilot.MoveTo(systemId, () => _settings.Current.Radius, undocked ? null : at, undocked ? null : from, docked: false);
        if (systemId != old && (old != 0 || undocked) && _settings.Current.SystemReports)
        {
            // The position loop reports the latest system independently of combat and travel log processing.
            if (Interlocked.Exchange(ref _pendingReport, _pilot.Now) is null)
                _wake.Release();
        }
    }

    internal void PhaseByLog(long characterId, bool docked, DateTime at, string? system = null)
    {
        _pilot.ForCharacter(null, fix =>
        {
            if (fix.Who?.CharacterId == characterId && fix.SystemId != 0
                && (system is null || system == fix.SystemName) && Now - at < TimeSpan.FromSeconds(30))
            {
                _systemFromLogAt = Now;
                _pilot.MoveTo(fix.SystemId, () => _settings.Current.Radius, docked: docked);
            }
            return true;
        });
    }

    /// <summary>The static data, loaded at start; retried every minute by the loop when that failed.</summary>
    internal async Task LoadSdeAsync(CancellationToken stop)
    {
        try { _pilot.SetSde(await _sdeService.GetAsync(stop)); }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            // Retried every minute by the position loop (e.g. after "Update static data" in the tray)
            _logger.LogWarning("Board computer needs the SDE: {Message}", ex.Message);
        }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        var lastOnlineCheck = DateTime.MinValue;
        _sdeTried = Now;
        var failures = 0;
        var clientWas = false;
        while (!stop.IsCancellationRequested)
        {
            var client = _client.Running(Now);
            // A client starting (or a new game log) means a login is near: check at once, not in 5 minutes
            var appeared = (client && !clientWas) | _onlineCheckNow;
            clientWas = client;
            _onlineCheckNow = false;
            if (_pilot.Now.Sde is null && Now - _sdeTried > TimeSpan.FromMinutes(1))
            {
                _sdeTried = Now;
                try { _pilot.SetSde(await _sdeService.GetAsync(stop)); }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Static data still not loadable");
                }
            }
            var config = _settings.Current;
            var pollPosition = config.Enabled && _pilot.Now.Sde is not null;
            var who = config.Enabled ? PickCharacter() : _pilot.Now.Who;
            if (_pilot.Now.Who?.CharacterId != who?.CharacterId)
            {
                lastOnlineCheck = DateTime.MinValue;
                _systemFromLogAt = DateTime.MinValue;
            }
            _pilot.SetWho(who);
            if (pollPosition && who is not null)
            {
                var checkedOnline = false;
                try
                {
                    var wasOnline = _pilot.Now.Online;
                    if (Cadence.OnlineCheckDue(lastOnlineCheck, Now, wasOnline, client, appeared))
                    {
                        failures = 0;
                        var online = (await _me.GetAsync<CharOnline>(who, "online", stop))?.Online ?? false;
                        var cameOnline = online && !wasOnline;
                        if (cameOnline)
                            _alerts.Raise(1, "status", $"{who.Name} is online. Board computer active.", $"Welcome back, {who.Name.Split(' ')[0]}. Board computer online.",
                                facts: new AlertFacts("pilot.online", Subject: who.Name));
                        _pilot.SetOnline(online);
                        lastOnlineCheck = Now;
                        checkedOnline = true;
                        if (cameOnline)
                            CameOnline?.Invoke(); // watchers back to the in-game pace now, with the ship profile
                    }
                    if (_pilot.Now.Online)
                    {
                        var loc = await _me.GetAsync<CharLocation>(who, "location", stop);
                        // ESI caches the location for a few seconds: right after the game log saw a jump,
                        // a different (older) answer is ignored
                        var fix = _pilot.Now;
                        if (loc is { SolarSystemId: > 0 } && Now - _systemFromLogAt > TimeSpan.FromSeconds(30))
                        {
                            _pilot.MoveTo(loc.SolarSystemId, () => _settings.Current.Radius, docked: loc.StationId is > 0 || loc.StructureId is > 0);
                            if (fix.SystemId != 0 && fix.SystemId != loc.SolarSystemId)
                                await ReportSystem(stop);
                        }
                    }
                    else if (_pilot.Now.SystemId == 0 && checkedOnline)
                    {
                        // Offline: ESI still knows where the pilot logged off, so the threat picture
                        // around their undock system is ready before they log in (tracked silently)
                        var loc = await _me.GetAsync<CharLocation>(who, "location", stop);
                        if (loc is not null && loc.SolarSystemId != 0)
                            _pilot.MoveTo(loc.SolarSystemId, () => _settings.Current.Radius);
                    }
                }
                catch (Exception ex) when (ex is EsiApiException or SsoException or HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Position poll failed");
                    // ESI having a bad minute: wait longer each time (up to 5 minutes), not every 10 seconds
                    failures++;
                    lastOnlineCheck = Now;
                }
            }
            if (Interlocked.Exchange(ref _pendingReport, null) is { } report && config.Enabled
                && report.Who?.CharacterId == _pilot.Now.Who?.CharacterId)
            {
                try { await ReportSystem(report, stop); }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "System report failed");
                }
            }
            await Cadence.WaitOrWake(_wake, Cadence.PositionPause(_pilot.Now.Online, failures), stop, _time);
        }
    }

    /// <summary>"Entered Amamake (low-sec 0.4). 14 player kills in the last hour…"</summary>
    public Task ReportSystem(CancellationToken stop) => ReportSystem(_pilot.Now, stop);

    private async Task ReportSystem(PilotFix fix, CancellationToken stop)
    {
        var systemId = fix.SystemId;
        if (!_settings.Current.SystemReports || fix.Sde is not { } sde || !sde.Systems.TryGetValue(systemId, out var sys))
            return;
        // The log and the ESI poll can both see the same jump (and run on different loops)
        lock (_reportLock)
        {
            if (_lastReport.System == systemId && Now - _lastReport.At < TimeSpan.FromMinutes(1))
                return;
            _lastReport = (systemId, Now);
        }
        var sec = Math.Round(sys.Security, 1, MidpointRounding.AwayFromZero);
        var band = sys.Security >= 0.45 ? "high-sec" : sys.Security > 0 ? "low-sec" : "null-sec";
        var esi = (await _universe.GetSystemKillsAsync(stop) ?? []).FirstOrDefault(k => k.SystemId == systemId);

        // Real player-vs-player kills from zKillboard; ESI's hourly count includes gankers killed by CONCORD
        int? pvp = null, gateKills = null;
        var partial = false;
        try
        {
            var result = await _zkill.RecentKillsAsync(systemId, 3600, stop);
            var recent = result.Kills.Where(k => k.Zkb?.Npc != true).ToList();
            partial = result.IsPartial;
            pvp = recent.Count;
            gateKills = recent.Count(k => k.Zkb?.LocationId is >= 50_000_000 and < 60_000_000);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && ex is HttpRequestException or ZkillBusyException or System.Text.Json.JsonException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "zKillboard lookup for system report failed");
        }

        string text, speech;
        int priority;
        if (pvp is { } p)
        {
            var count = partial ? $"at least {p}" : p.ToString();
            var gates = gateKills > 0 ? $", {(partial ? "at least " : "")}{gateKills} on stargates" : "";
            text = $"Entered {sys.Name} ({band} {sec:0.0}). {count} player kills in the last hour{gates} (zKillboard); ESI hourly: {esi?.ShipKills ?? 0} ship / {esi?.PodKills ?? 0} pod kills.";
            priority = sys.Security < 0.45 || p >= 3 || gateKills >= 2 ? 1 : 0;
            speech = p == 0 && !partial
                ? $"{sys.Name}. {band}{(sys.Security < 0.45 ? $", {sec:0.0}" : "")}. Quiet."
                : $"{sys.Name}. {band}, {sec:0.0}. {count} player {(p == 1 ? "kill" : "kills")} in the last hour{(gateKills >= 2 ? ", on the gates" : "")}.";
        }
        else
        {
            var shipKills = esi?.ShipKills ?? 0;
            text = $"Entered {sys.Name} ({band} {sec:0.0}). {shipKills} ship kills and {esi?.PodKills ?? 0} pod kills in the last hour (ESI; includes CONCORD kills).";
            priority = sys.Security < 0.45 ? 1 : 0;
            speech = $"{sys.Name}. {band}{(sys.Security < 0.45 ? $", {sec:0.0}" : "")}.";
        }
        // Against this system's usual level for this hour (CCP's monthly kill dump)
        if (_dangerBaseline.Current is { } baseline && esi is not null
            && baseline.Compare(systemId, esi.ShipKills, Now.Hour) is { } unusual)
        {
            text += $" That is {unusual} ({baseline.Month} baseline).";
            speech += $" That's {unusual}.";
            priority = Math.Max(priority, unusual.Contains("times") ? 2 : 1);
        }
        _alerts.Raise(priority, "system", text, speech, facts: new AlertFacts("system.report", SystemId: systemId, Subject: sys.Name,
            Payload: new { security = sec, player_kills = pvp, gate_kills = gateKills, totals_are_lower_bounds = partial, esi_ship_kills = esi?.ShipKills, esi_pod_kills = esi?.PodKills }));
    }
}
