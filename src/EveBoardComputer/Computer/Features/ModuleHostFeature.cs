using System.Text.Json;
using EveBoardComputer.Modules;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Optional modules from the data folder (none in releases; the pilot builds and approves them):
/// loads them once at start when enabled, runs each on its own task, and gives them a narrow host
/// (announce, report a measured reading, read the pilot and the fight).
/// </summary>
public sealed class ModuleHostFeature : IBoardFeature
{
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly GameLogFeature _gamelog;
    private readonly ILogger _logger;
    private List<ModuleLoader.Loaded> _modules = [];
    private volatile ShipStateReading? _shipState;
    private int _started;

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public ModuleHostFeature(SettingsStore settings, AlertBus alerts, IPilotContext pilot, GameLogFeature gamelog, ILogger<ModuleHostFeature> logger, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _gamelog = gamelog;
        _logger = logger;
    }

    public string Name => "modules";

    /// <summary>Optional modules running in this instance (only an engine host loads them).</summary>
    public IReadOnlyList<ModuleLoader.Loaded> Modules => _modules;

    /// <summary>The latest measured ship state from a module, if any (null when stale, over 5 s old).</summary>
    public ShipStateReading? ShipState => _shipState is { } s && Now - s.Time < TimeSpan.FromSeconds(5) ? s : null;

    /// <summary>Loads the modules once and waits for them to stop.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        if (_settings.Current.OptionalModules && Interlocked.Exchange(ref _started, 1) == 0)
            await RunModulesAsync(stop);
    }

    private async Task RunModulesAsync(CancellationToken stop)
    {
        var result = ModuleLoader.LoadAll(_logger, _settings.Current.ApprovedModules);
        _modules = result.Loaded;
        foreach (var f in result.NotApproved)
            _alerts.Raise(1, "status", $"Optional module {f.Name} is not approved (new or changed file): approve it in the board computer window, Data page.",
                facts: new AlertFacts("module.not_approved", Subject: f.Name));
        foreach (var f in result.Failed)
            _alerts.Raise(1, "status", $"Optional module {f.Module.Name} was not loaded: {f.Reason}.", facts: new AlertFacts("module.failed", Subject: f.Module.Name));
        var running = new List<(ModuleLoadContext Context, Task Run)>();
        foreach (var loaded in _modules)
        {
            var m = loaded.Module;
            _logger.LogInformation("Optional module: {Name}{Grey} (module API {Api})", m.Name, m.GreyArea ? " (grey area)" : "", ModuleApi.Version);
            var host = new Host(this, m.Name, loaded.Context.Folder);
            running.Add((loaded.Context, Task.Run(async () =>
            {
                try { await m.RunAsync(host, stop); }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    // A module's failure must never take the board computer down
                    _logger.LogWarning(ex, "Optional module {Name} stopped", m.Name);
                    _alerts.Raise(1, "status", $"Optional module {m.Name} stopped: {ex.Message}", facts: new AlertFacts("module.stopped", Subject: m.Name));
                }
            }, CancellationToken.None)));
        }
        // Once every module of a DLL has stopped, let its load context go
        var contexts = running.GroupBy(r => r.Context).Select(async group =>
        {
            try { await Task.WhenAll(group.Select(g => g.Run)); }
            finally { group.Key.Unload(); }
        }).ToArray();
        if (_modules.Count > 0)
            _alerts.Raise(0, "status", $"Optional modules: {string.Join(", ", _modules.Select(x => x.Module.Name + (x.Module.GreyArea ? " (grey area)" : "")))}.",
                facts: new AlertFacts("module.loaded", Payload: new { modules = _modules.Select(x => x.Module.Name).ToList() }));
        await Task.WhenAll(contexts);
    }

    /// <summary>The pilot as a module sees it.</summary>
    private PilotContext PilotForModules()
    {
        var s = _gamelog.Session;
        var fix = _pilot.Now;
        return new PilotContext(fix.Who?.Name, s?.System ?? fix.SystemName, s?.Station, s?.State.ToString(), s?.Autopilot,
            s?.InCombat(Now), s is null || s.LastLine == default ? null : s.LastLine);
    }

    /// <summary>The fight as a module sees it.</summary>
    private FightContext FightForModules()
    {
        var now = Now;
        var f = _gamelog.Fight.Read(now); // one consistent copy: the log loop keeps writing the live fight
        var hp = f.Hp;
        return new FightContext(f.Active, f.Verdict.ToString(), f.Ship?.Ship,
            FightState.View.Part(hp.ShieldMid, f.Ship?.Shield), FightState.View.Part(hp.ArmorMid, f.Ship?.Armor), FightState.View.Part(hp.HullMid, f.Ship?.Hull),
            f.IncomingDps, f.OutgoingDps, f.MissionTitle);
    }

    private sealed class Host(ModuleHostFeature owner, string name, string folder) : IModuleHost
    {
        public string Folder => folder;
        public IModuleSettings Settings { get; } = new ModuleSettings(Path.Combine(folder, "settings.json"));

        public void Log(ModuleLogLevel level, string message, Exception? error = null)
            => owner._logger.Log(level switch
            {
                ModuleLogLevel.Debug => LogLevel.Debug,
                ModuleLogLevel.Warning => LogLevel.Warning,
                ModuleLogLevel.Error => LogLevel.Error,
                _ => LogLevel.Information
            }, error, "Module {Module}: {Message}", name, message);

        public void Announce(int priority, string text, string? speech = null)
            => owner._alerts.Raise(Math.Clamp(priority, 0, 2), "module", $"{name}: {text}", speech, facts: new AlertFacts("module.announce", Subject: name));

        public void Report(ModuleReading reading)
        {
            switch (reading)
            {
                case ShipStateReading ship:
                    owner._shipState = ship with { Source = name };
                    // A measured reading pins the fight's HP estimate
                    if (ship.Shield is not null || ship.Armor is not null || ship.Hull is not null)
                        owner._gamelog.FightAnchor(ship.Shield, ship.Armor, ship.Hull, $"measured ({name})");
                    break;
                // Kinds from a newer API minor than this app knows are ignored
            }
        }

        public PilotContext Pilot => owner.PilotForModules();
        public FightContext Fight => owner.FightForModules();
    }

    /// <summary>A module's own settings: a flat JSON object in its folder.</summary>
    internal sealed class ModuleSettings(string path) : IModuleSettings
    {
        private readonly object _gate = new();
        private Dictionary<string, string>? _values;

        private Dictionary<string, string> Values()
        {
            if (_values is not null) return _values;
            try
            {
                _values = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) : null;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            return _values ??= [];
        }

        public string? Get(string key)
        {
            lock (_gate) return Values().GetValueOrDefault(key);
        }

        public void Set(string key, string? value)
        {
            lock (_gate)
            {
                var values = Values();
                if (value is null) values.Remove(key);
                else values[key] = value;
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, path, overwrite: true);
            }
        }
    }
}
