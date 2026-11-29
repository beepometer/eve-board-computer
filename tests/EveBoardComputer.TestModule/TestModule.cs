using EveBoardComputer.Modules;

namespace EveBoardComputer.TestModule;

/// <summary>Announces, keeps a setting, reads the pilot and reports a ship state, then ends.</summary>
public sealed class ProbeModule : IOptionalModule
{
    public string Name => "Probe";
    public string Description => "Test module";
    public bool GreyArea => false;

    public Task RunAsync(IModuleHost host, CancellationToken stop)
    {
        var runs = int.TryParse(host.Settings.Get("runs"), out var n) ? n : 0;
        host.Settings.Set("runs", (runs + 1).ToString());
        host.Log(ModuleLogLevel.Information, "probe running");
        host.Announce(0, $"probe run {runs + 1} for {host.Pilot.Character ?? "nobody"}");
        host.Report(new ShipStateReading(DateTime.UtcNow, 0.5, 1, 1, null));
        return host.Settings.Get("hold") == "yes" ? Task.Delay(Timeout.InfiniteTimeSpan, stop) : Task.CompletedTask;
    }
}

public sealed class GenericProbeModule<T> : IOptionalModule
{
    public string Name => "Generic";
    public string Description => "Open generic test module";
    public bool GreyArea => false;
    public Task RunAsync(IModuleHost host, CancellationToken stop) => Task.CompletedTask;
}
