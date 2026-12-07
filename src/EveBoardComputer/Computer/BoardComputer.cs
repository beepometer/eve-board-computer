using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Modules;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;


/// <summary>
/// The board computer: a background service that watches the live killfeed, intel/chat logs, the
/// combat log and the character's state, and turns what matters into spoken and logged alerts.
/// One instance per Windows session speaks (named mutex); others stay passive. The work itself is
/// done by the features (<see cref="IBoardFeature"/>, registered in the container): this class holds
/// the active-instance gate, runs the features once active, and is the surface the desktop, the web
/// page and the engine channel use.
/// </summary>
public sealed class BoardComputer : BackgroundService
{
    private readonly CharacterDataService _me;
    private readonly ILogger<BoardComputer> _logger;
    private readonly ComputerOptions _options;
    private readonly Setup.DataSetup _setup;
    private readonly AlertBus _bus;
    private readonly SpeechService _voice;
    private readonly PilotTracker _pilot;
    private readonly PositionFeature _position;
    private readonly KillfeedFeature _killfeed;
    private readonly GameLogFeature _gamelog;
    private readonly BriefingFeature _briefing;
    private readonly ModuleHostFeature _modules;
    private readonly IReadOnlyList<IBoardFeature> _features;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly EngineScope _scope;
    private readonly TaskCompletionSource _activated = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when this instance holds the engine mutex (the engine channel opens then).</summary>
    internal Task WhenActive => _activated.Task;


    private bool Active => Settings.Ownership.Active;
    private CancellationToken _ownerStop;
    private volatile string? _setupStatus;
    private DateTime _started;

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public BoardComputer(SettingsStore settings, AlertBus bus, SpeechService voice, PilotTracker pilot, IEnumerable<IBoardFeature> features,
        PositionFeature position, KillfeedFeature killfeed, GameLogFeature gamelog, BriefingFeature briefing, ModuleHostFeature modules,
        CharacterDataService me, ScanMemory scans, ComputerOptions options, Setup.DataSetup setup, ILogger<BoardComputer> logger, IHostApplicationLifetime? lifetime = null, TimeProvider? time = null, WriteReceipts? receipts = null, DataPathOptions? paths = null)
    {
        _time = time ?? TimeProvider.System;
        _started = Now;
        Settings = settings;
        _bus = bus;
        _voice = voice;
        _pilot = pilot;
        _features = features.ToList();
        _position = position;
        _killfeed = killfeed;
        _gamelog = gamelog;
        _briefing = briefing;
        _modules = modules;
        _me = me;
        Scans = scans;
        _options = options;
        _scope = EngineScope.For(paths ?? DataPaths.Current, options);
        _setup = setup;
        _setup.Updated += kind =>
        {
            if ((kind & (StaticDataKind.Sde | StaticDataKind.Wormholes)) != 0 && _setup.SdeInstalled && _setup.StaticsInstalled)
                _setupStatus = null;
        };
        _logger = logger;
        _lifetime = lifetime;
        Settings.Changed += OnSettingsChanged;
        Receipts = receipts;
        if (receipts is not null) Settings.Written += RecordSettings;
        _pilot.Resize(() => Settings.Current.Radius);
        _bus.CanDispatchAlert = CanInterrupt;
        _bus.OfferPush += alert =>
        {
            if ((Config.PushEvents & alert.Delivery!.Away) == 0) return;
            Settings.Ownership.TryStart(ct =>
                alert.Delivery.Live && !CanInterrupt(alert) ? Task.CompletedTask
                    : _voice.PushAlertAsync(alert, Config.PushUrl is null ? null : PhoneEventOrigin?.Invoke(), ct), _logger);
        };
    }

    /// <summary>A running feature by type (the trust feature for the web page and the desktop), or null when it is not registered.</summary>
    public T? Feature<T>() where T : class, IBoardFeature => _features.OfType<T>().FirstOrDefault();

    /// <summary>The settings (only the engine host writes computer.json; the MCP process asks it over the engine channel).</summary>
    public SettingsStore Settings { get; }

    internal WriteReceipts? Receipts { get; }
    internal Func<string?>? PhoneEventOrigin { get; set; }

    private void RecordSettings(string actor, WriteSource source, ComputerConfig previous, ComputerConfig current, string outcome)
    {
        var before = JsonSerializer.SerializeToNode(previous)!.AsObject();
        var after = JsonSerializer.SerializeToNode(current)!.AsObject();
        var pilotId = _pilot.Now.Who?.CharacterId;
        foreach (var (key, value) in after)
            if (!JsonNode.DeepEquals(value, before[key]))
                Receipts?.Record(actor, pilotId, "setting", key, key, outcome, source,
                    settingValue: key == nameof(ComputerConfig.ContractWatch) ? current.ContractWatch : null);
    }

    private void OnSettingsChanged()
    {
        _pilot.Resize(() => Settings.Current.Radius);
        ConfigChanged?.Invoke();
    }

    /// <summary>Raised after settings changed (from the desktop, MCP or a hand edit of the file).</summary>
    public event Action? ConfigChanged;

    /// <summary>Raised after an event is journaled.</summary>
    public event Action<Alert>? AlertRaised
    {
        add => _bus.Raised += value;
        remove => _bus.Raised -= value;
    }

    internal event Action<Alert>? Interrupt
    {
        add => _bus.Interrupt += value;
        remove => _bus.Interrupt -= value;
    }

    internal IEnumerable<Alert> LiveAlerts => _bus.LiveAlerts().Where(CanInterrupt);

    internal Alert? LiveAlert => LiveAlerts
        .MaxBy(alert => (alert.RuleId != RouteFeature.AutopilotWaiting, alert.Delivery!.NextSystem is null, alert.Delivery.Stage, alert.Time));

    internal bool CanInterrupt(Alert alert)
    {
        if (!Config.Enabled || !_voice.CanInterrupt(alert) || alert.Delivery is not { } delivery) return false;
        var fix = _pilot.FixFor(delivery.PilotId);
        if (delivery.PilotId != fix.Who?.CharacterId) return false;
        if (alert.RuleId == RouteFeature.AutopilotStopped)
            return Feature<RouteFeature>()?.IsStopCurrent(delivery) == true;
        if (alert.RuleId == RouteFeature.AutopilotWaiting)
            return Feature<RouteFeature>()?.IsAutopilotWaitingCurrent(fix, delivery) == true;
        if (alert.RuleId is RouteFeature.CampBrakeStopped or RouteFeature.CampBrakeResumed or RouteFeature.CampBrakeClear)
            return Feature<RouteFeature>()?.IsCampBrakeCurrent(delivery) == true;
        if (alert.RuleId == RouteFeature.CoverageLost)
            return Feature<RouteFeature>()?.IsCoverageWarningCurrent(fix, delivery) == true;
        if (alert.RuleId == RouteFeature.ArrivedInSpace)
            return Feature<RouteFeature>()?.IsArrivalCurrent(fix, delivery) == true;
        if (alert.RuleId is RouteFeature.CampWarning or RouteFeature.HoldBeforeJump)
            return Feature<RouteFeature>()?.IsCampWarningCurrent(fix, delivery, hold: alert.RuleId == RouteFeature.HoldBeforeJump) == true;
        if (delivery.NextSystem is { } next)
            return Config.Killfeed && fix.HasCurrentPosition(Now)
                && delivery.FromSystem == fix.SystemId && Feature<RouteFeature>()?.WatchFor(fix).Current is { Following: true, JumpsLeft: > 0 } route
                && route.Here == fix.SystemId && route.Systems[route.Index + 1] == next;

        var session = _gamelog.SessionFor(delivery.PilotId);
        if (alert.RuleId == GameLogFeature.UndockChargeWarning)
            return _pilot.Now.Who?.CharacterId == delivery.PilotId
                && session is { State: PilotSession.Where.InSpace } && session.UndockedAt == delivery.Observed;
        return Config.CombatAlerts && Config.Events.GetValueOrDefault("combat")?.Enabled != false && !fix.ConfirmedDocked(Now) && session?.State != PilotSession.Where.Docked
            && (session?.System is { } logged && delivery.Place is { } place ? logged == place
                : delivery.FromSystem is null or 0 || delivery.FromSystem == fix.SystemId);
    }

    /// <summary>Compact state for the tray menu.</summary>
    public (bool Active, string? Character, bool Online, string? System, int KillsSeen, string? Setup) Summary
    {
        get
        {
            if (_demo) return (true, "Demo Pilot", true, "Amamake", 1284, null);
            var fix = _pilot.Now;
            var setup = _setup.Progress ?? _setup.DownloadProblem ?? _setupStatus;
            return (Active, fix.Who?.Name, fix.Online, fix.SystemName, _killfeed.KillsSeen, setup);
        }
    }

    private bool _demo;

    /// <summary>True only in --render-desktop (screenshots with sample data).</summary>
    internal bool IsDemo => _demo;

    /// <summary>Screenshots only (--render-desktop): sample state and alerts, nothing personal, nothing spoken.</summary>
    internal void UseDemoData()
    {
        _demo = true;
        Settings.Freeze(new ComputerConfig()); // defaults, in memory only: the real computer.json is neither read nor written
        var now = Now;
        _bus.ReplaceRecent(new Alert[]
        {
            new(now.AddMinutes(-41), 0, "system", "Jumped to Hek (0.5): 2 ship kills in the last hour."),
            new(now.AddMinutes(-38), 1, "skills", "Skill queue ends tomorrow 18:20 UTC (in 26 h)."),
            new(now.AddMinutes(-22), 1, "intel", "Intel 2 jumps out (Tama): \"Tama +4 neuts on gate\"."),
            new(now.AddMinutes(-17), 0, "system", "Jumped to Amamake (0.4): 14 ship kills in the last hour, busy low-sec hub."),
            new(now.AddMinutes(-15), 2, "kill", "Kill in your system in Amamake: Vexor (31.4M ISK) by 6 pilots in Loki, on a stargate.", "https://zkillboard.com/"),
            new(now.AddMinutes(-9), 1, "market", "Demo Pilot · Large Skill Injector · Undercut", RuleId: "market.undercut"),
            new(now.AddMinutes(-6), 1, "market", "2 matching contracts for Confessor, Imperial Navy Heat Sink.", RuleId: "contract.first"),
            new(now.AddMinutes(-3), 2, "combat", "Tackled", RuleId: "fight.tackle",
                Id: Guid.Parse("16700000-0000-0000-0000-000000000001"), Delivery: new("demo-tackle", 3, "Tackled", 1,
                    "Demo Pilot", "Amamake", now.AddMinutes(-3), now.AddMinutes(-3).AddSeconds(20), now.AddHours(24),
                    AwayAlerts.Tackle, Source: "Hostile Pilot · Demo Ship")),
        });
    }

    // ---- public surface for the tools, the desktop and the web page ----

    /// <summary>The current settings snapshot (never change it; use <see cref="Configure"/>).</summary>
    public ComputerConfig Config => Settings.Current;

    public object Status()
    {
        var config = Settings.Current;
        var fix = _pilot.Now;
        return new
        {
            running = Active,
            note = Active ? null : "Another board computer (desktop or --computer) is the active one, or startup failed; this one is passive.",
            static_data_setup = _setup.Progress ?? _setup.DownloadProblem,
            since = _started,
            character = fix.Who?.Name,
            online = fix.Online,
            system = fix.SystemName,
            systems_watched = fix.Near.Count,
            radius = fix.Radius,
            voice = config.Voice,
            killfeed = config.Killfeed ? $"on ({_killfeed.KillsSeen} kills processed)" : "off",
            killfeed_sources = _killfeed.Diagnostics(),
            chat_intel = config.ChatIntel ? string.Join(", ", config.IntelChannels) : "off",
            combat_alerts = config.CombatAlerts,
            watchers = config.Watchers,
            alert_log = Journal.Path,
            esi = new
            {
                compatibility_date = _me.Client.CompatibilityDate,
                budgets = _me.Client.Budgets.Select(b => $"{b.Group}: {b.Remaining}/{b.Limit} per {b.Window}").ToList(),
                unhealthy_routes = _me.Client.UnhealthyRoutes
            },
            last_alerts = Recent(5)
        };
    }

    public List<Alert> Recent(int count, DateTime? since = null) => _bus.Recent(Math.Max(count, AlertJournal.Keep), since)
        .Where(a => a.Kind != "combat" || FightCallText.Live(a.RuleId))
        .TakeLast(count)
        .Select(a => a with
        {
            Text = FightCallText.ForDisplay(a.RuleId, a.Text),
            Speech = a.Speech is { } speech ? FightCallText.ForDisplay(a.RuleId, speech) : null
        }).ToList();

    /// <summary>Change settings on a copy (see <see cref="SettingsStore.Update"/>): a change that throws leaves them as they were.</summary>
    public void Configure(Action<ComputerConfig> change) => Settings.Update(change);

    /// <summary>Raise an alert from outside the engine (clipboard intel in the desktop board).</summary>
    public void Announce(int priority, string kind, string text, string? speech = null, AlertFacts? facts = null)
    {
        using var owner = Settings.Ownership.TryEnter();
        if (owner is not null) _bus.Raise(priority, kind, text, speech, facts: facts);
    }

    /// <summary>The structured event journal (events.jsonl) the recent alerts are read from.</summary>
    public AlertJournal Journal => _bus.Journal;

    /// <param name="raisedAt">When the line was asked for (a remote caller's time); lines that waited too long are dropped.</param>
    public void Say(string text, int priority = 1, DateTime? raisedAt = null) => _voice.Say(text, priority, raisedAt);

    internal void MuteSpeechFor(TimeSpan duration) => _voice.MuteFor(duration);
    internal void ResumeSpeech() => _voice.ResumeSpeech();
    internal DateTime? AlertsMutedUntil => _voice.AlertsMutedUntil;
    internal void MuteAlertsFor(TimeSpan duration)
    {
        _voice.MuteAlertsFor(duration);
        _bus.ClearLive();
    }
    internal void ResumeAlerts() => _voice.ResumeAlerts();

    internal string DataFolder => _options.Folder;

    internal Ambient Ambient => _voice.Ambient;


    /// <summary>The pilot's current system (0 = unknown).</summary>
    public long SystemId => _pilot.Now.SystemId;

    /// <summary>Jumps from the pilot to a system, up to 12 (null: farther or unknown).</summary>
    public int? JumpsTo(long systemId) => _pilot.JumpsTo(systemId);

    /// <summary>"the Amamake gate" from a stargate's ID.</summary>
    public string GateName(long gateId) => _killfeed.GateName(gateId);

    public ThreatField Threats => _killfeed.Threats;

    /// <summary>Last Local and d-scan pastes, to report what changed.</summary>
    public ScanMemory Scans { get; }

    /// <summary>Camps and gangs within 10 jumps, for the phone and voice.</summary>
    public object ThreatSnapshot() => _killfeed.ThreatSnapshot();

    /// <summary>One spoken line for "threats".</summary>
    public string ThreatSpoken() => _killfeed.ThreatSpoken();

    /// <summary>The followed pilot's state from the game log, an immutable copy (null before any log line).</summary>
    public PilotSession.Snapshot? Session => _gamelog.Session;

    internal T ForCharacter<T>(long? characterId, Func<PilotFix, T> action) => _pilot.ForCharacter(characterId, action);
    internal PilotFix FollowedPilot => _pilot.Now;
    internal PilotFix PilotFixFor(long pilotId) => _pilot.FixFor(pilotId);
    internal PilotFix[] PilotFixes() => _pilot.Pilots();
    internal T ForPilot<T>(long? pilotId, Func<PilotFix, T> action) => _pilot.ForPilot(pilotId, action);
    internal FightState FightFor(long pilotId) => _gamelog.FightFor(pilotId);
    internal PilotSession.Snapshot? SessionFor(long? pilotId) => _gamelog.SessionFor(pilotId);
    internal FightState.CombatCue[] CombatCues(PilotFix fix)
        => Config is { Enabled: true, CombatAlerts: true } && Config.Events.GetValueOrDefault("combat")?.Enabled != false
            && AlertsMutedUntil is null ? _gamelog.CombatCues(fix, Now) : [];
    internal bool KnowsPilot(long characterId) => FollowedPilot.Who?.CharacterId == characterId
        || _me.Characters.Any(p => p.CharacterId == characterId);
    internal DateTime UtcNow => Now;

    internal FightState.MissionProgress? FlightMission(PilotFix fix)
        => Active && Config.Enabled && fix.Online && fix.Who is not null
            && _gamelog.SessionFor(fix.Who.CharacterId)?.State == PilotSession.Where.InSpace
            && FightFor(fix.Who.CharacterId).TrackedMission() is { Next: not null } tracking ? tracking : null;


    internal PilotNow PilotState(long? characterId) => ForPilot(characterId, fix =>
    {
        var s = _gamelog.SessionFor(fix.Who?.CharacterId);
        var now = Now;
        return new PilotNow(
            fix.Who?.Name,
            s?.State.ToString(),
            s?.System ?? fix.SystemName,
            s?.Station,
            s?.Autopilot,
            s?.InCombat(now),
            s is null || s.LastLine == default ? null : s.LastLine,
            s?.Current(now),
            fix.Who?.CharacterId);
    });

    /// <summary>The live fight rebuilt from the combat log (its writer is the log loop; readers take <see cref="FightNow"/>).</summary>
    public FightState Fight => _gamelog.Fight;

    /// <summary>The fight now, as one consistent immutable copy.</summary>
    public FightState.View FightNow() => _gamelog.Fight.Read(Now);

    /// <summary>Pilot input ("armor sixty") or a measured reading pins the HP estimate.</summary>
    public void FightAnchor(double? shield, double? armor, double? hull, string source) => _gamelog.FightAnchor(shield, armor, hull, source);

    /// <summary>Fly this mission: show its next trigger.</summary>
    public void FightMission(string title, List<FightState.MissionWave>? waves) => _gamelog.FightMission(title, waves);

    public object FightSnapshot() => _gamelog.FightSnapshot();


    /// <summary>For tools: the briefing for the followed (or given) character.</summary>
    public Task<List<string>> BriefingAsync(long? characterId, CancellationToken stop) => _briefing.BriefingAsync(characterId, stop);

    /// <summary>Optional modules loaded in this instance and their task status.</summary>
    public IReadOnlyList<ModuleLoader.Loaded> Modules => _modules.Modules;

    /// <summary>The latest measured ship state from a module, if any (null when stale, over 5 s old).</summary>
    public ShipStateReading? ShipState => _modules.ShipState;

    // ---- main loop ----

    // The host must wait for writes already admitted, even after its usual shutdown timeout.
    public override Task StopAsync(CancellationToken cancellationToken) => base.StopAsync(CancellationToken.None);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(stop, _lifetime?.ApplicationStopping ?? default);
        try
        {
            var acquired = await Settings.Ownership.RunAsync(EngineOwnership.MutexName,
                _options.ExitIfPassive ? TimeSpan.FromSeconds(5) : Timeout.InfiniteTimeSpan,
                Settings.LoadForOwner, RunOwnedAsync, stopping.Token,
                _options.Host == "desktop" ? ct => EngineChannelServer.AskHeadlessEngineToYieldAsync(EngineChannel.PipeName, ct, _scope) : null);
            if (!acquired && !stopping.IsCancellationRequested)
            {
                _logger.LogInformation("Board computer: another engine host is active; exiting");
                _lifetime?.StopApplication();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { _activated.TrySetCanceled(stopping.Token); }
    }

    internal async Task RunChannelAsync(Func<CancellationToken, Task> serve, CancellationToken stop)
    {
        try
        {
            await WhenActive.WaitAsync(stop);
            using var owner = Settings.Ownership.TryEnter();
            if (owner is null) return;
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(stop, _ownerStop);
            await serve(stopped.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || _ownerStop.IsCancellationRequested || WhenActive.IsCanceled) { }
    }

    internal async Task RunOwnedAsync(CancellationToken stop)
    {
        _ownerStop = stop;
        _started = Now;
        OnSettingsChanged();
        _logger.LogInformation("Board computer: active");
        _activated.TrySetResult();

        var setup = Task.Run(() => PrepareStaticDataAsync(stop), stop);
        var map = Task.Run(() => _position.RunSdeAsync(stop), stop);
        var baseline = Settings.Current.DangerBaseline ? RefreshBaselineAsync(stop) : Task.CompletedTask;
        await Task.WhenAll(_features.Select(f => Guard(f.Name, f.RunAsync, stop)).Append(setup).Append(map).Append(baseline));
    }

    private async Task PrepareStaticDataAsync(CancellationToken stop)
    {
        // Setup can wait on the network while local features run.
        if (!_setup.SdeInstalled || !_setup.StaticsInstalled)
            _setupStatus = "Downloading EVE data (~100 MB)…";
        try
        {
            await _setup.EnsureRequiredAsync(stop);
            _setupStatus = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Static data download failed");
            _setupStatus = "Static data unavailable";
        }
    }

    private async Task RefreshBaselineAsync(CancellationToken stop)
    {
        try { await _setup.RefreshDangerBaselineAsync(stop); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TimeoutException or TaskCanceledException)
        {
            _logger.LogInformation("Danger baseline not refreshed: {Message}", ex.Message);
        }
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
                await Task.Delay(TimeSpan.FromSeconds(30), _time, stop);
            }
        }
    }
}
