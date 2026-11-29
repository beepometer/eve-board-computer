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

/// <summary>Board computer settings, saved to computer.json in the data folder.</summary>
public sealed class ComputerConfig
{
    public bool Enabled { get; set; } = true;
    public bool Voice { get; set; } = true;
    /// <summary>-10 (slow) … 10 (fast).</summary>
    public int VoiceRate { get; set; } = 0;
    /// <summary>Windows voice name (null = best installed).</summary>
    public string? VoiceName { get; set; }
    /// <summary>"windows" (built-in voices) or "piper" (local neural voice; opt-in).</summary>
    public string VoiceEngine { get; set; } = "windows";
    public string PiperVoice { get; set; } = "en_GB-jenny_dioco-medium";
    /// <summary>Piper folder (piper\piper.exe + voices\*.onnx). Null = <see cref="DataPaths.Piper"/>.</summary>
    public string? PiperPath { get; set; }
    /// <summary>Soft chime before each spoken alert (tone depends on priority).</summary>
    public bool Chimes { get; set; } = true;
    /// <summary>Windows notifications (tray balloons) for urgent alerts.</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>0.05 … 1.0</summary>
    public double Volume { get; set; } = 0.8;
    /// <summary>Alerts at or above this priority are spoken (0 info, 1 notable, 2 urgent).</summary>
    public int SpeakPriority { get; set; } = 1;
    /// <summary>Jumps around the character that count as "near".</summary>
    public int Radius { get; set; } = 5;
    /// <summary>Chat channels treated as intel (substring match, case-insensitive).</summary>
    public List<string> IntelChannels { get; set; } = ["intel"];
    public bool Killfeed { get; set; } = true;
    public bool ChatIntel { get; set; } = true;
    public bool CombatAlerts { get; set; } = true;
    public bool SystemReports { get; set; } = true;
    public bool Watchers { get; set; } = true;
    /// <summary>Character to follow (name); default the only logged-in one.</summary>
    public string? Character { get; set; }
    /// <summary>Your own KOS list: pilot, corporation or alliance names (case-insensitive).</summary>
    public List<string> RedList { get; set; } = [];
}

/// <param name="Url">A link we built ourselves (zKillboard kill), never taken from chat or game text.</param>
public sealed record Alert(DateTime Time, int Priority, string Kind, string Text, string? Url = null);

public sealed class ComputerOptions
{
    public string? DataPath { get; set; }

    public string Folder => string.IsNullOrWhiteSpace(DataPath)
        ? DataPaths.Root
        : DataPath;
}

/// <summary>
/// The board computer: a background service that watches the live killfeed,
/// intel/chat logs, the combat log and the character's state, and turns what
/// matters into spoken and logged alerts. One instance per Windows session
/// speaks (named mutex); others stay passive.
/// </summary>
public sealed partial class BoardComputer : BackgroundService
{
    private readonly EveSsoService _sso;
    private readonly CharacterDataService _me;
    private readonly SdeService _sdeService;
    private readonly EveLogService _logs;
    private readonly ZkillClient _zkill;
    private readonly UniverseService _universe;
    private readonly ILogger<BoardComputer> _logger;
    private readonly ComputerOptions _options;
    private readonly HistoryStore _history;
    private readonly Setup.DataSetup _setup;

    private readonly object _lock = new();
    private readonly LinkedList<Alert> _alerts = new();
    private readonly Channel<(string Text, int Priority, string Kind)> _speech = Channel.CreateUnbounded<(string, int, string)>();
    private readonly Dictionary<string, DateTime> _cooldowns = new();

    private ComputerConfig _config;
    private Mutex? _mutex;
    private bool _active;
    private SdeLite? _sde;
    private StoredCharacter? _who;
    private long _systemId;
    private bool _online;
    // Replaced wholesale on jumps (never mutated): read it once into a local
    private volatile Dictionary<long, int> _near = new();
    private long _killSequence;
    private int _killsSeen;
    private DateTime _started = DateTime.UtcNow;

    public BoardComputer(EveSsoService sso, CharacterDataService me, SdeService sdeService, EveLogService logs, ZkillClient zkill,
        UniverseService universe, ComputerOptions options, HistoryStore history, Setup.DataSetup setup, ILogger<BoardComputer> logger)
    {
        _setup = setup;
        _history = history;
        _sso = sso;
        _me = me;
        _sdeService = sdeService;
        _logs = logs;
        _zkill = zkill;
        _universe = universe;
        _options = options;
        _logger = logger;
        _config = LoadConfig();
        WatchConfig();
    }

    // The tray and Claude's MCP instances share computer.json: reload when another process changes it
    private FileSystemWatcher? _configWatcher;
    private string? _lastWrittenConfig;
    private Timer? _reloadDebounce;

    private void WatchConfig()
    {
        try
        {
            Directory.CreateDirectory(_options.Folder);
            _configWatcher = new FileSystemWatcher(_options.Folder, "computer.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            void Changed(object? _, FileSystemEventArgs __) =>
                (_reloadDebounce ??= new Timer(_ => ReloadConfig())).Change(300, Timeout.Infinite);
            _configWatcher.Changed += Changed;
            _configWatcher.Created += Changed;
            _configWatcher.Renamed += (s, e) => Changed(s, e);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            _logger.LogWarning(ex, "Cannot watch the config file; changes from other instances apply after restart");
        }
    }

    private void ReloadConfig()
    {
        string text;
        try { text = File.ReadAllText(ConfigPath); }
        catch (IOException) { return; }
        lock (_lock)
        {
            if (text == _lastWrittenConfig) return; // our own write
            try { _config = JsonSerializer.Deserialize<ComputerConfig>(text) ?? _config; }
            catch (JsonException) { return; }
            _lastWrittenConfig = text;
        }
        if (_sde is not null && _systemId != 0)
            _near = Galaxy.Distances(_sde, _systemId, Math.Clamp(_config.Radius, 0, 30), false);
        ConfigChanged?.Invoke();
    }

    /// <summary>Raised after settings changed (here or in another process).</summary>
    public event Action? ConfigChanged;

    /// <summary>Raised for every alert (the tray shows urgent ones as Windows notifications).</summary>
    public event Action<Alert>? AlertRaised;

    /// <summary>Compact state for the tray menu.</summary>
    public (bool Active, string? Character, bool Online, string? System, int KillsSeen, string? Setup) Summary =>
        _demo ? (true, "Demo Pilot", true, "Amamake", 1284, null)
              : (_active, _who?.Name, _online, _sde?.Systems.GetValueOrDefault(_systemId)?.Name, _killsSeen, _setup.Progress);

    private bool _demo;

    /// <summary>Screenshots only (--render-ui): sample state and alerts, nothing personal, nothing spoken.</summary>
    internal void UseDemoData()
    {
        _demo = true;
        lock (_lock) _config = new ComputerConfig(); // defaults, in memory only
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            _alerts.Clear();
            foreach (var a in new Alert[]
            {
                new(now.AddMinutes(-41), 0, "system", "Jumped to Hek (0.5): 2 ship kills in the last hour."),
                new(now.AddMinutes(-38), 1, "skills", "Skill queue ends tomorrow 18:20 UTC (in 26 h)."),
                new(now.AddMinutes(-22), 1, "intel", "Intel 2 jumps out (Tama): \"Tama +4 neuts on gate\"."),
                new(now.AddMinutes(-17), 0, "system", "Jumped to Amamake (0.4): 14 ship kills in the last hour, busy low-sec hub."),
                new(now.AddMinutes(-15), 2, "kill", "Kill in your system in Amamake: Vexor (31.4M ISK) by 6 pilots in Loki, on a stargate.", "https://zkillboard.com/"),
                new(now.AddMinutes(-9), 1, "market", "Undercut on Small Focused Pulse Laser II (your price 1,249,000.00)."),
                new(now.AddMinutes(-3), 2, "combat", "Warp scramble attempt from Hostile Pilot [Svipul]."),
            })
                _alerts.AddLast(a);
        }
    }

    // ---- public surface for the tools ----

    public ComputerConfig Config { get { lock (_lock) return _config; } }

    public object Status() => new
    {
        running = _active,
        note = _active ? null : "Another Claude/EVE board computer instance is the active one (or startup failed); this one is passive.",
        since = _started,
        character = _who?.Name,
        online = _online,
        system = _sde?.Systems.GetValueOrDefault(_systemId)?.Name,
        systems_watched = _near.Count,
        radius = _config.Radius,
        voice = _config.Voice,
        killfeed = _config.Killfeed ? $"on ({_killsSeen} kills processed)" : "off",
        chat_intel = _config.ChatIntel ? string.Join(", ", _config.IntelChannels) : "off",
        combat_alerts = _config.CombatAlerts,
        watchers = _config.Watchers,
        alert_log = AlertLogPath,
        last_alerts = Recent(5)
    };

    public List<Alert> Recent(int count, DateTime? since = null)
    {
        lock (_lock)
            return _alerts.Where(a => since is null || a.Time >= since).TakeLast(count).ToList();
    }

    public void Configure(Action<ComputerConfig> change)
    {
        lock (_lock)
        {
            change(_config);
            SaveConfig(_config);
        }
        if (_sde is not null && _systemId != 0)
            _near = Galaxy.Distances(_sde, _systemId, Math.Clamp(_config.Radius, 0, 30), false);
    }

    public void Say(string text, int priority = 1) => _speech.Writer.TryWrite((text, priority, "say"));

    private string ConfigPath => Path.Combine(_options.Folder, "computer.json");
    public string AlertLogPath => Path.Combine(_options.Folder, "alerts.log");

    private ComputerConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
                return JsonSerializer.Deserialize<ComputerConfig>(File.ReadAllText(ConfigPath)) ?? new ComputerConfig();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Board computer config unreadable; using defaults");
        }
        return new ComputerConfig();
    }

    private void SaveConfig(ComputerConfig c)
    {
        Directory.CreateDirectory(_options.Folder);
        var json = JsonSerializer.Serialize(c, new JsonSerializerOptions { WriteIndented = true });
        _lastWrittenConfig = json;
        // Write-then-rename so the other instance never reads half a file
        var tmp = $"{ConfigPath}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, ConfigPath, overwrite: true);
        ConfigChanged?.Invoke();
    }

    // ---- alerts ----

    /// <summary>Record an alert; speak it if loud enough and not a repeat of the same key within the cooldown.</summary>
    private void Raise(int priority, string kind, string text, string? speech = null, string? key = null, TimeSpan? cooldown = null, string? url = null)
    {
        if (key is not null)
        {
            lock (_lock)
            {
                if (_cooldowns.TryGetValue(key, out var until) && until > DateTime.UtcNow)
                    return;
                _cooldowns[key] = DateTime.UtcNow + (cooldown ?? TimeSpan.FromMinutes(2));
            }
        }
        var alert = new Alert(DateTime.UtcNow, priority, kind, text, url);
        lock (_lock)
        {
            _alerts.AddLast(alert);
            while (_alerts.Count > 300)
                _alerts.RemoveFirst();
        }
        try
        {
            Directory.CreateDirectory(_options.Folder);
            File.AppendAllText(AlertLogPath, $"{alert.Time:yyyy-MM-dd HH:mm:ss}Z [{PriorityName(priority)}] {kind}: {text}{(url is null ? "" : " " + url)}{Environment.NewLine}");
        }
        catch (IOException) { /* log is best effort */ }
        if (_config.Voice && priority >= _config.SpeakPriority)
            _speech.Writer.TryWrite((speech ?? text, priority, kind));
        AlertRaised?.Invoke(alert);
    }

    private static string PriorityName(int p) => p switch { >= 2 => "URGENT", 1 => "notable", _ => "info" };

    // ---- main loop ----

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // One speaking instance per Windows session; passive instances take over when it exits.
        // The mutex is owned by a dedicated thread, because mutexes belong to the thread that acquired them.
        var acquired = new TaskCompletionSource();
        var owner = new Thread(() =>
        {
            _mutex = new Mutex(false, @"Local\EveBoardComputer");
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (_mutex.WaitOne(TimeSpan.FromSeconds(15))) break;
                }
                catch (AbandonedMutexException) { break; } // previous owner died; we own it now
            }
            if (stop.IsCancellationRequested) { acquired.TrySetCanceled(); return; }
            acquired.TrySetResult();
            stop.WaitHandle.WaitOne();
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* not owned */ }
        }) { IsBackground = true, Name = "board-computer-mutex" };
        owner.Start();
        try { await acquired.Task.WaitAsync(stop); }
        catch (OperationCanceledException) { return; }
        _active = true;
        _started = DateTime.UtcNow;
        _logger.LogInformation("Board computer: active");

        // First run: fetch CCP's static data and the wormhole table (~100 MB) before anything else
        if (!_setup.SdeInstalled || !_setup.StaticsInstalled)
        {
            Raise(1, "status", "First start: downloading EVE static data (about 100 MB). Intel features start when it is done.",
                "First start. Downloading EVE static data.");
            try { await _setup.EnsureRequiredAsync(stop); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
            {
                Raise(1, "status", $"Static data download failed: {ex.Message}. Retry from the tray menu.");
            }
        }

        try { _sde = await _sdeService.GetAsync(stop); }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            _logger.LogWarning("Board computer needs the SDE: {Message}", ex.Message);
        }

        var tasks = new List<Task>
        {
            Guard("speech", SpeechLoop, stop),
            Guard("position", PositionLoop, stop),
            Guard("killfeed", KillfeedLoop, stop),
            Guard("chat", ChatLoop, stop),
            Guard("combat", CombatLoop, stop),
            Guard("watchers", WatchLoop, stop),
        };
        await Task.WhenAll(tasks);
    }

    /// <summary>Keep a loop alive: log and restart it after unexpected errors.</summary>
    private async Task Guard(string name, Func<CancellationToken, Task> loop, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await loop(stop);
                return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Board computer {Loop} loop failed; restarting in 30s", name);
                await Task.Delay(TimeSpan.FromSeconds(30), stop);
            }
        }
    }

    // ---- speech ----

    private async Task SpeechLoop(CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var voice = new VoiceOutput(_logger);
        while (await _speech.Reader.WaitToReadAsync(stop))
        {
            // Let a burst arrive, then speak it as a whole instead of a long monologue
            await Task.Delay(400, stop);
            var batch = new List<(string Text, int Priority, string Kind)>();
            while (_speech.Reader.TryRead(out var item))
                batch.Add(item);
            if (!_config.Voice || batch.Count == 0)
                continue;
            foreach (var (text, priority) in Compose(batch))
            {
                try { await Task.Run(() => voice.Play(text, priority, _config), stop); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Speech failed");
                }
            }
        }
    }

    /// <summary>
    /// Urgent lines are spoken one by one (up to three); a pile of lesser alerts
    /// becomes one short summary sentence, so the computer never rambles.
    /// Test phrases ("say") are always spoken individually.
    /// </summary>
    internal static List<(string Text, int Priority)> Compose(List<(string Text, int Priority, string Kind)> batch)
    {
        var lines = new List<(string, int)>();
        lines.AddRange(batch.Where(b => b.Kind == "say").Select(b => (b.Text, b.Priority)));
        var alerts = batch.Where(b => b.Kind != "say").ToList();
        var urgent = alerts.Where(b => b.Priority >= 2).ToList();
        lines.AddRange(urgent.Take(3).Select(u => (u.Text, u.Priority)));
        var rest = alerts.Where(b => b.Priority < 2).Concat(urgent.Skip(3)).ToList();
        if (rest.Count <= 2)
            lines.AddRange(rest.Select(r => (r.Text, r.Priority)));
        else
        {
            var parts = rest.GroupBy(r => r.Kind).Select(g => g.Count() == 1 ? g.First().Text.TrimEnd('.')
                : $"{g.Count()} {Plural(g.Key)}").ToList();
            lines.Add((string.Join(". ", parts) + ".", rest.Max(r => r.Priority)));
        }
        return lines;
    }

    private static string Plural(string kind) => kind switch
    {
        "kill" => "kills nearby",
        "intel" => "intel reports",
        "market" => "market alerts",
        "industry" => "industry jobs ready",
        _ => "alerts"
    };

    /// <summary>Enabled Windows (SAPI) voices installed on this PC.</summary>
    public static List<string> WindowsVoiceNames()
    {
        if (!OperatingSystem.IsWindows()) return [];
        try
        {
            using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
            return synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).ToList();
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            return [];
        }
    }

    public object Voices()
    {
        var windows = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
            windows = synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).ToList();
        }
        return new
        {
            engine = _config.VoiceEngine,
            windows_voices = windows,
            piper_voices = VoiceOutput.PiperVoices(_config),
            note = "Piper is a local neural voice (offline). Enable with configure voiceEngine=piper piperVoice=<name>."
        };
    }

    // ---- position ----

    private StoredCharacter? PickCharacter()
    {
        var all = _sso.Characters;
        if (_config.Character is { } name)
            return all.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return all.Count == 1 ? all[0] : all.FirstOrDefault();
    }

    private async Task PositionLoop(CancellationToken stop)
    {
        var lastOnlineCheck = DateTime.MinValue;
        while (!stop.IsCancellationRequested)
        {
            if (_config.Enabled && _sde is not null && PickCharacter() is { } who)
            {
                _who = who;
                try
                {
                    if (DateTime.UtcNow - lastOnlineCheck > TimeSpan.FromSeconds(60))
                    {
                        var online = (await _me.GetAsync<CharOnline>(who, "online", stop))?.Online ?? false;
                        if (online && !_online)
                            Raise(1, "status", $"{who.Name} is online. Board computer active.", $"Welcome back, {who.Name.Split(' ')[0]}. Board computer online.");
                        _online = online;
                        lastOnlineCheck = DateTime.UtcNow;
                    }
                    if (_online)
                    {
                        var loc = await _me.GetAsync<CharLocation>(who, "location", stop);
                        if (loc is not null && loc.SolarSystemId != _systemId)
                        {
                            var first = _systemId == 0;
                            _systemId = loc.SolarSystemId;
                            _near = Galaxy.Distances(_sde, _systemId, Math.Clamp(_config.Radius, 0, 30), false);
                            if (!first)
                                await ReportSystem(stop);
                        }
                    }
                }
                catch (Exception ex) when (ex is EsiApiException or SsoException or HttpRequestException)
                {
                    _logger.LogDebug(ex, "Position poll failed");
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(_online ? 10 : 30), stop);
        }
    }

    private async Task ReportSystem(CancellationToken stop)
    {
        if (!_config.SystemReports || _sde is null || !_sde.Systems.TryGetValue(_systemId, out var sys))
            return;
        var sec = Math.Round(sys.Security, 1, MidpointRounding.AwayFromZero);
        var band = sys.Security >= 0.45 ? "high-sec" : sys.Security > 0 ? "low-sec" : "null-sec";
        var esi = (await _universe.GetSystemKillsAsync(stop) ?? []).FirstOrDefault(k => k.SystemId == _systemId);

        // Real player-vs-player kills from zKillboard; ESI's hourly count includes gankers killed by CONCORD
        int? pvp = null, gateKills = null;
        try
        {
            var recent = (await _zkill.RecentKillsAsync(_systemId, 3600, stop)).Where(k => k.Zkb?.Npc != true).ToList();
            pvp = recent.Count;
            gateKills = recent.Count(k => k.Zkb?.LocationId is >= 50_000_000 and < 60_000_000);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "zKillboard lookup for system report failed");
        }

        string text, speech;
        int priority;
        if (pvp is { } p)
        {
            var gates = gateKills > 0 ? $", {gateKills} on stargates" : "";
            text = $"Entered {sys.Name} ({band} {sec:0.0}). {p} player kills in the last hour{gates} (zKillboard); ESI hourly: {esi?.ShipKills ?? 0} ship / {esi?.PodKills ?? 0} pod kills.";
            priority = sys.Security < 0.45 || p >= 3 || gateKills >= 2 ? 1 : 0;
            speech = p == 0
                ? $"{sys.Name}. {band}{(sys.Security < 0.45 ? $", {sec:0.0}" : "")}. Quiet."
                : $"{sys.Name}. {band}, {sec:0.0}. {p} player {(p == 1 ? "kill" : "kills")} in the last hour{(gateKills >= 2 ? ", on the gates" : "")}.";
        }
        else
        {
            var shipKills = esi?.ShipKills ?? 0;
            text = $"Entered {sys.Name} ({band} {sec:0.0}). {shipKills} ship kills and {esi?.PodKills ?? 0} pod kills in the last hour (ESI; includes CONCORD kills).";
            priority = sys.Security < 0.45 ? 1 : 0;
            speech = $"{sys.Name}. {band}{(sys.Security < 0.45 ? $", {sec:0.0}" : "")}.";
        }
        Raise(priority, "system", text, speech);
    }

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
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), stop);
            if (!_config.Enabled || !_config.ChatIntel || _sde is null || !_logs.Exists)
                continue;
            var dir = new DirectoryInfo(Path.Combine(_logs.Root, "Chatlogs"));
            if (!dir.Exists)
                continue;
            foreach (var file in dir.EnumerateFiles("*.txt").Where(f => f.LastWriteTimeUtc > DateTime.UtcNow.AddHours(-12)))
            {
                if (!_tails.TryGetValue(file.FullName, out var tail))
                {
                    var info = _logs.Describe(file, LogKind.Chat);
                    // Start at the end: only new messages matter
                    _tails[file.FullName] = tail = new Tail { Offset = file.Length, Channel = info.Channel, Listener = info.Listener };
                    continue;
                }
                if (tail.Channel is null || !_config.IntelChannels.Any(c => tail.Channel.Contains(c, StringComparison.OrdinalIgnoreCase)))
                    continue;
                foreach (var line in ReadNew(file, tail, Encoding.Unicode))
                    HandleIntel(tail.Channel, line);
            }
        }
    }

    /// <summary>New complete lines since the last read (UTF-16 chat logs or UTF-8 game logs).</summary>
    private static IEnumerable<string> ReadNew(FileInfo file, Tail tail, Encoding encoding)
    {
        file.Refresh();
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

    // ---- combat log ----

    private async Task CombatLoop(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), stop);
            if (!_config.Enabled || !_config.CombatAlerts || !_logs.Exists)
                continue;
            var dir = new DirectoryInfo(Path.Combine(_logs.Root, "Gamelogs"));
            if (!dir.Exists)
                continue;
            foreach (var file in dir.EnumerateFiles("*.txt").Where(f => f.LastWriteTimeUtc > DateTime.UtcNow.AddHours(-12)))
            {
                if (!_tails.TryGetValue(file.FullName, out var tail))
                {
                    _tails[file.FullName] = new Tail { Offset = file.Length };
                    continue;
                }
                foreach (var line in ReadNew(file, tail, Encoding.UTF8))
                    HandleCombat(EveLogService.StripTags(line));
            }
        }
    }

    private void HandleCombat(string line)
    {
        // "(combat) Warp scramble attempt from Pilot [CORP](Ship) to you!" and disruption/web variants
        var m = Tackle().Match(line);
        if (!m.Success)
            return;
        var kind = m.Groups[1].Value.ToLowerInvariant();
        var from = m.Groups[2].Value.Trim();
        var shortName = from.Split('[', '(')[0].Trim();
        Raise(2, "combat", $"{m.Groups[1].Value} from {from}.", $"Warning. {kind} from {shortName}.", key: $"tackle:{kind}:{shortName}", cooldown: TimeSpan.FromSeconds(30));
    }

    [GeneratedRegex(@"(Warp scramble attempt|Warp disruption attempt|Stasis webifier|Energy neutralizer)\s+from\s+(.+?)\s+to\s+you", RegexOptions.IgnoreCase)]
    private static partial Regex Tackle();

    // ---- watchers ----

    private readonly HashSet<long> _seenJobs = [];
    private readonly HashSet<long> _seenNotifications = [];
    private readonly HashSet<long> _undercutOrders = [];
    private DateTime _queueWarned = DateTime.MinValue;

    private async Task WatchLoop(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stop);
        var first = true;
        var round = 0;
        while (!stop.IsCancellationRequested)
        {
            if (_config.Enabled && _config.Watchers && PickCharacter() is { } who)
            {
                try { await Watch(who, first, round, stop); }
                catch (Exception ex) when (ex is EsiApiException or SsoException or HttpRequestException)
                {
                    _logger.LogDebug(ex, "Watchers failed");
                }
                first = false;
                round++;
            }
            await Task.Delay(TimeSpan.FromMinutes(5), stop);
        }
    }

    private async Task Watch(StoredCharacter who, bool first, int round, CancellationToken stop)
    {
        // Long-term history: hourly snapshot + journal merge
        if (_history.LastSnapshot(who.CharacterId) is not { } lastSnap || lastSnap < DateTime.UtcNow.AddMinutes(-55))
            await HistoryStore.CaptureAsync(_history, _me, who, stop);

        string Name(long id) => _sde?.Types.GetValueOrDefault(id)?.Name ?? id.ToString();

        // Skill queue
        var queue = await _me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", stop) ?? [];
        var end = queue.Where(q => q.FinishDate is not null).Select(q => q.FinishDate).DefaultIfEmpty(null).Max();
        if (DateTime.UtcNow - _queueWarned > TimeSpan.FromHours(12))
        {
            if (queue.Count == 0)
            {
                Raise(1, "skills", "Skill queue is empty: no skills are training.", "Your skill queue is empty.");
                _queueWarned = DateTime.UtcNow;
            }
            else if (end is { } e && e < DateTime.UtcNow.AddHours(24) && e > DateTime.UtcNow)
            {
                Raise(1, "skills", $"Skill queue ends {e:yyyy-MM-dd HH:mm} UTC (in {(e - DateTime.UtcNow).TotalHours:0} h).",
                    $"Skill queue runs out in {(e - DateTime.UtcNow).TotalHours:0} hours.");
                _queueWarned = DateTime.UtcNow;
            }
        }

        // Industry jobs finished
        var jobs = await _me.GetAsync<List<IndustryJob>>(who, "industry/jobs", stop) ?? [];
        foreach (var j in jobs.Where(j => j.Status == "active" && j.EndDate <= DateTime.UtcNow))
            if (_seenJobs.Add(j.JobId) && !first)
                Raise(1, "industry", $"Industry job ready: {Name(j.ProductTypeId ?? j.BlueprintTypeId)} ({j.Runs} runs).",
                    $"Industry job complete. {Name(j.ProductTypeId ?? j.BlueprintTypeId)}.");

        // Important notifications (every other round: ESI caches them 10 minutes and rate-limits this route tightly)
        var notes = round % 2 == 0 ? await _me.GetAsync<List<AdvisorTools.NotificationRow>>(who, "notifications", stop) ?? [] : [];
        foreach (var n in notes.OrderBy(n => n.Timestamp))
            if (_seenNotifications.Add(n.NotificationId) && !first && n.Timestamp > DateTime.UtcNow.AddHours(-2))
            {
                var important = n.Type.Contains("War") || n.Type.Contains("Attack") || n.Type.Contains("Kill") || n.Type.Contains("Structure");
                if (important)
                    Raise(2, "notification", $"{n.Type} at {n.Timestamp:HH:mm} UTC.", $"Alert. {Humanize(n.Type)}.");
            }

        // Market orders undercut (every third round ≈ 15 minutes)
        if (round % 3 == 0)
        {
            var orders = await _me.GetAsync<List<CharOrder>>(who, "orders", stop) ?? [];
            foreach (var g in orders.GroupBy(o => (o.RegionId, o.TypeId)).Take(15))
            {
                var book = (await _me.Market.GetAllOrdersForTypeAsync(g.Key.RegionId, g.Key.TypeId, 2, stop)).Orders;
                foreach (var o in g)
                {
                    var isBuy = o.IsBuyOrder == true;
                    var rivals = book.Where(r => r.OrderId != o.OrderId && r.IsBuyOrder == isBuy && r.LocationId == o.LocationId).ToList();
                    var beaten = rivals.Count > 0 && (isBuy ? rivals.Max(r => r.Price) > o.Price : rivals.Min(r => r.Price) < o.Price);
                    if (beaten && _undercutOrders.Add(o.OrderId))
                        Raise(1, "market", $"{(isBuy ? "Outbid" : "Undercut")} on {Name(o.TypeId)} (your price {o.Price:N2}).",
                            $"{(isBuy ? "Outbid" : "Undercut")} on {Name(o.TypeId)}.");
                    else if (!beaten)
                        _undercutOrders.Remove(o.OrderId);
                }
            }
        }

        // Planetary extractors expiring within 2 hours (every 6th round ≈ 30 minutes)
        if (round % 6 == 0)
        {
            foreach (var p in await _me.GetAsync<List<EconomyTools.PlanetRow>>(who, "planets", stop) ?? [])
            {
                var detail = await _me.GetAsync<EconomyTools.PlanetDetail>(who, $"planets/{p.PlanetId}", stop);
                foreach (var pin in detail?.Pins ?? [])
                    if (pin.ExpiryTime is { } exp && exp > DateTime.UtcNow && exp < DateTime.UtcNow.AddHours(2))
                        Raise(1, "planets", $"Extractor on planet {p.PlanetId} stops at {exp:HH:mm} UTC.", "Planetary extractor expiring soon.",
                            key: $"pi:{pin.PinId}", cooldown: TimeSpan.FromHours(3));
            }
        }
    }

    private static string Humanize(string type) => Regex.Replace(type, "(?<=[a-z])(?=[A-Z])", " ");
}
