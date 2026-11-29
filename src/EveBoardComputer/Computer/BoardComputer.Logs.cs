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

/// <summary>Board computer: intel channels and the combat log (local game logs).</summary>
public sealed partial class BoardComputer
{
    // ---- chat intel ----

    private sealed class Tail
    {
        public long Offset;
        public string? Channel;
        public string? Listener;
    }

    // Chat and combat loops run concurrently
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Tail> _tails = new(StringComparer.OrdinalIgnoreCase);

    private async Task ChatLoop(CancellationToken stop)
    {
        using var follower = new LogFollower(Path.Combine(_logs.Root, "Chatlogs"));
        var added = new List<LogFollower.Tracked>();
        var dropped = new List<string>();
        while (!stop.IsCancellationRequested)
        {
            var client = _client.Running(DateTime.UtcNow);
            await Task.Delay(client ? TimeSpan.FromSeconds(1.5) : Cadence.PausedLogPoll, stop);
            // No client: nobody writes chat logs, so nothing to read (resumes within seconds of a start)
            if (!client || !_config.Enabled || !_config.ChatIntel || _sde is null)
                continue;
            var now = DateTime.UtcNow;
            added.Clear(); dropped.Clear();
            var files = follower.Poll(now, added, dropped);
            foreach (var path in dropped) _tails.TryRemove(path, out _);
            foreach (var t in added)
            {
                if (_tails.ContainsKey(t.File.FullName)) continue;
                var info = _logs.Describe(t.File, LogKind.Chat);
                // Start at the end: only new messages matter (a channel joined just now: from its start)
                _tails[t.File.FullName] = new Tail { Offset = t.FromStart ? 0 : t.File.Length, Channel = info.Channel, Listener = info.Listener };
            }
            var channels = _config.IntelChannels;
            foreach (var t in files)
            {
                if (!_tails.TryGetValue(t.File.FullName, out var tail))
                    continue;
                if (tail.Channel is null)
                {
                    // Seen the moment it was created, before EVE wrote the header: read it once it has grown
                    t.File.Refresh();
                    if (!LogFollower.Grew(t, now)) continue;
                    var info = _logs.Describe(t.File, LogKind.Chat);
                    (tail.Channel, tail.Listener) = (info.Channel, info.Listener);
                }
                if (tail.Channel is null || !channels.Any(c => tail.Channel.Contains(c, StringComparison.OrdinalIgnoreCase)))
                    continue;
                foreach (var line in ReadNew(t.File, tail, Encoding.Unicode))
                    HandleIntel(tail.Channel, line);
                LogFollower.Grew(t, now);
            }
        }
    }

    /// <summary>New complete lines since the last read (UTF-16 chat logs or UTF-8 game logs).</summary>
    private static IEnumerable<string> ReadNew(FileInfo file, Tail tail, Encoding encoding)
    {
        file.Refresh();
        if (!file.Exists)
            return []; // deleted since the last folder listing; the next listing drops it
        if (file.Length < tail.Offset)
            tail.Offset = 0; // file was replaced
        if (file.Length == tail.Offset)
            return [];
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(tail.Offset, SeekOrigin.Begin);
        var buffer = new byte[file.Length - tail.Offset];
        var read = stream.Read(buffer, 0, buffer.Length);
        if (encoding is UnicodeEncoding && read % 2 == 1)
            read--;
        var text = encoding.GetString(buffer, 0, read);
        var lastNewline = text.LastIndexOf('\n');
        if (lastNewline < 0)
            return [];
        var complete = text[..(lastNewline + 1)];
        tail.Offset += encoding.GetByteCount(complete);
        return complete.Split('\n').Select(l => l.Replace("﻿", "").Trim()).Where(l => l.Length > 0).ToList();
    }

    private void HandleIntel(string channel, string line)
    {
        var m = ChatLine().Match(line);
        if (!m.Success || _sde is null)
            return;
        var speaker = m.Groups[1].Value.Trim();
        var message = EveLogService.StripTags(m.Groups[2].Value);
        if (speaker == "EVE System")
            return;
        var near = _near;
        var systems = FindSystems(message).Where(near.ContainsKey).Distinct().ToList();
        if (systems.Count == 0)
            return;
        var nearest = systems.OrderBy(s => near[s]).First();
        var jumps = near[nearest];
        var name = _sde.Systems[nearest].Name;
        var clear = ClearWords().IsMatch(message);
        var where = jumps == 0 ? "in your system" : $"{jumps} {(jumps == 1 ? "jump" : "jumps")} out";
        var text = $"{channel}: {name} ({where}) — {speaker}: {(message.Length > 140 ? message[..140] + "…" : message)}";
        var priority = clear ? 0 : jumps == 0 ? 2 : jumps <= 2 ? 1 : 0;
        var speech = clear ? $"{name} reported clear." : $"Intel. {name}, {where}.";
        Raise(priority, "intel", text, speech, key: $"intel:{nearest}:{clear}", cooldown: TimeSpan.FromSeconds(45));
    }

    /// <summary>System names mentioned in a message (1–3 word names, any case).</summary>
    internal IEnumerable<long> FindSystems(string message)
    {
        if (_sde is null)
            yield break;
        var words = Word().Matches(message).Select(w => w.Value).ToList();
        for (var i = 0; i < words.Count; i++)
            for (var n = 3; n >= 1; n--)
            {
                if (i + n > words.Count) continue;
                var candidate = string.Join(' ', words.Skip(i).Take(n));
                if (candidate.Length >= 3 && _sde.SystemByName.TryGetValue(candidate, out var id))
                {
                    yield return id;
                    break;
                }
            }
    }

    [GeneratedRegex(@"^\[\s*[\d\. :]+\]\s*(.+?)\s>\s(.*)$")]
    private static partial Regex ChatLine();

    [GeneratedRegex(@"\b(clr|clear|cleared|nv|no visual)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClearWords();

    [GeneratedRegex(@"[A-Za-z0-9][A-Za-z0-9\-]*")]
    private static partial Regex Word();

    // ---- game log: pilot state, session meter, tackle warnings ----

    private readonly Dictionary<long, PilotSession> _sessions = [];

    /// <summary>The followed pilot's live state from the game log (null before any log line).</summary>
    public PilotSession? Session
    {
        get
        {
            lock (_sessions)
                return _who is { } w && _sessions.TryGetValue(w.CharacterId, out var s) ? s : _sessions.Values.OrderByDescending(x => x.LastLine).FirstOrDefault();
        }
    }

    private async Task GamelogLoop(CancellationToken stop)
    {
        using var follower = new LogFollower(Path.Combine(_logs.Root, "Gamelogs"));
        var added = new List<LogFollower.Tracked>();
        var dropped = new List<string>();
        while (!stop.IsCancellationRequested)
        {
            // Four reads a second during a fight (log line → spoken call well under a second), else one;
            // without a client nothing is written: only idle sessions are ended, every few seconds
            var client = _client.Running(DateTime.UtcNow);
            await Task.Delay(Cadence.LogPoll(_fight.Active(DateTime.UtcNow), client), stop);
            if (_config.Enabled && client)
                await ReadGamelogs(follower, added, dropped, stop);
            List<(long, List<PilotSession.Event>)> idle;
            lock (_sessions)
                idle = _sessions.Select(kv => (kv.Key, kv.Value.Tick(DateTime.UtcNow))).ToList();
            foreach (var (id, events) in idle)
                await HandleSessionEvents(id, events, stop);
            if (Session is { } current && current.InCombat(DateTime.UtcNow))
                _lastCombat = current.LastCombat > _lastCombat ? current.LastCombat : _lastCombat;
        }
    }

    private async Task ReadGamelogs(LogFollower follower, List<LogFollower.Tracked> added, List<string> dropped, CancellationToken stop)
    {
        var now = DateTime.UtcNow;
        added.Clear(); dropped.Clear();
        var files = follower.Poll(now, added, dropped);
        foreach (var path in dropped) _tails.TryRemove(path, out _);
        foreach (var t in added)
        {
            if (_tails.ContainsKey(t.File.FullName)) continue;
            // Start at the end; a log created since the last look (a login) from its start
            _tails[t.File.FullName] = new Tail { Offset = t.FromStart ? 0 : t.File.Length };
            if (t.FromStart) CheckOnlineSoon();
        }
        foreach (var t in files)
        {
            if (!_tails.TryGetValue(t.File.FullName, out var tail))
                continue;
            var file = t.File;
            var characterId = CharacterOf(file.Name);
            var followed = _who is null || characterId is null || characterId == _who.CharacterId;
            // Combat lines first, for the whole batch: a jump or undock in the same batch must
            // never delay a scram warning behind network calls
            var events = new List<PilotSession.Event>();
            foreach (var raw in ReadNew(file, tail, Encoding.UTF8))
            {
                if (_config.CombatAlerts && followed)
                    HandleCombat(EveLogService.StripTags(raw));
                if (characterId is not null)
                    events.AddRange(SessionOf(characterId.Value).Feed(raw));
            }
            LogFollower.Grew(t, now);
            if (characterId is { } id && events.Count > 0)
                await HandleSessionEvents(id, events, stop);
        }
        // Advice held back by the throttle (kill order, capacitor) is due now even without a new line
        if (_config.CombatAlerts)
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
        var followed = _who is null || _who.CharacterId == characterId;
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
        {
            switch (e.Kind)
            {
                case "jumped" or "undocked" when followed && _sde is not null:
                    // Instant system change from the log (the ESI location poll confirms later)
                    if (SessionOf(characterId).System is { } name && _sde.SystemByName.TryGetValue(name, out var systemId) && systemId != _systemId)
                    {
                        var first = _systemId == 0;
                        _systemId = systemId;
                        _systemFromLogAt = DateTime.UtcNow;
                        _near = Galaxy.Distances(_sde, _systemId, Math.Clamp(_config.Radius, 0, 30), false);
                        if (!first || e.Kind == "undocked")
                            await ReportSystem(stop);
                    }
                    if (e.Kind == "undocked")
                    {
                        await UndockBriefing(characterId, stop);
                        _ = RefreshShipProfileAsync(stop, force: true); // the ship may have been refitted while docked
                    }
                    break;
                case "arrived" when followed:
                    Raise(1, "system", e.Text, "Destination reached.");
                    break;
                case "session" when e.Session is { } report:
                    var usual = _history.UsualIskPerHour(characterId);
                    _history.AddSession(characterId, report);
                    if (followed)
                    {
                        var coach = e.Review is { } rv ? FightCoach.Spoken(rv) : null;
                        Raise(1, "session", SessionText(report) + (e.Review is { Advice.Count: > 0 } r2 ? " " + string.Join(" ", r2.Advice) : ""),
                            PilotSession.Speak(report, usual) + (coach is null ? "" : " " + coach));
                    }
                    break;
            }
        }
    }

    private static string SessionText(PilotSession.Report r)
        => $"Session {r.Start:HH:mm}-{r.End:HH:mm} UTC: {PilotSession.Millions(r.BountyIsk)} bounties" +
           (r.IskPerHour is { } h ? $" ({PilotSession.Millions(h)}/h)" : "") +
           $", damage taken {r.DamageTaken:N0}, dealt {r.DamageDealt:N0}, {r.Jumps} jumps" +
           (r.OreUnits > 0 ? $", {r.OreUnits:N0} ore units" : "") + ".";

    // ---- the fight (flight assistant phase A) ----

    private readonly FightState _fight = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string), (DateTime At, string Spoken, string Text)> _duels = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string), byte> _duelsRunning = new();
    private readonly SemaphoreSlim _duelGate = new(2);
    private bool _duelHooked;

    /// <summary>
    /// A player engaged: work out the duel (their likely fits against this ship) and say it,
    /// a few seconds after "Player. Comet." Cached per pilot and hull for 30 minutes.
    /// </summary>
    private void OnPlayerSeen(string pilot, string? ship)
    {
        if (ship is null || _dogma is null || _who is not { } who) return;
        if (!_duelsRunning.TryAdd((pilot, ship), 0)) return; // already being worked out
        _ = Task.Run(async () =>
        {
            await _duelGate.WaitAsync();
            try
            {
                if (!_duels.TryGetValue((pilot, ship), out var d) || DateTime.UtcNow - d.At > TimeSpan.FromMinutes(30))
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    var r = await Tools.DuelTools.RunAsync(_dogma, _sdeService, _me, _me.Search, new GameplayService(_me.Client), _zkill, pilot, ship, 3, who.Name, cts.Token);
                    if (r.Fits.Count == 0) return;
                    var f = r.Fits[0];
                    d = (DateTime.UtcNow, $"{ship}: {r.Spoken}",
                        $"Duel vs {pilot} ({r.Ship}): {r.Verdict} Best case for them: they kill you in {(double.IsInfinity(r.Fits.Min(x => x.TheyKillMeS)) ? "never" : $"{r.Fits.Min(x => x.TheyKillMeS):0} s")}, you kill them in {(double.IsInfinity(r.Fits.Max(x => x.IKillThemS)) ? "never" : $"{r.Fits.Max(x => x.IKillThemS):0} s")} (paper numbers, their skills all V).");
                    _duels[(pilot, ship)] = d;
                }
                if (_fight.Active(DateTime.UtcNow))
                    Raise(2, "combat", d.Text, d.Spoken, key: $"duel:{pilot}", cooldown: TimeSpan.FromMinutes(5));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Duel verdict for {Pilot} failed", pilot);
            }
            finally
            {
                _duelGate.Release();
                _duelsRunning.TryRemove((pilot, ship), out _);
            }
        });
    }

    /// <summary>The live fight rebuilt from the combat log.</summary>
    public FightState Fight => _fight;

    private void HandleCombat(string line)
    {
        if (!_duelHooked)
        {
            _fight.PlayerSeen += OnPlayerSeen;
            _duelHooked = true;
        }
        List<FightState.Call> calls;
        lock (_fight)
            calls = _fight.Feed(line, DateTime.UtcNow);
        RaiseFightCalls(calls);
    }

    /// <summary>Advice the throttle held back (see <see cref="FightState.Tick"/>).</summary>
    private void TickFight()
    {
        List<FightState.Call> calls;
        lock (_fight)
            calls = _fight.Tick(DateTime.UtcNow);
        RaiseFightCalls(calls);
    }

    private void RaiseFightCalls(List<FightState.Call> calls)
    {
        foreach (var c in calls)
            Raise(c.Priority, "combat", c.Text, c.Speech, key: $"fight:{c.Speech}", cooldown: TimeSpan.FromSeconds(c.Priority >= 2 ? 15 : 30));
    }

    /// <summary>Pilot input ("armor sixty", "rep on") or a measured reading pins the HP estimate.</summary>
    public void FightAnchor(double? shield, double? armor, double? hull, string source)
    {
        lock (_fight) _fight.Anchor(DateTime.UtcNow, shield, armor, hull, source);
    }

    /// <summary>Fly this mission: its waves and triggers feed the fight calls.</summary>
    public void FightMission(string title, List<FightState.MissionWave>? waves) => _fight.SetMission(title, waves);

    public void FightRepairer(bool running)
    {
        lock (_fight) _fight.Repairer(DateTime.UtcNow, running);
    }

    public object FightSnapshot()
    {
        lock (_fight) return _fight.Snapshot(DateTime.UtcNow);
    }

    private static readonly JsonSerializerOptions SnapshotJson = new() { PropertyNamingPolicy = null };
    private readonly object _sharedFightLock = new();
    private (DateTime At, string? Json) _sharedFight;

    /// <summary>
    /// The fight snapshot as JSON, built at most about once a second and shared by every live web
    /// stream (each phone or browser tab used to build and serialize its own).
    /// </summary>
    public string SharedFightJson()
    {
        var now = DateTime.UtcNow;
        lock (_sharedFightLock)
        {
            if (_sharedFight.Json is null || FightSnapshotStale(_sharedFight.At, now))
                _sharedFight = (now, JsonSerializer.Serialize(FightSnapshot(), SnapshotJson));
            return _sharedFight.Json;
        }
    }

    /// <summary>Streams tick once a second each, out of step: a snapshot younger than 0.9 s is still current.</summary>
    internal static bool FightSnapshotStale(DateTime builtAt, DateTime now) => now - builtAt >= TimeSpan.FromMilliseconds(900) || now < builtAt;

    private DateTime _profileAt = DateTime.MinValue;

    /// <summary>The flown ship through the fitting engine (raw HP per layer, repairs, align), refreshed every 15 minutes.</summary>
    private async Task RefreshShipProfileAsync(CancellationToken stop, bool force = false)
    {
        if (_dogma is null || _who is null || (!force && DateTime.UtcNow - _profileAt < TimeSpan.FromMinutes(15))) return;
        _profileAt = DateTime.UtcNow;
        try
        {
            var json = await Tools.FitTools.FitStatsTool(_dogma, _sdeService, _me, "current", "mine", character: _who.Name, ct: stop);
            if (!json.StartsWith('{')) return;
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var fit = doc.RootElement.GetProperty("fit");
            var stats = fit.GetProperty("stats");
            var tank = stats.GetProperty("tank");
            double Layer(string name) => tank.GetProperty("layers").EnumerateArray().First(l => l.GetProperty("layer").GetString() == name).GetProperty("hp").GetDouble();
            double Opt(string name) => tank.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetDouble() : 0;
            var nav = stats.GetProperty("navigation");
            var align = nav.TryGetProperty("align_with_prop_s", out var ap) && ap.ValueKind == System.Text.Json.JsonValueKind.Number ? ap.GetDouble() : nav.GetProperty("align_time_s").GetDouble();
            var name = fit.TryGetProperty("name", out var n) ? n.GetString() ?? "ship" : "ship";
            var cap = stats.GetProperty("capacitor");
            double CapOpt(string n2) => cap.TryGetProperty(n2, out var v2) && v2.ValueKind == System.Text.Json.JsonValueKind.Number ? v2.GetDouble() : 0;
            var byType = stats.GetProperty("damage").GetProperty("by_type_dps");
            var mixRaw = new[] { "em", "thermal", "kinetic", "explosive" }.Select(t => byType.GetProperty(t).GetDouble()).ToArray();
            var mix = mixRaw.Sum() > 0 ? mixRaw.Select(x => x / mixRaw.Sum()).ToArray() : null;
            var profile = new FightState.ShipProfile(name, Layer("shield"), Layer("armor"), Layer("hull"), Opt("armor_rep_hp_per_s"), Opt("shield_boost_hp_per_s"), align,
                CapOpt("capacity"), CapOpt("recharge_s"), CapOpt("usage_per_s"), mix);
            lock (_fight) _fight.Ship = profile;
            _logger.LogInformation("Fight profile: {Ship} {Shield}/{Armor}/{Hull} HP, reps {Rep}/s, align {Align}s", profile.Ship, profile.Shield, profile.Armor, profile.Hull, profile.ArmorRepPerSecond + profile.ShieldRepPerSecond, profile.AlignSeconds);
        }
        catch (Exception ex) when (ex is Esi.EsiApiException or HttpRequestException or ArgumentException or InvalidOperationException or KeyNotFoundException or System.Text.Json.JsonException or Auth.SsoException)
        {
            _logger.LogDebug(ex, "Fight profile not refreshed");
        }
    }
}
