using System.Reflection;
using System.Runtime.Loader;
using EveBoardComputer.Computer;
using EveBoardComputer.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Modules;

public sealed class TestModule : IOptionalModule
{
    public string Name => "Test";
    public string Description => "test";
    public Task RunAsync(IModuleHost host, CancellationToken stop) => Task.CompletedTask;
}

public abstract class AbstractModule : IOptionalModule
{
    public string Name => "Abstract";
    public string Description => "";
    public Task RunAsync(IModuleHost host, CancellationToken stop) => Task.CompletedTask;
}

[Collection("DataPaths")]
public sealed class ModuleLoaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-modules-" + Guid.NewGuid().ToString("N"));

    /// <summary>The test module (built against the abstractions only), installed as modules\TestModule\TestModule.dll.</summary>
    private string Install(string name = "TestModule", string? folder = null)
    {
        var dir = Path.Combine(folder ?? _folder, name);
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, name + ".dll");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "TestModule", "TestModule.dll"), dll);
        return dll;
    }

    private ModuleLoader.Result Load(IReadOnlyDictionary<string, string> approved)
        => ModuleLoader.LoadAll(NullLogger.Instance, approved, _folder);

    private Dictionary<string, string> ApproveAll() => ModuleLoader.Scan(_folder).ToDictionary(f => f.Name, f => f.Sha256);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public void FindsConcreteModules_Only()
    {
        var found = Assert.Single(ModuleLoader.FindIn(typeof(ModuleLoaderTests).Assembly));
        Assert.Equal("Test", found.Name);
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
        Assert.False(ModuleApi.Supports(new Version(1, 0)));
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
    public void ApprovedModule_LoadsInItsOwnProcessLifetimeContext_SharingTheAbstractions()
    {
        Install();
        var result = Load(ApproveAll());
        Assert.Empty(result.Failed);
        Assert.Empty(result.NotApproved);
        var loaded = Assert.Single(result.Loaded);
        Assert.Equal("Probe", loaded.Module.Name);

        var context = AssemblyLoadContext.GetLoadContext(loaded.Module.GetType().Assembly);
        Assert.IsType<ModuleLoadContext>(context);
        Assert.NotSame(AssemblyLoadContext.Default, context);
        Assert.False(context!.IsCollectible);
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
        var host = new RecordingHost(Path.GetDirectoryName(loaded.Path)!);
        await loaded.Module.RunAsync(host, default);
        await loaded.Module.RunAsync(host, default);

        Assert.Equal(["probe run 1 for Demo Pilot", "probe run 2 for Demo Pilot"], host.Said);
        var ship = Assert.IsType<ShipStateReading>(host.Readings[0]);
        Assert.Equal(0.5, ship.Shield);
        // Settings persist in the module's own folder
        Assert.Equal("2", new ModuleHostFeature.ModuleSettings(Path.Combine(Path.GetDirectoryName(loaded.Path)!, "settings.json")).Get("runs"));
    }

    [Fact]
    public async Task CompletedModuleIsStoppedWhileAnotherModuleKeepsRunning()
    {
        var previous = DataPaths.Current;
        DataPaths.Root = _folder;
        try
        {
            var done = Install(folder: ModuleLoader.Folder);
            var waiting = Install("WaitingProbe", ModuleLoader.Folder);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(waiting)!, "settings.json"), """{"hold":"yes"}""");
            using var services = CreateEngineServices();
            var settings = services.GetRequiredService<SettingsStore>();
            settings.Freeze(new ComputerConfig
            {
                OptionalModules = true,
                Voice = false,
                ApprovedModules = ModuleLoader.Scan().ToDictionary(module => module.Name, module => module.Sha256)
            });
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var announces = 0;
            services.GetRequiredService<AlertBus>().Raised += alert =>
            {
                if (alert.Kind == "module" && Interlocked.Increment(ref announces) == 2) started.TrySetResult();
            };

            using var stop = new CancellationTokenSource();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var host = services.GetRequiredService<ModuleHostFeature>();
            var modules = host.RunAsync(stop.Token);
            try
            {
                await started.Task.WaitAsync(timeout.Token);
                var completed = host.Modules.Single(module => module.Path == done);
                var running = host.Modules.Single(module => module.Path == waiting);
                while (completed.Running) await Task.Delay(10, timeout.Token);
                Assert.True(running.Running);
                Assert.False(modules.IsCompleted);
                Assert.False(AssemblyLoadContext.GetLoadContext(completed.Module.GetType().Assembly)!.IsCollectible);
                await stop.CancelAsync();
                await modules.WaitAsync(timeout.Token);
                Assert.False(running.Running);
                Assert.False(completed.Running);
            }
            finally
            {
                await stop.CancelAsync();
                await modules.WaitAsync(timeout.Token);
            }
        }
        finally { DataPaths.Current = previous; }
    }

    [Fact]
    public async Task HostReportsApprovalNeededAndLoadedModules()
    {
        var previous = DataPaths.Current;
        DataPaths.Root = _folder;
        try
        {
            Install(folder: ModuleLoader.Folder);
            var approved = ModuleLoader.Scan().ToDictionary(module => module.Name, module => module.Sha256);
            Install("Pending", ModuleLoader.Folder);
            using var services = CreateEngineServices();
            services.GetRequiredService<SettingsStore>().Freeze(new ComputerConfig
            {
                OptionalModules = true,
                Voice = false,
                ApprovedModules = approved
            });
            var host = services.GetRequiredService<ModuleHostFeature>();
            await host.RunAsync(default);

            Assert.Equal("Probe", Assert.Single(host.Modules).Module.Name);
            var alerts = services.GetRequiredService<AlertBus>().Recent(10);
            var approval = Assert.Single(alerts, alert => alert.RuleId == "module.not_approved");
            Assert.Equal(0, approval.Priority);
            Assert.Equal("Approve Pending in Settings → Diagnostics → Modules.", approval.Text);
            var loaded = Assert.Single(alerts, alert => alert.RuleId == "module.loaded");
            Assert.Equal("Loaded modules · Probe", loaded.Text);
        }
        finally { DataPaths.Current = previous; }
    }

    private ServiceProvider CreateEngineServices()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true
        });
        builder.Configuration["DataPath"] = _folder;
        builder.Configuration["Computer:DataPath"] = _folder;
        builder.AddEveCore().AddBoardComputerEngine("desktop", exitIfPassive: false);
        return builder.Services.BuildServiceProvider();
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
