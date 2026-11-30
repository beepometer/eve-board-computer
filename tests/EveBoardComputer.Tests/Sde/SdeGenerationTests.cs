using System.IO.Compression;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Sde;

public sealed class SdeGenerationTests : IDisposable
{
    private static readonly string[] EmptyTables =
    [
        "cloneGrades", "races", "mapRegions", "mapConstellations", "mapSolarSystems", "mapStargates", "npcStations",
        "npcCorporations", "npcCorporationDivisions", "agentTypes", "typeLists", "dungeons", "missions",
        "typeMaterials", "blueprints", "certificates", "masteries", "npcCharacters", "dogmaAttributes", "dogmaEffects",
    ];

    private readonly string _folder = Directory.CreateTempSubdirectory("evebc-sde-generation-").FullName;

    private SdeService Service() => new(new SdeOptions { Path = _folder }, NullLogger<SdeService>.Instance);

    [Fact]
    public async Task LazyToolsStayWithTheirCoreAfterTheArchiveAndCoreCacheAreReplaced()
    {
        var sde = Service();
        WriteArchive(sde.ZipPath, 1);
        _ = await sde.GetAsync();
        var old = await Service().GetAsync();
        Assert.False(old.ToolsLoaded);

        WriteArchive(sde.ZipPath, 2);
        var current = await sde.GetCurrentAsync(default);

        Assert.Equal(1, old.Build);
        Assert.Equal(11, old.PortionSizes[587]);
        Assert.Equal(old.Source, old.Tools.Source);
        Assert.Equal(2, current.Build);
        Assert.Equal(12, current.PortionSizes[587]);
        Assert.Equal(current.Source, current.Tools.Source);
        Assert.NotEqual(old.Source, current.Source);
        var fromDisk = await Service().GetAsync();
        Assert.False(fromDisk.ToolsLoaded);
        Assert.Equal(current.Source, fromDisk.Source);
        Assert.Equal(12, fromDisk.PortionSizes[587]);
    }

    [Fact]
    public async Task MissingLazyToolsRebuildFromTheirOwnExport()
    {
        var sde = Service();
        WriteArchive(sde.ZipPath, 1);
        _ = await sde.GetAsync();
        var lazy = await Service().GetAsync();
        Assert.False(lazy.ToolsLoaded);
        File.Delete(Assert.Single(Directory.EnumerateFiles(_folder, "sde-tools-*.json.gz")));

        Assert.Equal(11, lazy.PortionSizes[587]);
        Assert.Equal(lazy.Source, lazy.Tools.Source);
    }

    [Fact]
    public async Task MissingOldToolsCannotRebuildFromTheNewExport()
    {
        var sde = Service();
        WriteArchive(sde.ZipPath, 1);
        _ = await sde.GetAsync();
        var reader = Service();
        var old = await reader.GetAsync();
        File.Delete(Assert.Single(Directory.EnumerateFiles(_folder, "sde-tools-*.json.gz")));
        WriteArchive(sde.ZipPath, 2);

        Assert.Throws<SdeGenerationChangedException>(() => old.Tools);
        Assert.False(old.ToolsLoaded);
        var current = await reader.GetAsync();
        Assert.Equal(12, current.PortionSizes[587]);
        Assert.NotEqual(old.Source, current.Source);
    }

    [Fact]
    public async Task FitReacquiresCoreWhenArchiveChangesDuringDogmaAcquisition()
    {
        var sde = Service();
        WriteArchive(sde.ZipPath, 1);
        var first = await sde.GetAsync();
        var dogma = new DogmaService(sde, new OnDogmaBuild(() => WriteArchive(sde.ZipPath, 2)));
        var fits = new FitAnalysisService(dogma, sde, null!);

        var result = await fits.AnalyzeAsync(new FitAnalysisRequest("[Test Hull 2, fit]", "all5"), default);

        var current = await sde.GetAsync();
        Assert.NotEqual(first.Source, current.Source);
        Assert.Equal("Test Hull 2", result.Fit.Stats.Ship);
        Assert.Equal(200, result.Fit.Stats.Tank.Layer("shield").Hp);
    }

    [Fact]
    public async Task NewCoreRejectsStaleDogmaDiskCacheEvenWhenItIsNewerThanTheArchive()
    {
        var sde = Service();
        WriteArchive(sde.ZipPath, 1);
        var old = await sde.GetAsync();
        var first = await new DogmaService(sde, NullLogger<DogmaService>.Instance).GetAsync(old, default);
        Assert.Equal(old.Source, first.Source);
        Assert.Equal(100, first.TypeAttributes[587][263]);

        WriteArchive(sde.ZipPath, 2);
        var reader = Service();
        var current = await reader.GetAsync();
        var fits = new FitAnalysisService(new DogmaService(reader, NullLogger<DogmaService>.Instance), reader, null!);
        var result = await fits.AnalyzeAsync(new FitAnalysisRequest("[Test Hull 2, fit]", "all5"), default);
        Assert.Equal(200, result.Fit.Stats.Tank.Layer("shield").Hp);

        // A fresh service can use the matching disk cache even when the export is absent.
        _ = current.Tools;
        File.Delete(sde.ZipPath);
        var cacheOnly = Service();
        var fromDisk = await cacheOnly.GetAsync();
        var matching = await new DogmaService(cacheOnly, NullLogger<DogmaService>.Instance).GetAsync(fromDisk, default);
        Assert.Equal(fromDisk.Source, matching.Source);
        Assert.Equal(200, matching.TypeAttributes[587][263]);
    }

    [Fact]
    public async Task ConcurrentColdDogmaBuildersPublishAReadableCache()
    {
        var sde = Service();
        WriteArchive(sde.ZipPath, 1);
        var core = await sde.GetAsync();
        using var barrier = new Barrier(2);
        DogmaService Builder() => new(sde, new OnDogmaBuild(() =>
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The other cold builder did not start.");
        }));
        // Each builder blocks at the barrier until the other has also missed the disk cache.
        Task<DogmaData> StartBuilder(DogmaService builder)
            => Task.Factory.StartNew(() => builder.GetAsync(core, default), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        var built = await Task.WhenAll(StartBuilder(Builder()), StartBuilder(Builder()));
        Assert.All(built, dogma => Assert.Equal(100, dogma.TypeAttributes[587][263]));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));

        // Without the archive a successful read must come from the published cache.
        File.Delete(sde.ZipPath);
        var cached = await new DogmaService(sde, NullLogger<DogmaService>.Instance).GetAsync(core, default);
        Assert.Equal(core.Source, cached.Source);
        Assert.Equal(100, cached.TypeAttributes[587][263]);
    }

    [Fact]
    public async Task FailedDogmaCachePublishDoesNotDiscardTheBuild()
    {
        var sde = Service();
        WriteArchive(sde.ZipPath, 1);
        var core = await sde.GetAsync();
        var cache = Path.Combine(_folder, "sde-dogma.json.gz");
        Directory.CreateDirectory(cache); // a directory at the destination prevents atomic replacement

        var result = await new DogmaService(sde, NullLogger<DogmaService>.Instance).GetAsync(core, default);
        Assert.Equal(core.Source, result.Source);
        Assert.Equal(100, result.TypeAttributes[587][263]);
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        Assert.True(Directory.Exists(cache));

        Directory.Delete(cache);
        _ = await new DogmaService(sde, NullLogger<DogmaService>.Instance).GetAsync(core, default);
        File.Delete(sde.ZipPath);
        var cached = await new DogmaService(sde, NullLogger<DogmaService>.Instance).GetAsync(core, default);
        Assert.Equal(100, cached.TypeAttributes[587][263]);
    }

    private static void WriteArchive(string path, int build)
    {
        var next = path + ".next";
        using (var zip = ZipFile.Open(next, ZipArchiveMode.Create))
        {
            void Add(string table, string row)
            {
                using var writer = new StreamWriter(zip.CreateEntry(table + ".jsonl").Open());
                writer.WriteLine(row);
            }

            foreach (var table in EmptyTables) Add(table, "");
            Add("_sde", $$"""{"_key":"sde","buildNumber":{{build}}}""");
            Add("categories", """{"_key":6,"name":{"en":"Ship"}}""");
            Add("groups", """{"_key":25,"name":{"en":"Frigate"},"categoryID":6}""");
            Add("types", $$"""{"_key":587,"name":{"en":"Test Hull {{build}}"},"groupID":25,"published":true,"portionSize":{{10 + build}}}""");
            Add("typeDogma", $$"""{"_key":587,"dogmaAttributes":[{"attributeID":263,"value":{{100 * build}}}]}""");
        }
        File.SetLastWriteTimeUtc(next, new DateTime(2026, 1, build, 0, 0, 0, DateTimeKind.Utc));
        File.Move(next, path, overwrite: true);
    }

    private sealed class OnDogmaBuild(Action swap) : ILogger<DogmaService>
    {
        private Action? _swap = swap;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Building dogma cache", StringComparison.Ordinal))
                Interlocked.Exchange(ref _swap, null)?.Invoke();
        }
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
