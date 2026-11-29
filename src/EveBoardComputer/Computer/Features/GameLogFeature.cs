using System.Text;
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
    private readonly EveLogService _logs;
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

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LogTail> _tails = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, PilotSession> _sessions = [];
    private int _prepared;

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public GameLogFeature(EveLogService logs, SettingsStore settings, AlertBus alerts, IPilotContext pilot, PositionFeature position,
        BriefingFeature briefing, HistoryStore history, SpeechService speech, EveClientProbe client, SdeService sdeService,
        CharacterDataService me, ZkillClient zkill, ILogger<GameLogFeature> logger, Dogma.DogmaService? dogma = null, NpcCatalogStore? npcs = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _logs = logs;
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
    }

    public string Name => "gamelog";

    /// <summary>The followed pilot's live state from the game log (null before any log line).</summary>
    public PilotSession? Session
    {
        get
        {
            var who = _pilot.Now.Who;
            lock (_sessions)
                return who is { } w && _sessions.TryGetValue(w.CharacterId, out var s) ? s : _sessions.Values.OrderByDescending(x => x.LastLine).FirstOrDefault();
        }
    }

    /// <summary>NPC stats for the fight assistant (built once per static-data version, then a quick load; reloaded after an update).</summary>
    private void PrepareNpcs(CancellationToken stop)
    {
        if (Interlocked.Exchange(ref _prepared, 1) == 1) return;
        lock (_fight) _fight.Npcs = _npcs.Find;
        _ = Task.Run(() =>
        {
            try
            {
                if (_npcs.Catalog is { } catalog)
                    _logger.LogInformation("NPC catalog: {Count} NPCs", catalog.ByName.Count);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or NullReferenceException)
            {
                _logger.LogWarning(ex, "NPC catalog not available");
            }
        }, stop);
    }

    public async Task RunAsync(CancellationToken stop)
    {
        PrepareNpcs(stop);
        using var follower = new LogFollower(Path.Combine(_logs.Root, "Gamelogs"));
        var added = new List<LogFollower.Tracked>();
        var dropped = new List<string>();
        while (!stop.IsCancellationRequested)
        {
            // Four reads a second during a fight (log line → spoken call well under a second), else one;
            // without a client nothing is written: only idle sessions are ended, every few seconds
            var client = _client.Running(Now);
            await Task.Delay(Cadence.LogPoll(_fight.Active(Now), client), _time, stop);
            if (_settings.Current.Enabled && client)
                await ReadGamelogs(follower, added, dropped, stop);
            List<(long, List<PilotSession.Event>)> idle;
            lock (_sessions)
                idle = _sessions.Select(kv => (kv.Key, kv.Value.Tick(Now))).ToList();
            foreach (var (id, events) in idle)
                await HandleSessionEvents(id, events, stop);
            if (Session is { } current && current.InCombat(Now))
                _speech.NoteCombat(current.LastCombat);
        }
    }

    private async Task ReadGamelogs(LogFollower follower, List<LogFollower.Tracked> added, List<string> dropped, CancellationToken stop)
    {
        var now = Now;
        added.Clear(); dropped.Clear();
        var files = follower.Poll(now, added, dropped);
        foreach (var path in dropped) _tails.TryRemove(path, out _);
        foreach (var t in added)
        {
            if (_tails.ContainsKey(t.File.FullName)) continue;
            // Start at the end; a log created since the last look (a login) from its start
            _tails[t.File.FullName] = new LogTail { Offset = t.FromStart ? 0 : t.File.Length };
            if (t.FromStart) _position.CheckOnlineSoon();
        }
        foreach (var t in files)
        {
            if (!_tails.TryGetValue(t.File.FullName, out var tail))
                continue;
            var file = t.File;
            var characterId = CharacterOf(file.Name);
            var who = _pilot.Now.Who;
            var followed = who is null || characterId is null || characterId == who.CharacterId;
            // Combat lines first, for the whole batch: a jump or undock in the same batch must
            // never delay a scram warning behind network calls
            var events = new List<PilotSession.Event>();
            foreach (var raw in LogTail.ReadNew(file, tail, Encoding.UTF8))
            {
                if (_settings.Current.CombatAlerts && followed)
                    HandleCombat(EveLogService.StripTags(raw));
                if (characterId is not null)
                    events.AddRange(SessionOf(characterId.Value).Feed(raw));
            }
            LogFollower.Grew(t, now);
            if (characterId is { } id && events.Count > 0)
                await HandleSessionEvents(id, events, stop);
        }
        // Advice held back by the throttle (kill order, capacitor) is due now even without a new line
        if (_settings.Current.CombatAlerts)
            TickFight();
    }

    private PilotSession SessionOf(long characterId)
    {
        lock (_sessions)
        {
            if (!_sessions.TryGetValue(characterId, out var s))
                _sessions[characterId] = s = new PilotSession();
            return s;
        }
    }

    /// <summary>"20261128_230352_90000001.txt" → 90000001.</summary>
    internal static long? CharacterOf(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var i = stem.LastIndexOf('_');
        return i > 0 && stem.Count(c => c == '_') >= 2 && long.TryParse(stem[(i + 1)..], out var id) ? id : null;
    }

    private async Task HandleSessionEvents(long characterId, List<PilotSession.Event> events, CancellationToken stop)
    {
        var who = _pilot.Now.Who;
        var followed = who is null || who.CharacterId == characterId;
        foreach (var e in events)
            try { await HandleSessionEvent(characterId, e, followed, stop); }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                // ESI or zKillboard having a bad moment must not stop the log loop (it would drop lines)
                _logger.LogWarning(ex, "Session event {Kind} failed", e.Kind);
            }
    }

    private async Task HandleSessionEvent(long characterId, PilotSession.Event e, bool followed, CancellationToken stop)
    {
        switch (e.Kind)
        {
            case "jumped" or "undocked" when followed && _pilot.Now.Sde is { } sde:
                // Instant system change from the log (the ESI location poll confirms later)
                if (SessionOf(characterId).System is { } name && sde.SystemByName.TryGetValue(name, out var systemId)
                    && _position.MovedByLog(systemId) is { Changed: true } moved)
                {
                    if (!moved.First || e.Kind == "undocked")
                        await _position.ReportSystem(stop);
                }
                if (e.Kind == "undocked")
                {
                    _briefing.Undocked(characterId);
                    _ = RefreshShipProfileAsync(stop, force: true); // the ship may have been refitted while docked
                }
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
