using EveBoardComputer.Modules;

namespace EveBoardComputer.Optional.Example;

/// <summary>
/// Template for an optional module: says hello once (counting its starts in its own settings),
/// mentions when the followed pilot changes system, then waits until the app stops.
/// </summary>
public sealed class ExampleModule : IOptionalModule
{
    public string Name => "Example";
    public string Description => "Template module: announces itself and system changes.";
    public bool GreyArea => false;

    public async Task RunAsync(IModuleHost host, CancellationToken stop)
    {
        var starts = (int.TryParse(host.Settings.Get("starts"), out var n) ? n : 0) + 1;
        host.Settings.Set("starts", starts.ToString());
        host.Log(ModuleLogLevel.Information, $"started ({starts}x so far, module API {ModuleApi.Version})");
        host.Announce(0, "Example module loaded.");

        string? last = null;
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await tick.WaitForNextTickAsync(stop))
            {
                // Snapshots: read them again each time
                var system = host.Pilot.System;
                if (system is not null && last is not null && system != last)
                    host.Announce(0, $"Now in {system}.");
                last = system ?? last;
            }
        }
        catch (OperationCanceledException) { }
    }
}
