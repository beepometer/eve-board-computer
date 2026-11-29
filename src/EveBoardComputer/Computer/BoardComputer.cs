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
    private readonly SdeTables? _tables;
    private readonly SdeService _sdeService;
    private readonly EveLogService _logs;
    private readonly ZkillClient _zkill;
    private readonly UniverseService _universe;
    private readonly ILogger<BoardComputer> _logger;
    private readonly ComputerOptions _options;
    private readonly HistoryStore _history;
    private readonly Setup.DataSetup _setup;
    private readonly ContractService? _contracts;
    private readonly Dogma.DogmaService? _dogma;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly NpcCatalogStore _npcs;
    private readonly DangerBaselineStore _dangerBaseline;

    private readonly object _lock = new();
    private readonly LinkedList<Alert> _alerts = new();
    // Every line keeps the time it was raised: one that waited (for example while this instance was passive) is dropped, not spoken late
    private readonly Channel<SpeechArbiter.Item> _speech = Channel.CreateBounded<SpeechArbiter.Item>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Dictionary<string, DateTime> _cooldowns = new();
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly TaskCompletionSource _activated = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when this instance holds the engine mutex (the engine channel opens then).</summary>
    internal Task WhenActive => _activated.Task;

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
        UniverseService universe, ComputerOptions options, HistoryStore history, Setup.DataSetup setup, ILogger<BoardComputer> logger,
        SdeTables? tables = null, ContractService? contracts = null, IHttpClientFactory? httpFactory = null, Dogma.DogmaService? dogma = null,
        IHostApplicationLifetime? lifetime = null, NpcCatalogStore? npcs = null, DangerBaselineStore? dangerBaseline = null)
    {
        // Shared with the tools (one NPC catalog for the fight assistant and the mission planner)
        _npcs = npcs ?? NpcCatalogStore.Shared;
        _dangerBaseline = dangerBaseline ?? DangerBaselineStore.Shared;
        _dogma = dogma;
        _tables = tables;
        _contracts = contracts;
        _httpFactory = httpFactory;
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
        _lifetime = lifetime;
        Settings = new SettingsStore(ConfigPath, logger);
        Settings.Changed += OnSettingsChanged;
    }

    /// <summary>The settings (only the engine host writes computer.json; Claude's process asks it over the engine channel).</summary>
    public SettingsStore Settings { get; }

    // The current snapshot: read it into a local when several fields must agree
    private ComputerConfig _config => Settings.Current;

    private int _radiusApplied = -1;

    private void OnSettingsChanged()
    {
        var radius = Settings.Current.Radius;
        if (radius != Interlocked.Exchange(ref _radiusApplied, radius) && _sde is not null && _systemId != 0)
            _near = Galaxy.Distances(_sde, _systemId, radius, false);
        ConfigChanged?.Invoke();
    }

    /// <summary>Raised after settings changed (from the tray, the phone, Claude or a hand edit of the file).</summary>
    public event Action? ConfigChanged;

    /// <summary>Raised for every alert (the tray shows urgent ones as Windows notifications).</summary>
    public event Action<Alert>? AlertRaised;

    /// <summary>Compact state for the tray menu.</summary>
    public (bool Active, string? Character, bool Online, string? System, int KillsSeen, string? Setup) Summary =>
        _demo ? (true, "Demo Pilot", true, "Amamake", 1284, null)
              : (_active, _who?.Name, _online, _sde?.Systems.GetValueOrDefault(_systemId)?.Name, _killsSeen, _setup.Progress);

    private bool _demo;

    /// <summary>True only in --render-ui (screenshots with sample data).</summary>
    internal bool IsDemo => _demo;

    /// <summary>Screenshots only (--render-ui): sample state and alerts, nothing personal, nothing spoken.</summary>
    internal void UseDemoData()
    {
        _demo = true;
        Settings.Freeze(new ComputerConfig()); // defaults, in memory only: the real computer.json is neither read nor written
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

    /// <summary>The current settings snapshot (never change it; use <see cref="Configure"/>).</summary>
    public ComputerConfig Config => Settings.Current;

    public object Status() => new
    {
        running = _active,
        note = _active ? null : "Another board computer (tray or --computer) is the active one, or startup failed; this one is passive.",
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
        esi = new
        {
            compatibility_date = _me.Client.CompatibilityDate,
            budgets = _me.Client.Budgets.Select(b => $"{b.Group}: {b.Remaining}/{b.Limit} per {b.Window}").ToList(),
            unhealthy_routes = _me.Client.UnhealthyRoutes
        },
        last_alerts = Recent(5)
    };

    public List<Alert> Recent(int count, DateTime? since = null)
    {
        lock (_lock)
            return _alerts.Where(a => since is null || a.Time >= since).TakeLast(count).ToList();
    }

    /// <summary>Change settings on a copy (see <see cref="SettingsStore.Update"/>): a change that throws leaves them as they were.</summary>
    public void Configure(Action<ComputerConfig> change) => Settings.Update(change);

    /// <summary>Raise an alert from outside the engine (clipboard intel in the tray app).</summary>
    public void Announce(int priority, string kind, string text, string? speech = null) => Raise(priority, kind, text, speech);

    /// <param name="raisedAt">When the line was asked for (a remote caller's time); lines that waited too long are dropped.</param>
    public void Say(string text, int priority = 1, DateTime? raisedAt = null)
        => _speech.Writer.TryWrite(new SpeechArbiter.Item(text, priority, "say", raisedAt ?? DateTime.UtcNow));

    private string ConfigPath => Path.Combine(_options.Folder, "computer.json");
    public string AlertLogPath => Path.Combine(_options.Folder, "alerts.log");

    // ---- alerts ----

    /// <summary>Record an alert; speak it if loud enough and not a repeat of the same key within the cooldown.</summary>
    private void Raise(int priority, string kind, string text, string? speech = null, string? key = null, TimeSpan? cooldown = null, string? url = null)
    {
        // Per-event rules: switch an alert type off, keep it silent, or change its priority
        var speak = true;
        if (_config.Events.TryGetValue(kind, out var rule))
        {
            if (!rule.Enabled) return;
            speak = rule.Speak;
            priority = rule.Priority ?? priority;
        }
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
            // Control characters (from chat, names, modules) must not forge extra log lines
            var line = System.Text.RegularExpressions.Regex.Replace($"{kind}: {text}{(url is null ? "" : " " + url)}", @"\p{Cc}", " ");
            File.AppendAllText(AlertLogPath, $"{alert.Time:yyyy-MM-dd HH:mm:ss}Z [{PriorityName(priority)}] {line}{Environment.NewLine}");
        }
        catch (IOException) { /* log is best effort */ }
        if (_config.Voice && speak && priority >= _config.SpeakPriority)
            // "Everything" also speaks info items, at quiet moments like notable ones
            _speech.Writer.TryWrite(new SpeechArbiter.Item(speech ?? text, Math.Max(priority, _config.SpeakPriority == 0 ? 1 : 0), kind, alert.Time));
        AlertRaised?.Invoke(alert);
        if (priority >= 2 && _active)
            BeyondSpeakers(kind, text, key ?? kind);
    }

    /// <summary>Urgent alerts to the phone (when away) and the lights, at most every 30 s per alert type.</summary>
    private void BeyondSpeakers(string kind, string text, string key)
    {
        lock (_ambientSent)
        {
            if (_ambientSent.TryGetValue(key, out var last) && DateTime.UtcNow - last < TimeSpan.FromSeconds(30)) return;
            _ambientSent[key] = DateTime.UtcNow;
        }
        var c = _config;
        if (!string.IsNullOrWhiteSpace(c.PushUrl) && (c.PushIdleMinutes <= 0 || Ambient.Idle() >= TimeSpan.FromMinutes(c.PushIdleMinutes)))
            _ = Ambient.PushAsync(c.PushUrl, $"EVE: {kind}", text, urgent: true, CancellationToken.None);
        if (!string.IsNullOrWhiteSpace(c.HueBridge) && !string.IsNullOrWhiteSpace(c.HueKey))
            _ = Ambient.HueFlashAsync(c.HueBridge, c.HueKey, c.HueGroup, CancellationToken.None);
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
                    if (_mutex.WaitOne(TimeSpan.FromSeconds(_options.ExitIfPassive ? 5 : 15))) break;
                }
                catch (AbandonedMutexException) { break; } // previous owner died; we own it now
                if (_options.ExitIfPassive)
                {
                    // Started on demand by Claude's process, but another engine host is already running: not needed
                    _logger.LogInformation("Board computer: another engine host is active; exiting");
                    acquired.TrySetCanceled();
                    _lifetime?.StopApplication();
                    return;
                }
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
        _activated.TrySetResult();

        // First run: fetch CCP's static data and the wormhole table (~100 MB) before anything else
        if (!_setup.SdeInstalled || !_setup.StaticsInstalled)
        {
            if (!_setup.SdeInstalled)
                Raise(1, "status", "First start: downloading EVE static data (about 100 MB). Intel features start when it is done.",
                    "First start. Downloading EVE static data.");
            try { await _setup.EnsureRequiredAsync(stop); }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                Raise(1, "status", $"Static data download failed: {ex.Message}. Retry from the tray menu.");
            }
        }

        try { _sde = await _sdeService.GetAsync(stop); }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            // Retried every minute by the position loop (e.g. after "Update static data" in the tray)
            _logger.LogWarning("Board computer needs the SDE: {Message}", ex.Message);
        }

        // NPC stats for the fight assistant (built once per static-data version, then a quick load; reloaded after an update)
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

        // Optional modules from the data folder (none in releases; the pilot builds and enables them)
        if (_config.OptionalModules)
            StartModules(stop);

        // Monthly danger baseline from CCP's economic report (background; ~70 MB download, ~2 MB kept)
        if (_config.DangerBaseline)
            _ = Task.Run(async () =>
            {
                try { await _setup.RefreshDangerBaselineAsync(stop); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException)
                {
                    _logger.LogInformation("Danger baseline not refreshed: {Message}", ex.Message);
                }
            }, stop);

        // A Piper voice downloaded from another revision crashes the pinned Piper: fetch the pinned one (background)
        if (_config.VoiceEngine == "piper" && _config.PiperPath is null)
            _ = Task.Run(async () =>
            {
                try { await _setup.RepairVoiceAsync(_config.PiperVoice, stop); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or UnauthorizedAccessException)
                {
                    _logger.LogInformation("Piper voice not repaired: {Message}", ex.Message);
                }
            }, stop);

        var tasks = new List<Task>
        {
            Guard("speech", SpeechLoop, stop),
            Guard("position", PositionLoop, stop),
            Guard("killfeed", KillfeedLoop, stop),
            Guard("chat", ChatLoop, stop),
            Guard("gamelog", GamelogLoop, stop),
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

    private readonly SpeechArbiter _arbiter = new();
    private Ambient? _ambient;
    internal Ambient Ambient => LazyInitializer.EnsureInitialized(ref _ambient, () => new Ambient(_logger, new HttpClient { Timeout = TimeSpan.FromSeconds(10), DefaultRequestHeaders = { { "User-Agent", "EVEBoardComputer/1.0" } } }, _options.Folder));
    private readonly Dictionary<string, DateTime> _ambientSent = [];
    private volatile int _playingPriority = -1;
    private readonly SemaphoreSlim _speechSignal = new(0);

    /// <summary>Info-level alerts since a time (what a briefing should mention).</summary>
    public List<SpeechArbiter.Item> Digest(DateTime since) => _arbiter.Digest(since);

    /// <summary>
    /// Two cooperating loops: one takes alerts in and cuts off a lesser line when an urgent one
    /// arrives; the other speaks whatever the arbiter says is due (see <see cref="SpeechArbiter"/>).
    /// </summary>
    private async Task SpeechLoop(CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows())
            return;
        // If either half fails, fail both so the guard restarts the pair (WhenAll would hang on the other)
        var first = await Task.WhenAny(IntakeLoop(stop), SpeakLoop(stop));
        await first;
    }

    private async Task IntakeLoop(CancellationToken stop)
    {
        while (await _speech.Reader.WaitToReadAsync(stop))
            while (_speech.Reader.TryRead(out var item))
            {
                if (SpeechArbiter.Stale(item, DateTime.UtcNow))
                {
                    _logger.LogDebug("Dropped a stale line ({Kind}, raised {At:HH:mm:ss}Z)", item.Kind, item.At);
                    continue;
                }
                if (_arbiter.Add(item, _playingPriority))
                    VoiceOutput.Stop();
                _speechSignal.Release();
            }
    }

    private async Task SpeakLoop(CancellationToken stop)
    {
        using var voice = new VoiceOutput(_logger, Path.Combine(_options.Folder, "voice-clips"));
        using var cut = stop.Register(VoiceOutput.Stop);
        using var restore = Ambient.RestoreAtExit(); // EVE's volume back at exit, and now if a run died while ducked
        while (!stop.IsCancellationRequested)
        {
            await _speechSignal.WaitAsync(_arbiter.WaitHint(DateTime.UtcNow), stop);
            var config = _config;
            if (!config.Voice)
                continue;
            voice.Prepare(config); // pre-renders the urgent phrases when the voice changed
            foreach (var (text, priority) in _arbiter.Take(DateTime.UtcNow, InCombat))
            {
                try
                {
                    var generation = VoiceOutput.Generation; // before _playingPriority: an interrupt from now on counts
                    _playingPriority = priority;
                    if (config.DuckEve) Ambient.DuckEve(config.DuckLevel);
                    // Cut off by an urgent line: leave the rest of this batch, speak that one next
                    if (!await Task.Run(() => voice.Speak(text, priority, config, generation), stop))
                        break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Speech failed");
                }
                finally
                {
                    _playingPriority = -1;
                    if (_arbiter.Pending == 0) Ambient.RestoreEve();
                }
            }
        }
    }

    /// <summary>Combat seen in the gamelog within the last 30 seconds.</summary>
    private bool InCombat => DateTime.UtcNow - _lastCombat < TimeSpan.FromSeconds(30);
    private DateTime _lastCombat = DateTime.MinValue;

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

    // Is an EVE client open on this PC: decides how quiet the engine can be (see Cadence)
    private readonly EveClientProbe _client = new();
    // Wakes the position loop for an online check now (a new game log: someone is logging in)
    private readonly SemaphoreSlim _positionWake = new(0);
    private volatile bool _onlineCheckNow;
    // Wakes the watchers for a round now (the pilot just came online)
    private readonly SemaphoreSlim _watchWake = new(0);

    /// <summary>Someone is logging in (a new game log appeared): check ESI's online status now.</summary>
    private void CheckOnlineSoon()
    {
        _onlineCheckNow = true;
        _positionWake.Release();
    }

    private async Task PositionLoop(CancellationToken stop)
    {
        var lastOnlineCheck = DateTime.MinValue;
        _sdeTried = DateTime.UtcNow;
        var failures = 0;
        var clientWas = false;
        while (!stop.IsCancellationRequested)
        {
            var client = _client.Running(DateTime.UtcNow);
            // A client starting (or a new game log) means a login is near: check at once, not in 5 minutes
            var appeared = (client && !clientWas) | _onlineCheckNow;
            clientWas = client;
            _onlineCheckNow = false;
            if (_sde is null && DateTime.UtcNow - _sdeTried > TimeSpan.FromMinutes(1))
            {
                _sdeTried = DateTime.UtcNow;
                try { _sde = await _sdeService.GetAsync(stop); }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Static data still not loadable");
                }
            }
            if (_config.Enabled && _sde is not null && PickCharacter() is { } who)
            {
                _who = who;
                var checkedOnline = false;
                try
                {
                    if (Cadence.OnlineCheckDue(lastOnlineCheck, DateTime.UtcNow, _online, client, appeared))
                    {
                        failures = 0;
                        var online = (await _me.GetAsync<CharOnline>(who, "online", stop))?.Online ?? false;
                        var cameOnline = online && !_online;
                        if (cameOnline)
                            Raise(1, "status", $"{who.Name} is online. Board computer active.", $"Welcome back, {who.Name.Split(' ')[0]}. Board computer online.");
                        _online = online;
                        lastOnlineCheck = DateTime.UtcNow;
                        checkedOnline = true;
                        if (cameOnline)
                            _watchWake.Release(); // watchers back to the in-game pace now, with the ship profile
                    }
                    if (_online)
                    {
                        var loc = await _me.GetAsync<CharLocation>(who, "location", stop);
                        // ESI caches the location for a few seconds: right after the game log saw a jump,
                        // a different (older) answer is ignored
                        if (loc is not null && loc.SolarSystemId != _systemId && DateTime.UtcNow - _systemFromLogAt > TimeSpan.FromSeconds(30))
                        {
                            var first = _systemId == 0;
                            _systemId = loc.SolarSystemId;
                            _near = Galaxy.Distances(_sde, _systemId, Math.Clamp(_config.Radius, 0, 30), false);
                            if (!first)
                                await ReportSystem(stop);
                        }
                    }
                    else if (_systemId == 0 && checkedOnline)
                    {
                        // Offline: ESI still knows where the pilot logged off, so the threat picture
                        // around their undock system is ready before they log in (tracked silently)
                        var loc = await _me.GetAsync<CharLocation>(who, "location", stop);
                        if (loc is not null && loc.SolarSystemId != 0)
                        {
                            _systemId = loc.SolarSystemId;
                            _near = Galaxy.Distances(_sde, _systemId, Math.Clamp(_config.Radius, 0, 30), false);
                        }
                    }
                }
                catch (Exception ex) when (ex is EsiApiException or SsoException or HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Position poll failed");
                    // ESI having a bad minute: wait longer each time (up to 5 minutes), not every 10 seconds
                    failures++;
                    lastOnlineCheck = DateTime.UtcNow;
                }
            }
            await Cadence.WaitOrWake(_positionWake, Cadence.PositionPause(_online, failures), stop);
        }
    }

    private DateTime _systemFromLogAt;
    private DateTime _sdeTried;
    private (long System, DateTime At) _lastReport;

    private async Task ReportSystem(CancellationToken stop)
    {
        if (!_config.SystemReports || _sde is null || !_sde.Systems.TryGetValue(_systemId, out var sys))
            return;
        if (_lastReport.System == _systemId && DateTime.UtcNow - _lastReport.At < TimeSpan.FromMinutes(1))
            return; // the log and the ESI poll can both see the same jump
        _lastReport = (_systemId, DateTime.UtcNow);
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
        // Against this system's usual level for this hour (CCP's monthly kill dump)
        if (_dangerBaseline.Current is { } baseline && esi is not null
            && baseline.Compare(_systemId, esi.ShipKills, DateTime.UtcNow.Hour) is { } unusual)
        {
            text += $" That is {unusual} ({baseline.Month} baseline).";
            speech += $" That's {unusual}.";
            priority = Math.Max(priority, unusual.Contains("times") ? 2 : 1);
        }
        Raise(priority, "system", text, speech);
    }

}
