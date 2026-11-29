using EveBoardComputer.Modules;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class BoardComputer
{
    private List<ModuleLoader.Loaded> _modules = [];
    private ShipStateReading? _shipState;

    /// <summary>Optional modules running in this instance.</summary>
    public IReadOnlyList<ModuleLoader.Loaded> Modules => _modules;

    /// <summary>The latest measured ship state from a module, if any (null when stale, over 5 s old).</summary>
    public ShipStateReading? ShipState => _shipState is { } s && DateTime.UtcNow - s.Time < TimeSpan.FromSeconds(5) ? s : null;

    private void StartModules(CancellationToken stop)
    {
        var (loadedModules, notApproved) = ModuleLoader.LoadAll(_logger, _config.ApprovedModules);
        _modules = loadedModules;
        foreach (var f in notApproved)
            Raise(1, "status", $"Optional module {f.Name} is not approved (new or changed file): approve it in the board computer window, Data page.");
        foreach (var loaded in _modules)
        {
            var m = loaded.Module;
            _logger.LogInformation("Optional module: {Name}{Grey}", m.Name, m.GreyArea ? " (grey area)" : "");
            var host = new Host(this, m.Name, Path.GetDirectoryName(loaded.Path)!);
            _ = Task.Run(async () =>
            {
                try { await m.RunAsync(host, stop); }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    // A module's failure must never take the board computer down
                    _logger.LogWarning(ex, "Optional module {Name} stopped", m.Name);
                    Raise(1, "status", $"Optional module {m.Name} stopped: {ex.Message}");
                }
            }, stop);
        }
        if (_modules.Count > 0)
            Raise(0, "status", $"Optional modules: {string.Join(", ", _modules.Select(x => x.Module.Name + (x.Module.GreyArea ? " (grey area)" : "")))}.");
    }

    private sealed class Host(BoardComputer computer, string name, string folder) : IModuleHost
    {
        public ILogger Logger => computer._logger;
        public string Folder => folder;
        public void Announce(int priority, string text, string? speech = null) => computer.Raise(Math.Clamp(priority, 0, 2), "module", $"{name}: {text}", speech);
        public void Report(ShipStateReading reading)
        {
            computer._shipState = reading with { Source = name };
            // A measured reading pins the fight's HP estimate
            if (reading.Shield is not null || reading.Armor is not null || reading.Hull is not null)
                computer.FightAnchor(reading.Shield, reading.Armor, reading.Hull, $"measured ({name})");
        }
    }
}
