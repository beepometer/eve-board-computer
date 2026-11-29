using EveBoardComputer.Modules;

namespace EveBoardComputer.Tests.Modules;

public sealed class TestModule : IOptionalModule
{
    public string Name => "Test";
    public string Description => "test";
    public bool GreyArea => true;
    public Task RunAsync(IModuleHost host, CancellationToken stop) => Task.CompletedTask;
}

public abstract class AbstractModule : IOptionalModule
{
    public string Name => "Abstract";
    public string Description => "";
    public bool GreyArea => false;
    public Task RunAsync(IModuleHost host, CancellationToken stop) => Task.CompletedTask;
}

public sealed class ModuleLoaderTests
{
    [Fact]
    public void FindsConcreteModules_Only()
    {
        var found = ModuleLoader.FindIn(typeof(ModuleLoaderTests).Assembly).ToList();
        Assert.Single(found);
        Assert.Equal("Test", found[0].Name);
        Assert.True(found[0].GreyArea);
    }

    [Fact]
    public void ReleaseAssembly_ContainsNoModules()
        => Assert.Empty(ModuleLoader.FindIn(typeof(ModuleLoader).Assembly));
}
