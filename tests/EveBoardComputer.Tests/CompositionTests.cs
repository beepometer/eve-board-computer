using EveBoardComputer.Computer;
using EveBoardComputer.Services.Abyss;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EveBoardComputer.Tests;

[CollectionDefinition("Process working directory", DisableParallelization = true)]
public sealed class WorkingDirectoryCollection { }

/// <summary>What each mode's container holds (nothing is started or resolved that would do work).</summary>
[Collection("Process working directory")]
public sealed class CompositionTests
{
    private static HostApplicationBuilder Builder() => Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = [],
        ContentRootPath = AppContext.BaseDirectory,
        DisableDefaults = true
    });

    private static bool Has<T>(IServiceCollection s) => s.Any(d => d.ServiceType == typeof(T));

    [Fact]
    public void McpMode_NeverRegistersTheEngine()
    {
        var b = Builder();
        b.AddEveCore().AddMcpSurface().AddRemoteBoardComputer();
        Assert.False(Has<BoardComputer>(b.Services));
        Assert.False(Has<EveBoardComputer.WebUi.WebUiServer>(b.Services));
        Assert.DoesNotContain(b.Services, d => d.ImplementationType == typeof(EngineChannelServer));
        using var sp = b.Services.BuildServiceProvider();
        Assert.IsType<RemoteBoardComputer>(sp.GetRequiredService<IBoardComputerView>());
        Assert.Equal(BackgroundServiceExceptionBehavior.Ignore, sp.GetRequiredService<IOptions<HostOptions>>().Value.BackgroundServiceExceptionBehavior);
    }

    [Fact]
    public void EngineMode_HostsEngineChannelAndWebUi()
    {
        var b = Builder();
        b.AddEveCore().AddBoardComputerEngine("tray", exitIfPassive: false).AddWebUi();
        Assert.True(Has<BoardComputer>(b.Services));
        Assert.True(Has<EveBoardComputer.WebUi.WebUiServer>(b.Services));
        Assert.Contains(b.Services, d => d.ImplementationType == typeof(EngineChannelServer));
        Assert.Contains(b.Services, d => d.ServiceType == typeof(IBoardComputerView) && d.ImplementationFactory is not null);
        Assert.DoesNotContain(b.Services, d => d.ServiceType.FullName?.StartsWith("ModelContextProtocol") == true);
        using var sp = b.Services.BuildServiceProvider();
        var options = sp.GetRequiredService<ComputerOptions>();
        Assert.Equal("tray", options.Host);
        Assert.False(options.ExitIfPassive);
        Assert.Equal(BackgroundServiceExceptionBehavior.Ignore, sp.GetRequiredService<IOptions<HostOptions>>().Value.BackgroundServiceExceptionBehavior);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EngineMode_ResolvesTheEngineAndEveryFeatureOnce(bool abyssEnabled)
    {
        var folder = Path.Combine(Path.GetTempPath(), "evebc-composition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var b = Builder();
            b.Configuration["Computer:DataPath"] = folder;
            if (abyssEnabled) b.Configuration["Abyss:Enabled"] = "true";
            b.AddEveCore().AddBoardComputerEngine("tray", exitIfPassive: false);
            Assert.Equal(abyssEnabled, Has<AbyssHistory>(b.Services));
            Assert.Equal(abyssEnabled, Has<AbyssPredictions>(b.Services));
            Assert.Equal(abyssEnabled, Has<AbyssTelemetry>(b.Services));
#if WINDOWS
            Assert.Equal(abyssEnabled, Has<AbyssHudSampler>(b.Services));
#endif
            using (var sp = b.Services.BuildServiceProvider())
            {
                // Constructing starts nothing: the features only run once the engine is active
                var computer = sp.GetRequiredService<BoardComputer>();
                var features = sp.GetServices<IBoardFeature>().ToList();
                string[] expected = [
                    "speech", "position", "killfeed", "hazard", "route", "chat", "gamelog",
#if WINDOWS
                    "abyss HUD",
#endif
                    "watchers", "contracts", "contract prefetch", "briefing", "modules", "trust", "assistant", "assistant watches"
                ];
                Assert.Equal(expected.Where(name => abyssEnabled || name != "abyss HUD"), features.Select(f => f.Name));
                Assert.Same(sp.GetRequiredService<GameLogFeature>(), features.OfType<GameLogFeature>().Single());
                Assert.Same(sp.GetRequiredService<PilotTracker>(), sp.GetRequiredService<IPilotContext>());
                Assert.Same(computer.Settings, sp.GetRequiredService<SettingsStore>());
                Assert.Equal(Path.Combine(folder, "events.jsonl"), computer.Journal.Path);
            }
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void OnDemandComputer_ExitsIfPassive()
    {
        var b = Builder();
        b.AddEveCore().AddBoardComputerEngine("computer", exitIfPassive: true);
        using var sp = b.Services.BuildServiceProvider();
        Assert.Equal("computer", sp.GetRequiredService<ComputerOptions>().Host);
        Assert.True(sp.GetRequiredService<ComputerOptions>().ExitIfPassive);
    }

    [Fact]
    public void ParentAndEngineResolveRelativeDataFoldersFromTheExecutableDirectory()
    {
        var previous = Directory.GetCurrentDirectory();
        var folder = Directory.CreateTempSubdirectory("evebc-paths-");
        try
        {
            (string Root, string Engine) Resolve(string workingDirectory, bool headless)
            {
                Directory.SetCurrentDirectory(folder.CreateSubdirectory(workingDirectory).FullName);
                var builder = Builder();
                builder.Configuration["DataPath"] = "data";
                builder.Configuration["Computer:DataPath"] = Path.Combine("data", "engine");
                var paths = new DataPathOptions(builder.Configuration["DataPath"], builder.Environment.ContentRootPath);
                builder.AddEveCore();
                if (headless) builder.AddBoardComputerEngine("computer", exitIfPassive: true);
                else builder.AddRemoteBoardComputer();
                using var host = builder.Build();
                return (paths.Root, host.Services.GetRequiredService<ComputerOptions>().Folder);
            }

            var parent = Resolve("parent", headless: false);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "data"), parent.Root);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "data", "engine"), parent.Engine);
            Assert.Equal(parent, Resolve("child", headless: true));
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ThirdPartyClient_NamedAfterItsService()
    {
        var s = new ServiceCollection();
        s.AddThirdPartyHttpClient<CompositionTests>("test-agent/1.0", TimeSpan.FromSeconds(7));
        using var sp = s.BuildServiceProvider();
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(CompositionTests));
        Assert.Equal(TimeSpan.FromSeconds(7), http.Timeout);
        Assert.Contains("test-agent/1.0", http.DefaultRequestHeaders.UserAgent.ToString());
    }
}
