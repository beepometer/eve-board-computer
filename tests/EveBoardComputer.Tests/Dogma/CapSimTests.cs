using EveBoardComputer.Dogma;

namespace EveBoardComputer.Tests.Dogma;

public sealed class CapSimTests
{
    [Fact]
    public void ReadyInjectorCoversSimultaneousDrainInEitherInputOrder()
    {
        var drain = new CapSim.Module(10, 80, 0, 0);
        var injector = new CapSim.Module(10, -60, 0, 0);

        // With negligible recharge, the 120 GJ capacitor can sustain six activations.
        var drainFirst = CapSim.Run(120, 1e10, [drain, injector]);
        var injectorFirst = CapSim.Run(120, 1e10, [injector, drain]);
        Assert.False(drainFirst.Stable);
        Assert.Equal(60, drainFirst.LastsSeconds);
        Assert.Equal(drainFirst, injectorFirst);
    }
}
