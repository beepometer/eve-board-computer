using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// The game log (local, read-only): the pilot's state and session meter (<see cref="PilotSession"/>),
/// instant jumps and undocks, and the live fight from the combat lines (<see cref="FightState"/>,
/// flight assistant phase A; see GameLogFeature.Fight.cs).
/// </summary>
public sealed partial class GameLogFeature : IBoardFeature
{
    private readonly ILogSources _sources;
    private ILogSource? _source;
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly PositionFeature _position;
    private readonly BriefingFeature _briefing;
    private readonly HistoryStore _history;
    private readonly SpeechService _speech;
    private readonly EveClientProbe _client;
    private readonly SdeService _sdeService;
    private readonly CharacterDataService _me;
    private readonly ZkillClient _zkill;
    private readonly Dogma.DogmaService? _dogma;
    private readonly NpcCatalogStore _npcs;
    private readonly ILogger _logger;
    private readonly ScanMemory? _scans;
    private readonly AbyssHistory? _abyss;
    private readonly RouteFeature? _routes;

    private readonly Dictionary<long, PilotSession> _sessions = [];
    private long _localLogPilot;
    private string? _localLogListener;
    private bool _abyssReportPending;

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public GameLogFeature(ILogSources sources, SettingsStore settings, AlertBus alerts, IPilotContext pilot, PositionFeature position,
        BriefingFeature briefing, HistoryStore history, SpeechService speech, EveClientProbe client, SdeService sdeService,
        CharacterDataService me, ZkillClient zkill, ILogger<GameLogFeature> logger, Dogma.DogmaService? dogma = null, NpcCatalogStore? npcs = null, TimeProvider? time = null,
        ScanMemory? scans = null, AbyssHistory? abyss = null, RouteFeature? routes = null)
    {
        _scans = scans;
        _abyss = abyss;
        _routes = routes;
        _time = time ?? TimeProvider.System;
        _sources = sources;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _position = position;
        _briefing = briefing;
        _history = history;
        _speech = speech;
        _client = client;
        _sdeService = sdeService;
        _me = me;
        _zkill = zkill;
        _logger = logger;
        _dogma = dogma;
        // Shared with the tools (one NPC catalog for the fight assistant and the mission planner)
        _npcs = npcs ?? NpcCatalogStore.Shared;
        _local.Fight.Npcs = name => _npcs.Ready(ScheduleCatalog)?.Find(name);
    }

    public string Name => "gamelog";

    /// <summary>The followed pilot's state from the game log, as of the last line (null before any log line). Safe from any thread.</summary>
    public PilotSession.Snapshot? Session => SessionFor(_pilot.Now.Who?.CharacterId);

    internal PilotSession.Snapshot? SessionFor(long? characterId)
    {
        lock (_sessions)
            return characterId is { } id
                ? _sessions.GetValueOrDefault(id)?.Latest
                : _sessions.GetValueOrDefault(Interlocked.Read(ref _localLogPilot))?.Latest;
    }

    private bool ScheduleCatalog(Action load) => _settings.TryStartEngineWork(_ =>
    {
        load();
        return Task.CompletedTask;
    }, _logger);

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            // Four reads a second during a fight (log line → spoken call well under a second), else one;
            // without a client nothing is written: only idle sessions are ended, every few seconds
            var client = _client.Running(Now);
            await Task.Delay(Cadence.LogPoll(FightPilots().Any(p => p.Fight.Active(Now)), client), _time, stop);
            await StepAsync(client, stop);
        }
    }

    /// <summary>One round: read the game logs (with a client running), end idle sessions, note combat for the speech.</summary>
    internal Task StepAsync(bool clientRunning, CancellationToken stop)
    {
        if (_settings.Current.Enabled && clientRunning)
            ReadGamelogs(stop);
        else
            foreach (var live in FightPilots())
            {
                if (live.LogAvailable && live.Id is { } id) _routes?.ResetAutopilot(id);
                live.LogAvailable = false;
                live.Fight.ObserveLogCoverage(Now, gap: true);
            }
        if (_settings.Current.Enabled)
        {
            TickAbyss();
            TickAbyssHistory();
            if (clientRunning && _settings.Current.CombatAlerts)
                foreach (var live in FightPilots()) TickFight(live);
        }

        List<(long, List<PilotSession.Event>)> idle;
        lock (_sessions)
            idle = _sessions.Select(kv => (kv.Key, kv.Value.Tick(Now))).ToList();
        foreach (var (id, events) in idle)
            HandleSessionEvents(id, events, stop);
        foreach (var live in FightPilots())
            if (SessionFor(live.Id) is { } session && session.InCombat(Now))
                _speech.NoteCombat(session.LastCombat);
        return Task.CompletedTask;
    }

    private void ReadGamelogs(CancellationToken stop)
    {
        _source ??= _sources.Open(LogKind.Game);
        var now = Now;
        var read = _source.Read(now);
        // A log created since the last look is a login: check ESI's online status now
        if (read.Opened.Any(o => o.FromStart))
            _position.CheckOnlineSoon();
        if (_pilot is PilotTracker tracker)
            tracker.ForCharacter(null, fix => { ProcessGamelogs(read, now, stop); return true; });
        else
            ProcessGamelogs(read, now, stop);
    }

    private void ProcessGamelogs(LogRead read, DateTime now, CancellationToken stop)
    {
        foreach (var file in read.Lines.OrderBy(f => f.File.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (EveLogService.GameLogCharacterId(file.File.Name) is not { } characterId) continue;
            var session = SessionOf(characterId);
            if (_pilot.Now.Who is null && _settings.Current.Character is null)
                Interlocked.CompareExchange(ref _localLogPilot, characterId, 0);
            var fix = FixFor(characterId);
            var live = fix.Who is not null ? LiveFor(fix) : IsFollowed(characterId) ? _local : null;
            if (live?.Log is { } previous && !previous.Equals(file.File.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (StringComparer.OrdinalIgnoreCase.Compare(previous, file.File.Name) > 0) continue;
                _routes?.ResetAutopilot(characterId);
                live.Fight.ObserveLogCoverage(now, gap: true);
                if (live.Abyss is null)
                {
                    SealFight(live, null);
                    live.InvalidateProfile(now);
                }
                HandleSessionEvents(characterId, session.Close(), stop);
                lock (_sessions) _sessions[characterId] = session = new PilotSession();
            }
            ObserveAbyssHistory(characterId, fix, now, file);
            if (live is not null) live.Log = file.File.Name;
            var initialSystem = session.System is null
                ? file.Lines.Select(PilotSession.JumpOrigin).FirstOrDefault(name => name is not null) : null;
            var listener = file.File.Listener ?? fix.Who?.Name;
            if (characterId == Interlocked.Read(ref _localLogPilot) && !string.IsNullOrWhiteSpace(listener))
                Volatile.Write(ref _localLogListener, listener);
            var events = new List<PilotSession.Event>();
            foreach (var raw in file.Lines)
            {
                if (EveLogService.ParseGameLine(raw) is not { Category: { } category } line) continue;
                if (live is not null) SyncAbyssPosition(live, fix, session, line.Time);
                var lineEvents = session.Feed(line.Time, category, line.Text, listener);
                events.AddRange(lineEvents);
                if (live is null) continue;
                ObserveAbyssLine(live, fix, characterId, line, lineEvents);
                if (lineEvents.Any(e => e.Kind == "undocked") && session.Latest?.UndockedAt is { } undocked)
                    live.InvalidateProfile(undocked);
                if (_settings.Current.CombatAlerts)
                    HandleCombat(live, fix, line, session.Latest, initialSystem, listener);
                if (lineEvents.FirstOrDefault(e => e.Kind is "jumped" or "docked") is { } boundary)
                {
                    if (live.Abyss is null) SealFight(live, boundary.DockedAt);
                    if (boundary.DockedAt is { } docked) live.InvalidateProfile(docked);
                }
            }
            if (events.Count > 0) HandleSessionEvents(characterId, events, stop);
        }
        foreach (var live in FightPilots())
        {
            var available = live.Log is { } name && read.Available?.Contains(name) != false;
            if (live.LogAvailable && !available && live.Id is { } id) _routes?.ResetAutopilot(id);
            live.LogAvailable = available;
            var gap = !_settings.Current.CombatAlerts || live.Log is not null && !live.LogAvailable;
            live.Fight.ObserveLogCoverage(now, gap);
        }
    }

    private void ObserveAbyssHistory(long characterId, PilotFix fix, DateTime now, LogLines file)
    {
        if (_abyss is null || !IsFollowed(characterId)) return;
        try
        {
            _abyss.RememberFollowed(characterId);
            if (_abyss.Observe(characterId, file.File.Name, file.Lines, fix.Sde ?? _pilot.Now.Sde, fix.SystemId, now, fix.PositionAt,
                file.File.Listener ?? fix.Who?.Name)
                is { } opened)
                CaptureAbyssFit(characterId, opened);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _logger.LogWarning(ex, "Abyss run history could not be saved"); }
    }

    private void TickAbyssHistory()
    {
        if (_abyss is not { } history) return;
        var fix = _pilot.Now;
        var pilot = fix.Who?.CharacterId ?? Interlocked.Read(ref _localLogPilot);
        try
        {
            if (pilot > 0)
            {
                history.RememberFollowed(pilot);
                if (fix.Online && fix.PositionAt is { } observed &&
                    history.TrackPosition(pilot, fix.Sde, fix.SystemId, observed) is { } opened)
                    CaptureAbyssFit(pilot, opened);
                history.MarkIdle(pilot, Now);
            }

            if (Volatile.Read(ref _abyssReportPending) || history.PendingReport(pilot > 0 ? pilot : null) is not { } pending)
                return;
            Volatile.Write(ref _abyssReportPending, true);
            if (!_settings.TryStartEngineWork(async ct =>
            {
                try
                {
                    var run = pending.Run;
                    var who = _me.Characters.FirstOrDefault(c => c.CharacterId == pending.Pilot);
                    var sde = fix.Sde ?? await CharacterDataService.TryReadAsync(() => _sdeService.GetCurrentAsync(ct), ct);
                    var cargo = run.Report!.Cargo.Status == "pending"
                        ? await AbyssCargoReport.ReadAsync(run, _me, who, sde, _time, ct) : run.Report.Cargo;
                    var rooms = await AbyssReportModel.CompareAsync(run, _sdeService, _dogma, sde, ct);
                    history.SaveReportDetails(pending.Pilot, run, cargo, rooms);
                }
                finally { Volatile.Write(ref _abyssReportPending, false); }
            }, _logger))
                Volatile.Write(ref _abyssReportPending, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _logger.LogWarning(ex, "Abyss run history could not be saved"); }
    }

    private void CaptureAbyssFit(long characterId, DateTime started)
    {
        var history = _abyss;
        if (_dogma is null || history is null || Now - started > AbyssCargoReport.EntryWindow) return;
        _settings.TryStartEngineWork(async ct =>
        {
            var active = history.ForCapture(characterId, started);
            if (active is null) return;
            var prepare = await new FitAnalysisService(_dogma, _sdeService, _me).PrepareAsync(
                new FitAnalysisRequest("current", "mine", [0, 0, 0, 0],
                    TacticalMode: active.Mode, Character: characterId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                requireLogin: true, ct);
            var context = await prepare("current");
            if (context.Unknown.Count == 0 && context.Fit.Modules.Count > 0 &&
                Now - started <= AbyssCargoReport.EntryWindow && AbyssHistory.Trace(context.Sde, context.Fit.ShipTypeId) is { } trace)
            {
                var loadout = AbyssLoadout.Capture(context, context.BuildChosen(context.Fit), trace);
                if (!context.Fit.HasChargeDataAfter(started, Now))
                    loadout = loadout with { ChargeSnapshotAt = null };
                history.SaveFit(characterId, started, loadout);
            }
        }, _logger);
    }

    private PilotFix FixFor(long characterId) => _pilot is PilotTracker tracker
        ? tracker.FixFor(characterId)
        : _pilot.Now.Who?.CharacterId == characterId ? _pilot.Now : PilotFix.Unknown;

    // ReadGamelogs holds this same pilot guard for the entire poll, including log rotation.
    // Taking the run snapshot here avoids seeing an entry that a later file in the poll closes.
    internal AbyssHudState HudState(DateTime now) => _pilot is PilotTracker tracker
        ? tracker.ForCharacter(null, fix => ReadHudState(fix, now)) : ReadHudState(_pilot.Now, now);

    private AbyssHudState ReadHudState(PilotFix fix, DateTime now)
    {
        var config = _settings.Current;
        if (_abyss is null || !_settings.Ownership.Active || !config.Enabled || !config.AbyssHudSampling)
            return default;
        AbyssHudPilot? pilot = null;
        if (fix.Who is { } who)
        {
            if (config.Character is null || string.Equals(config.Character, who.Name, StringComparison.OrdinalIgnoreCase))
                pilot = new(who.CharacterId, who.Name, who.GrantId);
        }
        else if (config.Character is null && Interlocked.Read(ref _localLogPilot) is > 0 and var id &&
            Volatile.Read(ref _localLogListener) is { } listener)
            pilot = new(id, listener, null);
        return _abyss.HudState(pilot, now);
    }

    private bool IsFollowed(long characterId)
        => (_pilot.Now.Who?.CharacterId ?? (_settings.Current.Character is null ? Interlocked.Read(ref _localLogPilot) : 0)) == characterId;

    private PilotSession SessionOf(long characterId)
    {
        lock (_sessions)
        {
            if (!_sessions.TryGetValue(characterId, out var s))
                _sessions[characterId] = s = new PilotSession();
            return s;
        }
    }

    private void HandleSessionEvents(long characterId, List<PilotSession.Event> events, CancellationToken stop)
    {
        var followed = IsFollowed(characterId);
        var fix = FixFor(characterId);
        foreach (var e in events)
            try { HandleSessionEvent(characterId, e, fix, followed); }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                // ESI or zKillboard having a bad moment must not stop the log loop (it would drop lines)
                _logger.LogWarning(ex, "Session event {Kind} failed", e.Kind);
            }
    }

    private void HandleSessionEvent(long characterId, PilotSession.Event e, PilotFix fix, bool followed)
    {
        if (fix.Who is not null && e.AutopilotAt is { } at
            && _routes?.ObserveAutopilot(characterId, e.Kind == "autopilot_on", e.WaypointReached, at) == true) return;
        if (e.Kind is "jumped" or "docked" or "undocked")
            _routes?.ResetAutopilot(characterId, forgetState: e.Kind != "jumped");
        switch (e.Kind)
        {
            case "jumped" or "undocked" when (followed || fix.Who is not null) && e.Move is { } move && fix.Sde is { } sde:
                if (sde.SystemByName.TryGetValue(move.To, out var systemId))
                {
                    var from = move.From is { } name && sde.SystemByName.TryGetValue(name, out var source) ? source : (long?)null;
                    _position.MovedByLog(fix.Who?.CharacterId, systemId, from, move.At, undocked: e.Kind == "undocked");
                }
                if (e.Kind == "undocked")
                {
                    if (!sde.SystemByName.ContainsKey(move.To))
                        _position.PhaseByLog(fix.Who?.CharacterId, docked: false, move.At);
                    if (followed) _briefing.Undocked(characterId);
                    if (fix.Who is { } who)
                        _settings.TryStartEngineWork(ct => RefreshShipProfileAsync(ct, force: true, who,
                            undockedAt: move.At), _logger);
                }
                break;
            case "docked" when (followed || fix.Who is not null) && e.DockedAt is { } dockedAt:
                _position.PhaseByLog(fix.Who?.CharacterId, docked: true, dockedAt, SessionOf(characterId).System);
                break;
            case "arrived" when followed:
                _alerts.Raise(1, "system", e.Text, "Destination reached.", facts: new AlertFacts("nav.arrived", Subject: SessionOf(characterId).System, CharacterId: fix.Who?.CharacterId));
                break;
            case "session" when e.Session is { } report:
                var usual = _history.UsualIskPerHour(characterId);
                _history.AddSession(characterId, report);
                if (followed)
                {
                    _alerts.Raise(1, "session", SessionText(report), PilotSession.Speak(report, usual),
                        facts: new AlertFacts("session.report", Subject: report.StartSystem, Payload: new
                        {
                            start = report.Start, end = report.End, bounty_isk = Math.Round(report.BountyIsk), isk_per_hour = report.IskPerHour is { } iph ? Math.Round(iph) : (double?)null,
                            usual_isk_per_hour = usual is { } u ? Math.Round(u) : (double?)null, damage_taken = report.DamageTaken, damage_dealt = report.DamageDealt,
                            jumps = report.Jumps, ore_units = report.OreUnits
                        }));
                }
                break;
        }
    }

    private static string SessionText(PilotSession.Report r)
        => $"Session {r.Start:HH:mm}-{r.End:HH:mm} UTC: {PilotSession.Millions(r.BountyIsk)} bounties" +
           (r.IskPerHour is { } h ? $" ({PilotSession.Millions(h)}/h)" : "") +
           $", damage taken {r.DamageTaken:N0}, dealt {r.DamageDealt:N0}, {r.Jumps} jumps" +
           (r.OreUnits > 0 ? $", {r.OreUnits:N0} ore units" : "") + ".";
}
