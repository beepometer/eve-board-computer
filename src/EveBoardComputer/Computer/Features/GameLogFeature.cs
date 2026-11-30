using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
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

    private readonly Dictionary<long, PilotSession> _sessions = [];
    private long _localLogPilot;
    private string? _combatLog;
    private int _prepared;

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public GameLogFeature(ILogSources sources, SettingsStore settings, AlertBus alerts, IPilotContext pilot, PositionFeature position,
        BriefingFeature briefing, HistoryStore history, SpeechService speech, EveClientProbe client, SdeService sdeService,
        CharacterDataService me, ZkillClient zkill, ILogger<GameLogFeature> logger, Dogma.DogmaService? dogma = null, NpcCatalogStore? npcs = null, TimeProvider? time = null,
        ScanMemory? scans = null)
    {
        _scans = scans;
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
        if (pilot is PilotTracker tracker) tracker.CharacterChanged += ResetFollowedFight;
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

    /// <summary>NPC stats for the fight assistant (built once per static-data version, then a quick load; reloaded after an update; loaded on first combat).</summary>
    private void PrepareNpcs(CancellationToken stop)
    {
        if (Interlocked.Exchange(ref _prepared, 1) == 1) return;
        lock (_fight) _fight.Npcs = name => _npcs.Ready(ScheduleCatalog)?.Find(name);
        // The catalog itself loads in the background on the first combat line (HandleCombat), so start-up does not pay for it
    }

    private bool ScheduleCatalog(Action load) => _settings.TryStartEngineWork(_ =>
    {
        load();
        return Task.CompletedTask;
    }, _logger);

    public async Task RunAsync(CancellationToken stop)
    {
        PrepareNpcs(stop);
        while (!stop.IsCancellationRequested)
        {
            // Four reads a second during a fight (log line → spoken call well under a second), else one;
            // without a client nothing is written: only idle sessions are ended, every few seconds
            var client = _client.Running(Now);
            await Task.Delay(Cadence.LogPoll(_fight.Active(Now), client), _time, stop);
            await StepAsync(client, stop);
        }
    }

    /// <summary>One round: read the game logs (with a client running), end idle sessions, note combat for the speech.</summary>
    internal Task StepAsync(bool clientRunning, CancellationToken stop)
    {
        if (_settings.Current.Enabled && clientRunning)
            ReadGamelogs(stop);
        else
            _fight.ObserveLogCoverage(Now, gap: true);
        List<(long, List<PilotSession.Event>)> idle;
        lock (_sessions)
            idle = _sessions.Select(kv => (kv.Key, kv.Value.Tick(Now))).ToList();
        foreach (var (id, events) in idle)
            HandleSessionEvents(id, events, stop);
        if (Session is { } current && current.InCombat(Now))
            _speech.NoteCombat(current.LastCombat);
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
            tracker.ForCharacter(null, fix => { Process(fix); return true; });
        else
            Process(_pilot.Now);

        void Process(PilotFix fix)
        {
            var gap = !_settings.Current.CombatAlerts || _combatLog is { } previous &&
                read.Available?.Contains(previous) == false;
            _fight.ObserveLogCoverage(now, gap);
            foreach (var file in read.Lines)
            {
                if (EveLogService.GameLogCharacterId(file.File.Name) is not { } characterId) continue;
                var session = SessionOf(characterId);
                if (fix.Who is null && _settings.Current.Character is null)
                    Interlocked.CompareExchange(ref _localLogPilot, characterId, 0);
                var followed = IsFollowed(characterId);
                var listener = file.File.Listener ?? (fix.Who is { } who && who.CharacterId == characterId ? who.Name : null);
                var events = new List<PilotSession.Event>();
                var initialSystem = followed && session.System is null
                    ? file.Lines.Select(PilotSession.JumpOrigin).FirstOrDefault(name => name is not null) : null;
                // Combat lines first so a jump or undock cannot hold up a scramble warning.
                foreach (var raw in file.Lines)
                {
                    var lastCombat = session.LastCombat;
                    var lineEvents = session.Feed(raw, listener);
                    events.AddRange(lineEvents);
                    if (_settings.Current.CombatAlerts && followed)
                    {
                        HandleCombat(EveLogService.StripTags(raw), characterId, session.Latest, initialSystem, listener);
                        if (session.LastCombat > lastCombat) _combatLog = file.File.Name;
                    }
                    if (followed && lineEvents.FirstOrDefault(e => e.Kind is "jumped" or "docked") is { } boundary)
                        SealFight(boundary.DockedAt);
                }
                if (events.Count > 0)
                    HandleSessionEvents(characterId, events, stop);
            }
            if (gap) _fight.ObserveLogCoverage(now, gap: true);
            if (_settings.Current.CombatAlerts)
                TickFight();
        }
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
        foreach (var e in events)
            try { HandleSessionEvent(characterId, e, followed, stop); }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                // ESI or zKillboard having a bad moment must not stop the log loop (it would drop lines)
                _logger.LogWarning(ex, "Session event {Kind} failed", e.Kind);
            }
    }

    private void HandleSessionEvent(long characterId, PilotSession.Event e, bool followed, CancellationToken stop)
    {
        switch (e.Kind)
        {
            case "jumped" or "undocked" when followed && e.Move is { } move && _pilot.Now.Sde is { } sde:
                if (sde.SystemByName.TryGetValue(move.To, out var systemId))
                {
                    var from = move.From is { } name && sde.SystemByName.TryGetValue(name, out var source) ? source : (long?)null;
                    _position.MovedByLog(systemId, from, move.At, undocked: e.Kind == "undocked");
                }
                if (e.Kind == "undocked")
                {
                    if (!sde.SystemByName.ContainsKey(move.To))
                        _position.PhaseByLog(characterId, docked: false, move.At);
                    _briefing.Undocked(characterId);
                    _settings.TryStartEngineWork(ct => RefreshShipProfileAsync(ct, force: true), _logger);
                }
                break;
            case "docked" when followed && e.DockedAt is { } dockedAt:
                _position.PhaseByLog(characterId, docked: true, dockedAt, SessionOf(characterId).System);
                break;
            case "arrived" when followed:
                _alerts.Raise(1, "system", e.Text, "Destination reached.", facts: new AlertFacts("nav.arrived", Subject: SessionOf(characterId).System));
                break;
            case "session" when e.Session is { } report:
                var usual = _history.UsualIskPerHour(characterId);
                _history.AddSession(characterId, report);
                if (followed)
                {
                    var coach = e.Review is { } rv ? FightCoach.Spoken(rv) : null;
                    _alerts.Raise(1, "session", SessionText(report) + (e.Review is { Advice.Count: > 0 } r2 ? " " + string.Join(" ", r2.Advice) : ""),
                        PilotSession.Speak(report, usual) + (coach is null ? "" : " " + coach),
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
