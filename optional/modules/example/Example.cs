using EveBoardComputer.Modules;

namespace EveBoardComputer.Optional.Example;

/// <summary>Template for an optional module: says hello once, then waits until the app stops.</summary>
public sealed class ExampleModule : IOptionalModule
{
    public string Name => "Example";
    public string Description => "Template module: announces itself once.";
    public bool GreyArea => false;

    public async Task RunAsync(IModuleHost host, CancellationToken stop)
    {
        host.Announce(0, "Example module loaded.");
        await Task.Delay(Timeout.Infinite, stop);
    }
}
