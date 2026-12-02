using System.IO.Compression;
using System.Net;
using EveBoardComputer.Sde;
using EveBoardComputer.Setup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Sde;

public sealed class StaticDataCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "evebc-tests", Guid.NewGuid().ToString("N"));
    private readonly DataPathOptions _paths;

    public StaticDataCacheTests()
    {
        Directory.CreateDirectory(_dir);
        _paths = new DataPathOptions(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void StampedCache_ReloadsWhenTheFileIsReplaced_AndOnReset()
    {
        var file = Path.Combine(_dir, "data.txt");
        var loads = 0;
        var cache = new StampedCache<string>(() => FileStamp.Of(file), () => { loads++; return File.ReadAllText(file); });

        Assert.Null(cache.Get()); // not there yet
        File.WriteAllText(file, "one");
        Assert.Equal("one", cache.Get());
        Assert.Equal("one", cache.Get());
        Assert.Equal(1, loads);

        File.WriteAllText(file, "two!"); // replaced (another process updated it)
        Assert.Equal("two!", cache.Get());

        cache.Reset();
        Assert.Null(cache.Peek());
        Assert.Equal("two!", cache.Get());
        Assert.Equal(3, loads);
    }

    [Fact]
    public async Task EpicArcs_AreReadAgainAfterAStaticDataUpdate()
    {
        var sdeDir = Path.Combine(_dir, "sde");
        Directory.CreateDirectory(sdeDir);
        var zip = Path.Combine(sdeDir, "sde.zip");
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        WriteArcs(zip, "Arc A");
        File.SetLastWriteTimeUtc(zip, stamp);
        var originalStamp = FileStamp.Of(zip);
        var sde = new SdeService(new SdeOptions { Path = sdeDir }, NullLogger<SdeService>.Instance);
        var arcs = new EpicArcStore(sde);

        Assert.Equal("Arc A", (await arcs.GetAsync(default)).Single().Name);

        // Same size, same time: the stamp cannot tell, only the update event can
        WriteArcs(zip, "Arc B");
        File.SetLastWriteTimeUtc(zip, stamp);
        Assert.Equal(originalStamp, FileStamp.Of(zip));
        Assert.Equal("Arc A", (await arcs.GetAsync(default)).Single().Name);

        sde.Invalidate(); // what DataSetup does after downloading a new sde.zip
        Assert.Equal("Arc B", (await arcs.GetAsync(default)).Single().Name);
    }

    [Fact]
    public async Task DataSetup_Update_ResetsTheCachesOfThatKindOnly()
    {
        var wormholes = new WormholeStore(_paths);
        var sdeCache = new CountingCache(StaticDataKind.Sde);
        var whCache = new CountingCache(StaticDataKind.Wormholes);
        // In download order: Pathfinder's table and licence, WormholeSystems' four tables and licence
        var raw = new RawHandler(
            "id;systemId;typeId\n1;31000001;30583\n", "MIT",
            """{"systems":[{"id":31000001,"name":"J001025","class":1}]}""",
            """{"wormholes":{"N110":{"dest":1}}}""", "{}", """{"types": []}""", "MIT");
        var sde = new SdeService(new SdeOptions { Path = Path.Combine(_dir, "sde") }, NullLogger<SdeService>.Instance);
        var setup = new DataSetup(sde, new Factory(raw), NullLogger<DataSetup>.Instance, [sdeCache, whCache, wormholes], _paths);
        var raised = new List<StaticDataKind>();
        setup.Updated += raised.Add;
        Assert.Empty(wormholes.Statics);

        await setup.DownloadStaticsAsync(default);

        Assert.Equal([StaticDataKind.Wormholes], raised);
        Assert.Equal(1, whCache.Resets);
        Assert.Equal(0, sdeCache.Resets);
        Assert.Equal([30583L], wormholes.Statics[31000001]);
        Assert.NotNull(wormholes.Data);
        Assert.True(File.Exists(Path.Combine(_paths.Wormholes, "signatures.json")));
    }

    [Fact]
    public void DangerBaselineStore_SeesASavedBaselineAtOnce()
    {
        var store = new DangerBaselineStore(_paths);
        Assert.Null(store.Current);

        store.Save(new DangerBaseline { Month = "202610", Days = 31, Systems = { [30000142] = new int[24] } });
        Assert.Equal("202610", store.Current?.Month);

        store.Save(new DangerBaseline { Month = "202611", Days = 30 });
        Assert.Equal("202611", store.Current?.Month);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void AddDataServices_OneInstancePerDataSet_ForEngineToolsAndUpdates()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(new SdeOptions { Path = _paths.Sde });
        services.AddSingleton<SdeService>();
        services.AddHttpClient();
        services.AddSingleton<DataSetup>();
        services.AddDataServices(_paths);
        using var sp = services.BuildServiceProvider();

        var npcs = sp.GetRequiredService<NpcCatalogStore>();
        Assert.Same(npcs, sp.GetRequiredService<NpcCatalogStore>());
        Assert.Same(_paths, sp.GetRequiredService<DataPathOptions>());
        var caches = sp.GetServices<IStaticDataCache>().ToList();
        Assert.Contains(caches, c => ReferenceEquals(c, npcs));
        Assert.Contains(caches, c => ReferenceEquals(c, sp.GetRequiredService<WormholeStore>()));
        Assert.Contains(caches, c => ReferenceEquals(c, sp.GetRequiredService<DangerBaselineStore>()));
        Assert.Contains(caches, c => ReferenceEquals(c, sp.GetRequiredService<EpicArcStore>()));
        Assert.Equal(Path.Combine(_paths.Sde, "npc-catalog.json.gz"), npcs.CachePath);
        Assert.Null(npcs.Catalog); // no static data in the temp folder
        sp.GetRequiredService<DataSetup>(); // resolvable with its caches and options
    }

    private static void WriteArcs(string zipPath, string name)
    {
        File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        using var w = new StreamWriter(zip.CreateEntry("epicArcs.jsonl", CompressionLevel.NoCompression).Open());
        w.WriteLine($$"""{"_key": 1, "name": {"en": "{{name}}"}, "factionID": 500001, "missions": [{"agentID": 3008416}]}""");
    }

    private sealed class CountingCache(StaticDataKind kind) : IStaticDataCache
    {
        public int Resets;
        public StaticDataKind Kind => kind;
        public void Reset() => Resets++;
    }

    private sealed class RawHandler(params string[] bodies) : HttpMessageHandler
    {
        private int _next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(bodies[_next++]) });
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
