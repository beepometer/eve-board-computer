using System.Globalization;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Net;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;
using EveBoardComputer.Sde;
using EveBoardComputer.Setup;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Setup;

public sealed class DataSetupTests : IDisposable
{
    private readonly DataPathOptions _paths = new(Path.Combine(Path.GetTempPath(), "evebc-setup-" + Guid.NewGuid().ToString("N")));

    public void Dispose()
    {
        if (Directory.Exists(_paths.Root)) Directory.Delete(_paths.Root, true);
    }

    [Fact]
    public void McpDoesNotRegisterAHostedStaticDataDownload()
    {
        var builder = McpBuilder();
        Assert.DoesNotContain(builder.Services, service => service.ServiceType == typeof(IHostedService)
            && service.ImplementationType == typeof(McpDataSetup));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task McpToolsDownloadOnlyMissingStaticDataOnDemand(bool sdeInstalled)
    {
        var tables = WormholeTables();
        var builder = McpBuilder();
        var sde = NewSde();
        if (sdeInstalled)
        {
            Directory.CreateDirectory(_paths.Sde);
            File.WriteAllBytes(sde.ZipPath, SdeZip(42));
        }
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sdeRequests = 0;
        var setup = NewSetup(sde, async (request, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            var uri = request.RequestUri!;
            if (uri.Host == "developers.eveonline.com")
            {
                Interlocked.Increment(ref sdeRequests);
                return Response(SdeZip(42));
            }
            return Response(System.Text.Encoding.UTF8.GetBytes(tables.GetValueOrDefault(Path.GetFileName(uri.AbsolutePath), "MIT")));
        });
        setup.Updated += kind => { if (kind == StaticDataKind.Wormholes) finished.TrySetResult(); };
        builder.Services.AddSingleton(setup);
        using var host = builder.Build();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var toolSde = host.Services.GetRequiredService<SdeService>();
        var wormholes = host.Services.GetRequiredService<WormholeStore>();
        var dogma = host.Services.GetRequiredService<DogmaService>();
        Assert.False(started.Task.IsCompleted);

        try
        {
            if (sdeInstalled)
                await NavTools.Exploration(toolSde, wormholes, dogma, NavTools.ExplorationKind.Signature, "Test Site", ct: stop.Token);
            else
            {
                var results = await Task.WhenAll(Enumerable.Range(0, 3)
                    .Select(_ => IntelTools.DScan(toolSde, "Test Hull\tTest Hull\t-", stop.Token)));
                Assert.All(results, result => Assert.Contains("download has started", result));
            }
            await started.Task.WaitAsync(stop.Token);
            using var replay = new ReplayEngine(DateTime.UtcNow, new ComputerConfig());
            var status = await ComputerTools.Computer(replay.Get<IBoardComputerView>(), ct: stop.Token, setup: setup);
            Assert.Contains("static_data_setup", status);
            Assert.Contains(sdeInstalled ? "Downloading wormhole statics" : "Downloading CCP static data", status);
        }
        finally { release.TrySetResult(); }
        await finished.Task.WaitAsync(stop.Token);

        Assert.Null(host.Services.GetService<BoardComputer>());
        Assert.Null(setup.DownloadProblem);
        Assert.Equal(sdeInstalled ? 0 : 1, sdeRequests);
        Assert.Equal(42, (await toolSde.GetAsync(stop.Token)).Build);
        Assert.True(setup.StaticsInstalled);
    }

    private HostApplicationBuilder McpBuilder()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["DataPath"] = _paths.Root;
        builder.Configuration["Sde:Path"] = _paths.Sde;
        builder.Services.AddDataServices(_paths);
        builder.AddEveCore().AddMcpSurface().AddRemoteBoardComputer();
        return builder;
    }

    [Fact]
    public async Task ConcurrentRequiredSetupsShareTheInstalledData()
    {
        var tables = WormholeTables();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = NewSetup(NewSde(), async (request, ct) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "developers.eveonline.com")
            {
                start.TrySetResult();
                await release.Task.WaitAsync(ct);
                return Response(SdeZip(42));
            }
            return Response(System.Text.Encoding.UTF8.GetBytes(tables.GetValueOrDefault(Path.GetFileName(uri.AbsolutePath), "MIT")));
        });
        var mcp = NewSetup(NewSde(), (_, _) => throw new InvalidOperationException("Duplicate download"));
        using var replay = new ReplayEngine(DateTime.UtcNow, new ComputerConfig(),
            configure: builder => builder.Services.AddSingleton(engine));
        var view = replay.Get<IBoardComputerView>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var engineWork = engine.EnsureRequiredAsync(stop.Token);
        await start.Task.WaitAsync(stop.Token);
        Task mcpWork;
        try
        {
            using var engineStatus = JsonDocument.Parse(await ComputerTools.Computer(view, ct: stop.Token, setup: mcp));
            Assert.StartsWith("Downloading CCP static data", engineStatus.RootElement.GetProperty("static_data_setup").GetString());

            mcpWork = mcp.EnsureRequiredAsync(stop.Token);
            using var mcpStatus = JsonDocument.Parse(await ComputerTools.Computer(view, ct: stop.Token, setup: mcp));
            var setupField = Assert.Single(mcpStatus.RootElement.EnumerateObject(), field => field.NameEquals("static_data_setup"));
            Assert.StartsWith("Waiting for another", setupField.Value.GetString());
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(engineWork, mcpWork).WaitAsync(stop.Token);

        Assert.Equal(42, mcp.SdeBuild);
        Assert.True(mcp.StaticsInstalled);
    }

    [Fact]
    public async Task DangerBaselineRequestsGregorianMonthsUnderThaiCulture()
    {
        var before = DateTime.UtcNow;
        var requests = new List<string>();
        var setup = NewSetup(NewSde(), (request, _) =>
        {
            Assert.Equal(HttpMethod.Head, request.Method);
            requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
            Assert.Null(await setup.RefreshDangerBaselineAsync(default));
        }
        finally { CultureInfo.CurrentCulture = culture; }

        var after = DateTime.UtcNow;
        Assert.Equal(2, requests.Count);
        for (var i = 0; i < requests.Count; i++)
        {
            string Url(DateTime now) =>
                $"https://web.ccpgamescdn.com/aws/community/EVEOnline_MER_{now.AddMonths(-i - 1).ToString("yyyyMM", CultureInfo.InvariantCulture)}.zip";
            Assert.Contains(requests[i], new[] { Url(before), Url(after) });
        }
    }

    [Theory]
    [InlineData("invalid zip")]
    [InlineData("missing table")]
    [InlineData("invalid row")]
    public async Task FailedSdeUpdateKeepsInstalledArchiveAndBothCaches(string problem)
    {
        var sde = NewSde();
        var valid = SdeZip(41);
        var content = valid;
        var setup = NewSetup(sde, (_, _) => Task.FromResult(Response(content)));
        var updates = new List<StaticDataKind>();
        setup.Updated += updates.Add;
        await setup.DownloadSdeAsync(default);
        var original = await sde.GetAsync();

        var files = Directory.GetFiles(_paths.Sde).ToDictionary(path => path, File.ReadAllBytes);
        Assert.Equal(3, files.Count);
        content = problem switch
        {
            "missing table" => SdeZip(42, omit: "dogmaEffects"),
            "invalid row" => SdeZip(42, dogma: """{"_key":587,"dogmaAttributes":"wrong"}"""),
            _ => "not a zip"u8.ToArray()
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => setup.DownloadSdeAsync(default));

        Assert.Equal([StaticDataKind.Sde], updates);
        Assert.Same(original, await sde.GetAsync());
        Assert.Equal(41, original.Build);
        Assert.Equal(3, Directory.GetFiles(_paths.Sde).Length);
        foreach (var (path, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(path));
        var restarted = await NewSde().GetAsync();
        Assert.Equal(41, restarted.Build);
        Assert.Equal("Rifter", restarted.Types[587].Name);
        Assert.False(restarted.ToolsLoaded);
        Assert.Equal("Test division", restarted.Divisions[1]);
        Assert.Equal(restarted.Source, restarted.Tools.Source);

        var old = await NewSde().GetAsync();
        Assert.False(old.ToolsLoaded);
        content = SdeZip(42);
        await setup.DownloadSdeAsync(default);
        var current = await sde.GetAsync();
        Assert.Equal(42, current.Build);
        Assert.Equal(42, (await NewSde().GetAsync()).Build);
        Assert.NotEqual(current.Source, old.Source);
        Assert.Equal(old.Source, old.Tools.Source);
        Assert.Equal("Test division", old.Divisions[1]);
    }

    [Fact]
    public async Task RequiredSetupReplacesAnUnusableArchiveAtStartup()
    {
        Directory.CreateDirectory(_paths.Sde);
        Directory.CreateDirectory(_paths.Wormholes);
        foreach (var (file, body) in WormholeTables())
            File.WriteAllText(Path.Combine(_paths.Wormholes, file), body);
        var sde = NewSde();
        File.WriteAllBytes(sde.ZipPath, SdeZip(41, dogma: """{"_key":587,"dogmaAttributes":false}"""));
        var calls = 0;
        var setup = NewSetup(sde, (_, _) =>
        {
            calls++;
            return Task.FromResult(Response(SdeZip(42)));
        });

        await setup.EnsureRequiredAsync(default);

        Assert.Equal(1, calls);
        Assert.True(setup.SdeInstalled);
        Assert.Equal(42, (await sde.GetAsync()).Build);
    }

    [Theory]
    [InlineData("signatures.json", "{}")]
    [InlineData("wormhole_systems.json", """{"systems":[]}""")]
    [InlineData("wormholes.json", """{"wormholes":{}}""")]
    public async Task InvalidWormholeUpdatePreservesWorkingTablesAndStartupRepairsInvalidFiles(string file, string invalid)
    {
        var tables = WormholeTables();
        var sde = NewSde();
        var setup = NewSetup(sde, (request, _) =>
        {
            var uri = request.RequestUri!;
            return Task.FromResult(Response(uri.Host == "developers.eveonline.com"
                ? SdeZip(42)
                : System.Text.Encoding.UTF8.GetBytes(tables.GetValueOrDefault(Path.GetFileName(uri.AbsolutePath), "MIT"))));
        });
        var updates = new List<StaticDataKind>();
        await setup.DownloadSdeAsync(default);
        setup.Updated += updates.Add;
        await setup.DownloadStaticsAsync(default);
        Assert.True(setup.StaticsInstalled);
        var original = Directory.GetFiles(_paths.Wormholes).ToDictionary(path => path, File.ReadAllText);

        tables["system_static.csv"] = "id;systemId;typeId\n1;31000001;30584\n";
        tables[file] = invalid;
        await Assert.ThrowsAsync<InvalidDataException>(() => setup.DownloadStaticsAsync(default));
        Assert.True(setup.StaticsInstalled);
        Assert.Equal([StaticDataKind.Wormholes], updates);
        foreach (var (path, contents) in original)
            Assert.Equal(contents, File.ReadAllText(path));
        Assert.Empty(Directory.GetDirectories(_paths.Root, "wormholes-*"));

        tables[file] = original[Path.Combine(_paths.Wormholes, file)];
        File.WriteAllText(Path.Combine(_paths.Wormholes, file), invalid);
        Assert.False(setup.StaticsInstalled);
        tables["signatures.json"] = """{"types":[{"name":"Replacement site"}]}""";
        await setup.EnsureRequiredAsync(default);

        Assert.True(setup.StaticsInstalled);
        var store = new WormholeStore(_paths);
        Assert.Equal("Replacement site", Assert.Single(store.Data!.Sites).Name);
        Assert.Equal([30584L], store.Statics[31000001]);
        Assert.Equal([StaticDataKind.Wormholes, StaticDataKind.Wormholes], updates);
        Assert.Empty(Directory.GetDirectories(_paths.Root, "wormholes-*"));
    }

    [Fact]
    public void StaticsReadinessReusesValidationUntilFileSizeOrWriteTimeChanges()
    {
        Directory.CreateDirectory(_paths.Wormholes);
        var tables = WormholeTables();
        foreach (var (file, body) in tables)
            File.WriteAllText(Path.Combine(_paths.Wormholes, file), body);
        var setup = NewSetup(NewSde(), (_, _) => throw new InvalidOperationException("Unexpected download"));
        var signatures = Path.Combine(_paths.Wormholes, "signatures.json");
        var stamp = DateTime.UtcNow.Date.AddDays(-1);
        File.SetLastWriteTimeUtc(signatures, stamp);
        Assert.True(setup.StaticsInstalled);

        // Change the JSON while preserving both components of its stamp.
        File.WriteAllText(signatures, new string(' ', tables["signatures.json"].Length));
        File.SetLastWriteTimeUtc(signatures, stamp);
        Assert.True(setup.StaticsInstalled);

        stamp = stamp.AddMinutes(1);
        File.SetLastWriteTimeUtc(signatures, stamp);
        Assert.False(setup.StaticsInstalled);

        File.WriteAllText(signatures, tables["signatures.json"]);
        File.SetLastWriteTimeUtc(signatures, stamp);
        Assert.False(setup.StaticsInstalled);

        File.AppendAllText(signatures, " ");
        File.SetLastWriteTimeUtc(signatures, stamp);
        Assert.True(setup.StaticsInstalled);
        File.Delete(signatures);
        Assert.False(setup.StaticsInstalled);
    }

    private static Dictionary<string, string> WormholeTables() => new()
    {
        ["system_static.csv"] = "id;systemId;typeId\n1;31000001;30583\n",
        ["wormhole_systems.json"] = """{"systems":[{"id":31000001,"name":"J001025","class":1}]}""",
        ["wormholes.json"] = """{"wormholes":{"N110":{"dest":1},"J244":{"dest":2}}}""",
        ["wormhole_effects.json"] = "{}",
        ["signatures.json"] = """{"types":[]}"""
    };

    [Fact]
    public async Task OpenSdeTableReaderSurvivesValidatedArchiveReplacement()
    {
        var sde = NewSde();
        var archive = SdeZip(41, direct: true);
        var setup = NewSetup(sde, (_, _) => Task.FromResult(Response(archive)));
        await setup.DownloadSdeAsync(default);
        var tables = new SdeTables(sde);
        using var reader = tables.Containing("mapSolarSystems", "\"name\"").GetEnumerator();
        Assert.True(reader.MoveNext());
        Assert.Equal("Jita", SdeTables.Text(reader.Current, "name"));

        archive = SdeZip(42);
        await setup.DownloadSdeAsync(default);

        Assert.Equal(42, sde.ReadInstalledBuild());
        Assert.True(reader.MoveNext());
        Assert.Equal("Demo Intermediate", SdeTables.Text(reader.Current, "name"));
        Assert.Null(tables.Find("mapSolarSystems", 30000143));
        Assert.Equal(42, (await sde.GetAsync()).Build);
    }

    [Fact]
    public void StartupRemovesRetiredSdeArchivesWhenTheInstalledArchiveExists()
    {
        var sde = NewSde();
        Directory.CreateDirectory(_paths.Sde);
        var retired = $"{sde.ZipPath}.{Guid.NewGuid():N}.old";
        var manualBackup = sde.ZipPath + ".manual.old";
        File.WriteAllBytes(retired, SdeZip(41));
        File.Copy(retired, manualBackup);

        File.WriteAllBytes(sde.ZipPath, SdeZip(42));
        Assert.Equal(42, NewSde().ReadInstalledBuild());
        Assert.False(File.Exists(retired));
        Assert.True(File.Exists(manualBackup));
    }

    [Fact]
    public void StartupRestoresNewestRetiredSdeArchiveWhenTheInstalledArchiveIsMissing()
    {
        var sde = NewSde();
        Directory.CreateDirectory(_paths.Sde);
        var older = $"{sde.ZipPath}.{Guid.NewGuid():N}.old";
        var newest = $"{sde.ZipPath}.{Guid.NewGuid():N}.old";
        var manualBackup = sde.ZipPath + ".manual.old";
        File.WriteAllBytes(older, SdeZip(41));
        File.WriteAllBytes(newest, SdeZip(42));
        File.WriteAllBytes(manualBackup, SdeZip(43));
        var stamp = DateTime.UtcNow.Date;
        File.SetLastWriteTimeUtc(older, stamp.AddMinutes(-2));
        File.SetLastWriteTimeUtc(newest, stamp.AddMinutes(-1));
        File.SetLastWriteTimeUtc(manualBackup, stamp);

        var restarted = NewSde();

        Assert.Equal(42, restarted.ReadInstalledBuild());
        Assert.True(restarted.HasArchive);
        Assert.False(File.Exists(older));
        Assert.False(File.Exists(newest));
        Assert.True(File.Exists(manualBackup));
    }

    [Fact]
    public async Task DogmaDataIsUsableWhenCacheReplacementFails()
    {
        var sde = NewSde();
        var archive = SdeZip(42, dogma: """{"_key":587,"dogmaAttributes":[{"attributeID":9,"value":350}]}""");
        var setup = NewSetup(sde, (_, _) => Task.FromResult(Response(archive)));
        await setup.DownloadSdeAsync(default);
        var core = await sde.GetCurrentAsync(default);
        var cache = Path.Combine(_paths.Sde, "sde-dogma.json.gz");
#if WINDOWS
        File.WriteAllText(cache, "invalid cache");
        using (File.Open(cache, FileMode.Open, FileAccess.Read, FileShare.Read))
#else
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "marker"), "invalid cache");
#endif
        {
            var dogma = new DogmaService(sde, NullLogger<DogmaService>.Instance);
            Assert.Equal(350d, (await dogma.GetAsync(core, default)).TypeAttributes[587][9]);
#if WINDOWS
            Assert.Equal("invalid cache", File.ReadAllText(cache));
#else
            Assert.Equal("invalid cache", File.ReadAllText(Path.Combine(cache, "marker")));
#endif
        }
        Assert.Empty(Directory.GetFiles(_paths.Sde, "sde-dogma*.tmp"));
    }

    [Fact]
    public async Task StalledDownloadBodyTimesOutAndReleasesSetupForRetry()
    {
        var pipe = new Pipe();
        var calls = 0;
        var sde = NewSde();
        var setup = NewSetup(sde, (_, _) =>
        {
            if (++calls == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) });
            return Task.FromResult(Response(SdeZip(42)));
        }, TimeSpan.FromMilliseconds(150));
        var testTimeout = TimeSpan.FromSeconds(10);
        try
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(
                () => setup.DownloadSdeAsync(CancellationToken.None).WaitAsync(testTimeout));
            Assert.Contains("Download stalled for CCP static data", error.Message);
            Assert.Equal(error.Message, setup.DownloadProblem);
            Assert.Null(setup.Progress);
            Assert.Empty(Directory.GetFiles(_paths.Sde));

            await setup.DownloadSdeAsync(CancellationToken.None).WaitAsync(testTimeout);
            Assert.Equal(2, calls);
            Assert.Null(setup.DownloadProblem);
            Assert.Equal(42, (await sde.GetAsync()).Build);
        }
        finally { await pipe.Writer.CompleteAsync(); }
    }

    [Fact]
    public async Task RunningEngineAdoptsNewMapsAndRebuildsWatchesAfterLocalAndExternalUpdates()
    {
        var sde = NewSde();
        var archive = SdeZip(41, direct: true);
        var setup = NewSetup(sde, (_, _) => Task.FromResult(Response(archive)));
        using var replay = new ReplayEngine(DateTime.UtcNow, new ComputerConfig(), configure: builder =>
            builder.Services.AddSingleton(sde));
        var position = replay.Get<PositionFeature>();
        var route = replay.Get<RouteFeature>();
        const long origin = 30000142, intermediate = 30000143, destination = 30000144;

        await setup.DownloadSdeAsync(default);
        await position.LoadSdeAsync(default);
        replay.Pilot.MoveTo(origin, 5);
        route.Apply(new RouteRequest(destination, WatchOnly: true));
        Assert.Equal([origin, destination], route.Watch.Current!.Systems);
        Assert.Equal(1, replay.Pilot.JumpsTo(destination));

        archive = SdeZip(42, direct: false);
        await setup.DownloadSdeAsync(default);
        await position.LoadSdeAsync(default);
        route.Step();
        Assert.Equal(42, replay.Pilot.Now.Sde!.Build);
        Assert.Equal(2, replay.Pilot.JumpsTo(destination));
        Assert.Equal([origin, intermediate, destination], route.Watch.Current!.Systems);

        var external = NewSetup(NewSde(), (_, _) => Task.FromResult(Response(SdeZip(43, direct: true))));
        await external.DownloadSdeAsync(default);
        await position.LoadSdeAsync(default);
        route.Step();
        Assert.Equal(43, replay.Pilot.Now.Sde!.Build);
        Assert.Equal([origin, destination], route.Watch.Current!.Systems);
        File.WriteAllText(sde.ZipPath, "invalid archive");
        await position.LoadSdeAsync(default);
        Assert.Equal(43, replay.Pilot.Now.Sde!.Build);
    }

    [Fact]
    public async Task LocalFeaturesStartWhileWormholeSetupIsWaiting()
    {
        var wormholeRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localWorker = new LocalFeature();
        var sde = NewSde();
        var setup = NewSetup(sde, async (request, ct) =>
        {
            if (request.RequestUri!.Host == "developers.eveonline.com") return Response(SdeZip(41));
            wormholeRequested.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Response([]);
        });
        await setup.DownloadSdeAsync(default);
        using var replay = new ReplayEngine(DateTime.UtcNow, new ComputerConfig { DangerBaseline = false }, configure: builder =>
        {
            builder.Services.AddSingleton(sde);
            builder.Services.AddSingleton(setup);
            builder.Services.AddSingleton<IBoardFeature>(localWorker);
        });
        using var stop = new CancellationTokenSource();
        var run = replay.Get<BoardComputer>().RunOwnedAsync(stop.Token);
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            await wormholeRequested.Task.WaitAsync(timeout);
            await localWorker.Started.Task.WaitAsync(timeout);
            using var wait = new CancellationTokenSource(timeout);
            while (replay.Pilot.Now.Sde?.Build != 41)
                await Task.Delay(10, wait.Token);
            Assert.Equal(41, replay.Pilot.Now.Sde!.Build);
            Assert.False(setup.StaticsInstalled);
        }
        finally
        {
            await stop.CancelAsync();
            try { await run.WaitAsync(timeout); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private sealed class LocalFeature : IBoardFeature
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "local-test";
        public Task RunAsync(CancellationToken stop)
        {
            Started.TrySetResult();
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadSizeLimitRejectsOversizedBodiesAndCleansStaging(bool declaredLength)
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(new byte[64]);
        await pipe.Writer.CompleteAsync();
        var setup = NewSetup(NewSde(), (_, _) => Task.FromResult(declaredLength
            ? Response(new byte[64])
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) }),
            maxBytes: 32);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => setup.DownloadSdeAsync(default));
        Assert.Contains("Download too large", error.Message);
        Assert.Empty(Directory.GetFiles(_paths.Sde));
        await pipe.Reader.CompleteAsync();
    }

    [Fact]
    public async Task TotalDeadlineStopsATricklingDownloadBeforeTheIdleTimeout()
    {
        var setup = NewSetup(NewSde(), (_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TrickleStream()) }),
            deadline: TimeSpan.FromMilliseconds(150));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => setup.DownloadSdeAsync(default));
        Assert.Contains("Download took too long", error.Message);
        Assert.Empty(Directory.GetFiles(_paths.Sde));
    }

    private sealed class TrickleStream : MemoryStream
    {
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(10, cancellationToken);
            buffer.Span[0] = 0;
            return 1;
        }
    }

    private SdeService NewSde() => new(new SdeOptions { Path = _paths.Sde }, NullLogger<SdeService>.Instance);

    private DataSetup NewSetup(SdeService sde, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        TimeSpan? bodyTimeout = null, long? maxBytes = null, TimeSpan? deadline = null)
        => new(sde, new Factory(new Handler(send)), NullLogger<DataSetup>.Instance, paths: _paths)
        {
            BodyInactivityTimeout = bodyTimeout ?? TimeSpan.FromSeconds(30),
            SdeDownloadLimit = maxBytes ?? 512L * 1024 * 1024,
            SdeDownloadDeadline = deadline ?? TimeSpan.FromMinutes(15)
        };

    private static HttpResponseMessage Response(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    [Fact]
    public async Task StaticDataStatusReadsTheExactNamedFixtureWithoutCreatingCaches()
    {
        var source = Directory.CreateTempSubdirectory();
        var staged = Directory.CreateTempSubdirectory();
        try
        {
            var selected = Path.Combine(source.FullName, "download-42.zip");
            File.WriteAllBytes(selected, SdeZip(42));
            File.WriteAllBytes(Path.Combine(source.FullName, "sde.zip"), SdeZip(99));
            TestData.StageSde(selected, staged.FullName);
            var sde = new SdeService(new SdeOptions { Path = staged.FullName }, NullLogger<SdeService>.Instance);
            var setup = new DataSetup(sde, null!, NullLogger<DataSetup>.Instance, paths: new DataPathOptions(staged.FullName));
            using var result = System.Text.Json.JsonDocument.Parse(await EveBoardComputer.Tools.AdvisorTools.StaticDataStatus(sde, setup, null!));
            Assert.Equal(42, result.RootElement.GetProperty("sde_build").GetInt32());
            Assert.False(result.RootElement.GetProperty("wormholes_installed").GetBoolean());
            Assert.Equal("sde.zip", Path.GetFileName(Assert.Single(Directory.GetFiles(staged.FullName))));
        }
        finally
        {
            source.Delete(recursive: true);
            staged.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StaticDataChangesPageNamesFromTheInstalledBuild()
    {
        var sde = NewSde();
        Directory.CreateDirectory(_paths.Sde);
        File.WriteAllBytes(sde.ZipPath, SdeZip(42));
        var requests = new List<string>();
        using var handler = new Handler((request, _) =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"_key":"_meta","buildNumber":43,"lastBuildNumber":42}
                    {"_key":"types","updated":[587],"removed":[999999]}
                    {"_key":"typeDogma","changed":[587]}
                    {"_key":"militaryCampaignObjectives","changedLocalization":["6fba3f55-e290-4739-aeff-d53102c4e90f"]}
                    """)
            });
        });
        var http = new Factory(handler);
        var setup = new DataSetup(sde, null!, NullLogger<DataSetup>.Instance, paths: _paths);

        Task<string> Changes(string? cursor = null) => EveBoardComputer.Tools.AdvisorTools.StaticDataStatus(sde, setup, http,
            EveBoardComputer.Tools.AdvisorTools.StaticDataView.Changes, build: 43, limit: 1, cursor: cursor);
        using var first = System.Text.Json.JsonDocument.Parse(await Changes());
        var root = first.RootElement;
        Assert.Equal(43, root.GetProperty("requested_build").GetInt32());
        Assert.Equal(42, root.GetProperty("names_from_build").GetInt32());
        var counts = root.GetProperty("changed_counts");
        Assert.Equal(2, counts.GetProperty("types").GetInt32());
        Assert.Equal(1, counts.GetProperty("militaryCampaignObjectives").GetInt32());
        Assert.Equal("Rifter", root.GetProperty("changes")[0].GetProperty("name").GetString());
        var cursor = root.GetProperty("next_cursor").GetString();
        using var second = System.Text.Json.JsonDocument.Parse(await Changes(cursor));
        Assert.Equal("dogma", second.RootElement.GetProperty("changes")[0].GetProperty("kind").GetString());
        Assert.False(second.RootElement.TryGetProperty("next_cursor", out _));
        Assert.Equal(2, requests.Count);
        Assert.All(requests, path => Assert.EndsWith("/changes/43.jsonl", path));
    }

    private static byte[] SdeZip(int build, string? omit = null, string? dogma = null, bool? direct = null)
    {
        var rows = new Dictionary<string, string>
        {
            ["_sde"] = $$"""{"buildNumber":{{build}}}""",
            ["categories"] = """{"_key":6,"name":"Ship"}""",
            ["groups"] = """{"_key":25,"name":"Frigate","categoryID":6}""",
            ["types"] = """{"_key":587,"name":"Rifter","groupID":25,"published":true}""",
            ["typeDogma"] = dogma ?? "",
            ["dogmaAttributes"] = "",
            ["dogmaEffects"] = "",
            ["cloneGrades"] = "",
            ["races"] = "",
            ["mapRegions"] = "",
            ["mapConstellations"] = "",
            ["mapSolarSystems"] = """{"_key":30000142,"name":"Jita"}""",
            ["mapStargates"] = "",
            ["npcStations"] = "",
            ["npcCorporations"] = "",
            ["npcCorporationDivisions"] = """{"_key":1,"name":"Test division"}""",
            ["agentTypes"] = "",
            ["typeLists"] = "",
            ["dungeons"] = "",
            ["missions"] = "",
            ["typeMaterials"] = "",
            ["blueprints"] = "",
            ["certificates"] = "",
            ["masteries"] = "",
            ["npcCharacters"] = "",
            ["epicArcs"] = ""
        };
        if (direct is { } directGate)
        {
            rows["mapSolarSystems"] += "\n" + """
                {"_key":30000143,"name":"Demo Intermediate"}
                {"_key":30000144,"name":"Demo Destination"}
                """;
            rows["mapStargates"] = directGate
                ? """{"_key":1,"solarSystemID":30000142,"destination":{"solarSystemID":30000144}}"""
                : """
                  {"_key":2,"solarSystemID":30000142,"destination":{"solarSystemID":30000143}}
                  {"_key":3,"solarSystemID":30000143,"destination":{"solarSystemID":30000144}}
                  """;
        }
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (table, row) in rows)
            {
                if (table == omit) continue;
                using var writer = new StreamWriter(zip.CreateEntry(table + ".jsonl").Open());
                writer.WriteLine(row);
            }
        return data.ToArray();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
