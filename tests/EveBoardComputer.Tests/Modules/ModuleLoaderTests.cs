using System.Reflection;
using System.Runtime.Loader;
using EveBoardComputer.Computer;
using EveBoardComputer.Modules;
using Microsoft.Extensions.Logging.Abstractions;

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

public sealed class ModuleLoaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-modules-" + Guid.NewGuid().ToString("N"));
    private readonly List<ModuleLoadContext> _contexts = [];

    /// <summary>The test module (built against the abstractions only), installed as modules\TestModule\TestModule.dll.</summary>
    private string Install()
    {
        var dir = Path.Combine(_folder, "TestModule");
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, "TestModule.dll");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "TestModule", "TestModule.dll"), dll);
        return dll;
    }

    private ModuleLoader.Result Load(IReadOnlyDictionary<string, string> approved)
    {
        var result = ModuleLoader.LoadAll(NullLogger.Instance, approved, _folder);
        _contexts.AddRange(result.Loaded.Select(l => l.Context).Distinct());
        return result;
    }

    private Dictionary<string, string> ApproveAll() => ModuleLoader.Scan(_folder).ToDictionary(f => f.Name, f => f.Sha256);

    public void Dispose()
    {
        foreach (var c in _contexts) c.Unload();
        try { Directory.Delete(_folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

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

    [Fact]
    public void ApiVersion_IsTheAbstractionsAssemblyVersion()
    {
        var v = typeof(IOptionalModule).Assembly.GetName().Version!;
        Assert.Equal(ModuleApi.Version, new Version(v.Major, v.Minor));
        Assert.True(ModuleApi.Supports(ModuleApi.Version));
        Assert.False(ModuleApi.Supports(new Version(ModuleApi.Major + 1, 0)));
        Assert.False(ModuleApi.Supports(new Version(ModuleApi.Major, ModuleApi.Minor + 1)));
    }

    [Fact]
    public void Abstractions_HaveNoWindowsOrPackageDependencies()
    {
        var refs = typeof(IOptionalModule).Assembly.GetReferencedAssemblies().Select(r => r.Name!).ToList();
        Assert.All(refs, r => Assert.True(ModuleLoadContext.IsFramework(r), r));
        Assert.DoesNotContain(refs, r => r.Contains("Windows.Forms") || r.StartsWith("Microsoft.Extensions"));
    }

    [Fact]
    public void ApprovedModule_LoadsInItsOwnCollectibleContext_SharingTheAbstractions()
    {
        Install();
        var result = Load(ApproveAll());
        Assert.Empty(result.Failed);
        Assert.Empty(result.NotApproved);
        var loaded = Assert.Single(result.Loaded);
        Assert.Equal("Probe", loaded.Module.Name);

        var context = AssemblyLoadContext.GetLoadContext(loaded.Module.GetType().Assembly);
        Assert.Same(loaded.Context, context);
        Assert.NotSame(AssemblyLoadContext.Default, context);
        Assert.True(context!.IsCollectible);
        // One IOptionalModule type: the module's interface is the app's
        Assert.Contains(typeof(IOptionalModule), loaded.Module.GetType().GetInterfaces());
        Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(typeof(IOptionalModule).Assembly));
    }

    [Fact]
    public async Task ApprovedAssembly_SkipsOpenGenericAndRunsConcreteModule()
    {
        Install();
        var result = Load(ApproveAll());
        Assert.Empty(result.Failed);
        var loaded = Assert.Single(result.Loaded);
        Assert.Contains(loaded.Module.GetType().Assembly.GetExportedTypes(), t => t.ContainsGenericParameters);
        var host = new RecordingHost(loaded.Context.Folder);
        await loaded.Module.RunAsync(host, default);
        await loaded.Module.RunAsync(host, default);

        Assert.Equal(["probe run 1 for Demo Pilot", "probe run 2 for Demo Pilot"], host.Said);
        var ship = Assert.IsType<ShipStateReading>(host.Readings[0]);
        Assert.Equal(0.5, ship.Shield);
        // Settings persist in the module's own folder
        Assert.Equal("2", new ModuleHostFeature.ModuleSettings(Path.Combine(loaded.Context.Folder, "settings.json")).Get("runs"));
    }

    [Fact]
    public void UnapprovedOrChangedModule_IsNotLoaded()
    {
        var dll = Install();
        var unapproved = Load(new Dictionary<string, string>());
        Assert.Empty(unapproved.Loaded);
        Assert.Equal("TestModule", Assert.Single(unapproved.NotApproved).Name);

        var approved = ApproveAll();
        File.AppendAllText(dll, " "); // a changed file needs approving again
        var changed = Load(approved);
        Assert.Empty(changed.Loaded);
        Assert.Single(changed.NotApproved);
    }

    [Fact]
    public void Approval_CoversTheModulesOwnDependencies()
    {
        var dll = Install();
        var single = ModuleLoader.Scan(_folder).Single().Sha256;
        using (var f = File.OpenRead(dll))
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)), single); // one DLL: its plain SHA-256
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(dll)!, "Helper.dll"), "not really a dll");
        Assert.NotEqual(single, ModuleLoader.Scan(_folder).Single().Sha256);
    }

    [Fact]
    public void ModuleContext_RefusesTheAppAndItsPackages()
    {
        var context = new ModuleLoadContext("refuse", _folder);
        _contexts.Add(context);
        Assert.ThrowsAny<FileLoadException>(() => context.LoadFromAssemblyName(typeof(ModuleLoader).Assembly.GetName()));
        Assert.ThrowsAny<FileLoadException>(() => context.LoadFromAssemblyName(new AssemblyName("ModelContextProtocol.Core")));
        // .NET itself and the abstractions come from the app's context
        Assert.Same(typeof(IOptionalModule).Assembly, context.LoadFromAssemblyName(typeof(IOptionalModule).Assembly.GetName()));
        Assert.Same(typeof(Enumerable).Assembly, context.LoadFromAssemblyName(typeof(Enumerable).Assembly.GetName()));
    }

    [Fact]
    public void ModuleBuiltAgainstTheApp_IsIncompatible()
    {
        // This test assembly references the app, as modules did before the abstractions
        Assert.Contains("references the app", ModuleLoader.Incompatible(typeof(ModuleLoaderTests).Assembly));
        Assert.Contains("does not reference", ModuleLoader.Incompatible(typeof(Enumerable).Assembly));
    }

    private sealed class RecordingHost(string folder) : IModuleHost
    {
        public List<string> Said { get; } = [];
        public List<ModuleReading> Readings { get; } = [];
        public string Folder => folder;
        public IModuleSettings Settings { get; } = new ModuleHostFeature.ModuleSettings(Path.Combine(folder, "settings.json"));
        public void Log(ModuleLogLevel level, string message, Exception? error = null) { }
        public void Announce(int priority, string text, string? speech = null) => Said.Add(text);
        public void Report(ModuleReading reading) => Readings.Add(reading);
        public PilotContext Pilot => new("Demo Pilot", "Hek", null, "InSpace", false, false, null);
        public FightContext Fight => new(false, "Idle", null, null, null, null, 0, 0, null);
    }
}
