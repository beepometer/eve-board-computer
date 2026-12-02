using System.Collections.Concurrent;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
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
    private sealed class Poll
    {
        internal readonly object Gate = new();
        internal DateTime LastOnline;
        internal DateTime LastLogPosition;
        internal DateTime Due;
        internal int Failures;
    }

    private readonly ConcurrentDictionary<Guid, Poll> _polls = new();
    // The last observed game state belongs to the pilot, even when a new SSO grant resets the fix.
    private readonly ConcurrentDictionary<long, bool> _lastOnline = new();
    private PilotFix? _pendingReport;
    private (long? Character, long System, DateTime At) _lastReport;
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

    internal static StoredCharacter? PickCharacter(IReadOnlyList<StoredCharacter> all, ComputerConfig config)
        => all.FirstOrDefault(c => c.Name.Equals(config.Character, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault();

    internal StoredCharacter[] TradingPilots(bool requireOrdersScope = true)
        => TradingPilots(_sso.Characters, _settings.Current, requireOrdersScope);

    internal static StoredCharacter[] TradingPilots(IReadOnlyList<StoredCharacter> all, ComputerConfig config,
        bool requireOrdersScope = true)
    {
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
    internal void MovedByLog(long? characterId, long systemId, long? from, DateTime at, bool undocked)
    {
        var fix = _pilot.FixFor(characterId);
        if (fix.SystemId != systemId && at < fix.SystemChangedAt &&
            (AbyssHistory.IsPocket(fix.Sde, fix.SystemId) || AbyssHistory.IsPocket(fix.Sde, fix.PreviousSystemId)))
            return;
        var poll = fix.Who is { } who ? _polls.GetOrAdd(who.GrantId, _ => new()) : null;
        if (poll is null) Move();
        else lock (poll.Gate) { poll.LastLogPosition = Now; Move(); }

        if ((characterId is null || _pilot.Now.Who?.CharacterId == characterId) && systemId != fix.SystemId
            && (fix.SystemId != 0 || undocked) && _settings.Current.SystemReports)
        {
            // System reports follow the selected pilot.
            if (Interlocked.Exchange(ref _pendingReport, _pilot.FixFor(characterId)) is null)
                _wake.Release();
        }

        void Move() => _pilot.MoveTo(systemId, () => _settings.Current.Radius,
            undocked ? null : at, undocked ? null : from, docked: false, characterId: characterId,
            grant: fix.Who?.GrantId, positionAt: at);
    }

    internal void PhaseByLog(long? characterId, bool docked, DateTime at, string? system = null)
    {
        var fix = _pilot.FixFor(characterId);
        if (!fix.HasPositionEvidence(Now) || system is not null && system != fix.SystemName || Now - at >= TimeSpan.FromSeconds(30)) return;
        if (fix.Who is { } who)
        {
            var poll = _polls.GetOrAdd(who.GrantId, _ => new());
            lock (poll.Gate) { poll.LastLogPosition = Now; Move(); }
        }
        else if (characterId is null) Move();

        void Move() => _pilot.MoveTo(fix.SystemId, () => _settings.Current.Radius, docked: docked, characterId: characterId,
            grant: fix.Who?.GrantId, positionAt: at);
    }

    internal async Task RunSdeAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await LoadSdeAsync(stop);
            await Task.Delay(TimeSpan.FromSeconds(_pilot.Now.Sde is null ? 5 : 15), _time, stop);
        }
    }

    internal async Task LoadSdeAsync(CancellationToken stop)
    {
        try
        {
            var previous = _pilot.Now.Sde;
            if (!_sdeService.HasArchive && previous is null) return;
            var map = await _sdeService.GetCurrentAsync(stop);
            if (ReferenceEquals(map, previous)) return;
            SdeService.VerifyCore(map);
            _pilot.SetSde(map);
            CheckOnlineSoon();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            _logger.LogWarning("Board computer needs the SDE: {Message}", ex.Message);
        }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        var clientWas = false;
        var waitingSince = Now;
        while (!stop.IsCancellationRequested)
        {
            var client = _client.Running(Now);
            var appeared = (client && !clientWas) || _onlineCheckNow || Now - waitingSince > TimeSpan.FromSeconds(25);
            clientWas = client;
            _onlineCheckNow = false;
            await PollPositionsAsync(client, appeared, stop);
            if (Interlocked.Exchange(ref _pendingReport, null) is { } report && _settings.Current.Enabled
                && report.Who?.CharacterId == _pilot.Now.Who?.CharacterId)
            {
                try { await ReportSystem(report, stop); }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "System report failed");
                }
            }
            var next = _polls.Values.Select(poll => poll.Due).DefaultIfEmpty(Now.AddSeconds(15)).Min() - Now;
            waitingSince = Now;
            await Cadence.WaitOrWake(_wake, next < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1)
                : next > TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : next, stop, _time);
        }
    }

    internal async Task PollPositionsAsync(bool client, bool appeared, CancellationToken stop)
    {
        var config = _settings.Current;
        var roster = _sso.Characters;
        _pilot.SetRoster(roster, PickCharacter(roster, config));
        var grants = roster.Select(who => who.GrantId).ToHashSet();
        foreach (var grant in _polls.Keys)
            if (!grants.Contains(grant)) _polls.TryRemove(grant, out _);

        if (config.Enabled && _pilot.Now.Sde is not null)
            await Task.WhenAll(roster.Select(who => PollPositionAsync(who, client, appeared, stop)));
        else
            foreach (var poll in _polls.Values) poll.Due = Now.AddSeconds(15);
    }

    private async Task PollPositionAsync(StoredCharacter who, bool client, bool appeared, CancellationToken stop)
    {
        var poll = _polls.GetOrAdd(who.GrantId, _ => new());
        if (!appeared && poll.Due > Now) return;
        var id = who.CharacterId;
        var readingOnline = false;
        try
        {
            var wasOnline = _pilot.FixFor(id).Online;
            var checkedOnline = Cadence.OnlineCheckDue(poll.LastOnline, Now, wasOnline, client, appeared);
            if (checkedOnline)
            {
                readingOnline = true;
                var page = await _me.GetPageAsync<CharOnline>(who, "online", stop);
                var online = page.Data?.Online ?? throw new System.Text.Json.JsonException("Online status missing.");
                var observed = page.ObservedAt?.UtcDateTime ?? Now;
                var until = observed + Cadence.OnlinePoll(online, client) + TimeSpan.FromSeconds(15);
                _pilot.SetOnline(online, until, id, who.GrantId);
                readingOnline = false;
                poll.LastOnline = observed;
                var previouslyOnline = _lastOnline.TryGetValue(id, out var lastOnline) && lastOnline;
                _lastOnline[id] = online;
                if (online && !previouslyOnline)
                {
                    if (_pilot.Now.Who?.CharacterId == id)
                        _alerts.Raise(1, "status", $"{who.Name} is online. Board computer active.", $"Welcome back, {who.Name.Split(' ')[0]}. Board computer online.",
                            facts: new AlertFacts("pilot.online", Subject: who.Name, CharacterId: id));
                    CameOnline?.Invoke();
                }
            }

            var fix = _pilot.FixFor(id);
            if (fix.Online || fix.SystemId == 0 && checkedOnline)
            {
                var page = await _me.GetPageAsync<CharLocation>(who, "location", stop);
                var loc = page.Data;
                var observed = page.ObservedAt?.UtcDateTime ?? Now;
                if (loc is { SolarSystemId: > 0 })
                {
                    lock (poll.Gate)
                    {
                        // ESI's cached location can lag a log jump or docking change.
                        if (Now - observed <= TimeSpan.FromSeconds(30)
                            && Now - poll.LastLogPosition > TimeSpan.FromSeconds(30) && observed >= poll.LastLogPosition)
                        {
                            fix = _pilot.FixFor(id);
                            _pilot.MoveTo(loc.SolarSystemId, () => _settings.Current.Radius,
                                docked: fix.Online ? loc.StationId is > 0 || loc.StructureId is > 0 : null, characterId: id,
                                dockedLocation: loc.StationId is > 0 ? loc.StationId : loc.StructureId,
                                grant: who.GrantId, positionAt: observed);
                            if (fix.Online && fix.SystemId != 0 && fix.SystemId != loc.SolarSystemId && _pilot.Now.Who?.CharacterId == id)
                                Interlocked.Exchange(ref _pendingReport, _pilot.FixFor(id));
                        }
                    }
                }
            }
            poll.Failures = 0;
        }
        catch (Exception ex) when (ex is EsiApiException or SsoException or NotLoggedInException or HttpRequestException
                                    or System.Text.Json.JsonException || ex is OperationCanceledException && !stop.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Position poll for {Pilot} failed", id);
            if (readingOnline) _pilot.SetOnline(_pilot.FixFor(id).Online, null, id, who.GrantId);
            poll.Failures++;
        }
        poll.Due = Now + Cadence.PositionPause(_pilot.FixFor(id).Online, poll.Failures);
    }

    /// <summary>Report the new system's security and recent kills.</summary>
    public Task ReportSystem(CancellationToken stop) => ReportSystem(_pilot.Now, stop);

    private async Task ReportSystem(PilotFix fix, CancellationToken stop)
    {
        var systemId = fix.SystemId;
        var characterId = fix.Who?.CharacterId;
        if (!_settings.Current.SystemReports || fix.Sde is not { } sde || !sde.Systems.TryGetValue(systemId, out var sys))
            return;
        // The log and the ESI poll can both see the same jump (and run on different loops)
        lock (_reportLock)
        {
            if (_lastReport.Character == characterId && _lastReport.System == systemId && Now - _lastReport.At < TimeSpan.FromMinutes(1))
                return;
            _lastReport = (characterId, systemId, Now);
        }
        var sec = Galaxy.DisplaySecurity(sys.Security);
        var band = sys.Security >= 0.45 ? "high-sec" : sys.Security > 0 ? "low-sec" : "null-sec";
        var hourly = await CharacterDataService.TryReadAsync(() => _universe.GetSystemKillsAsync(stop), stop);
        var esi = hourly is null ? null : hourly.FirstOrDefault(k => k.SystemId == systemId) ?? new SystemKills { SystemId = systemId };

        // Real player-vs-player kills from zKillboard; ESI's hourly count includes gankers killed by CONCORD
        int? pvp = null, gateKills = null;
        DateTime? coverageThrough = null;
        var partial = false;
        try
        {
            var result = await _zkill.RecentSystemKillWindowAsync(sde, systemId, TimeSpan.FromHours(1), stop);
            var recent = result.Kills.Where(k => !ZkillAttacker.NpcOnly(k.Attackers, k.Zkb)).ToList();
            coverageThrough = result.CoverageThrough;
            partial = result.IsPartial;
            pvp = recent.Count;
            gateKills = recent.Count(k => k.Zkb?.LocationId is >= 50_000_000 and < 60_000_000);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && ex is HttpRequestException or ZkillBusyException or System.Text.Json.JsonException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "zKillboard lookup for system report failed");
        }

        var text = $"Entered {sys.Name} ({band} {sec}).";
        string speech;
        int priority;
        if (pvp is { } p && coverageThrough is { } through)
        {
            var count = partial ? $"at least {p}" : p.ToString();
            var gates = gateKills > 0 ? $", {(partial ? "at least " : "")}{gateKills} on stargates" : "";
            var window = $"in the hour ending at {EveTime.Clock(through)} UTC";
            var kills = $"{count} player {(p == 1 ? "kill" : "kills")}";
            text += $" {kills} {window}{gates} (zKillboard)";
            if (esi is not null) text += $"; ESI hourly: {esi.ShipKills} ship / {esi.PodKills} pod kills";
            text += ".";
            priority = sys.Security < 0.45 || p >= 3 || gateKills >= 2 ? 1 : 0;
            speech = p == 0 && !partial
                ? $"{sys.Name}. {band}{(sys.Security < 0.45 ? $", {sec}" : "")}. Quiet."
                : $"{sys.Name}. {band}, {sec}. {kills} in the last hour{(gateKills >= 2 ? ", on the gates" : "")}.";
        }
        else
        {
            if (esi is not null)
                text += $" {esi.ShipKills} ship kills and {esi.PodKills} pod kills in the last hour (ESI; includes CONCORD kills).";
            priority = sys.Security < 0.45 ? 1 : 0;
            speech = $"{sys.Name}. {band}{(sys.Security < 0.45 ? $", {sec}" : "")}.";
        }
        // Against this system's usual level for this hour (CCP's monthly kill dump)
        if (_dangerBaseline.Current is { } baseline && esi is not null
            && baseline.Compare(systemId, esi.ShipKills, Now.Hour) is { } unusual)
        {
            text += $" That is {unusual} ({baseline.Month} baseline).";
            speech += $" That's {unusual}.";
            priority = Math.Max(priority, unusual.Contains("times") ? 2 : 1);
        }
        if (characterId != _pilot.Now.Who?.CharacterId || characterId != PickCharacter()?.CharacterId) return;
        _alerts.Raise(priority, "system", text, speech, facts: new AlertFacts("system.report", SystemId: systemId, Subject: sys.Name,
            Payload: new { security = Galaxy.RoundSecurity(sys.Security), player_kills = pvp, gate_kills = gateKills, coverage_through = coverageThrough, totals_are_lower_bounds = partial, esi_ship_kills = esi?.ShipKills, esi_pod_kills = esi?.PodKills },
            CharacterId: characterId), useFollowedPilot: false);
    }
}
