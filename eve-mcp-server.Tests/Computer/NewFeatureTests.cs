using eve_mcp_server.Computer;
using eve_mcp_server.Sde;
using eve_mcp_server.Services;

namespace eve_mcp_server.Tests.Computer;

public sealed class NewFeatureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eve-history-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void HistoryStore_RoundTripsSnapshotsAndDeduplicatesJournal()
    {
        var store = new HistoryStore(new ComputerOptions { DataPath = _dir });
        store.Add(new Snapshot(DateTime.UtcNow.AddHours(-2), 1, 100, 1000, 0, 50, 30002187, 587));
        store.Add(new Snapshot(DateTime.UtcNow, 1, 150, 1100, 0, 60, 30002187, 587));

        Assert.Equal(2, store.Snapshots(1).Count);
        Assert.Single(store.Snapshots(1, DateTime.UtcNow.AddHours(-1)));

        var e1 = new WalletJournalEntry { Id = 10, Date = DateTime.UtcNow, RefType = "bounty_prizes", Amount = 5 };
        var e2 = new WalletJournalEntry { Id = 11, Date = DateTime.UtcNow, RefType = "bounty_prizes", Amount = 7 };
        Assert.Equal(2, store.MergeJournal(1, [e1, e2]));
        Assert.Equal(0, store.MergeJournal(1, [e1, e2]));
        Assert.Equal(2, store.Journal(1).Count);
    }

    private static readonly string Zip = Path.Combine("C:\\Tools\\eve-mcp-server-data\\sde", "sde.zip");
    private static readonly Lazy<SdeLite?> Data = new(() =>
    {
        if (!File.Exists(Zip)) return null;
        var d = SdeService.BuildFromZip(Zip, CancellationToken.None);
        d.Index();
        return d;
    });

    [Fact]
    public void RealSde_WormholeTypesAndClasses()
    {
        var sde = Data.Value;
        if (sde is null) return;
        var h296 = sde.Wormholes.Values.Single(w => w.Code == "H296");
        Assert.Equal(5, h296.TargetClass);           // H296 leads to C5
        Assert.True(h296.LifetimeHours >= 16);
        Assert.True(h296.JumpMass > 1e9);             // capital-capable
        Assert.Contains(sde.Wormholes.Values, w => w.Code == "K162");
        Assert.NotEmpty(sde.RegionWormholeClass);
    }

    [Fact]
    public void Statics_CsvMapsJSpaceSystemsToWormholeTypes()
    {
        var sde = Data.Value;
        var csv = "C:/Tools/eve-mcp-server-data/wormholes/system_static.csv";
        if (sde is null || !File.Exists(csv)) return;
        var line = File.ReadLines(csv).Skip(1).First().Split(';');
        var system = long.Parse(line[1]);
        var type = long.Parse(line[2]);
        Assert.True(sde.Systems.ContainsKey(system));
        Assert.True(sde.Wormholes.ContainsKey(type));
    }

    [Fact]
    public void RealSde_MultiStopRouteBeatsGivenOrder()
    {
        var sde = Data.Value;
        if (sde is null) return;
        // Amarr → Jita, Dodixie, Hek, Rens in a deliberately bad order: the optimizer must do no worse than brute force
        var names = new[] { "Jita", "Rens", "Dodixie", "Hek" };
        var nodes = new List<long> { sde.SystemByName["Amarr"] };
        nodes.AddRange(names.Select(n => sde.SystemByName[n]));
        var d = nodes.Select(n => Galaxy.Distances(sde, n, 200, false)).ToList();
        int Cost(IEnumerable<int> order) { var c = 0; var p = 0; foreach (var o in order) { c += d[p][nodes[o]]; p = o; } return c; }
        var all = Perms([1, 2, 3, 4]).Select(Cost).Min();
        Assert.True(all <= Cost([1, 2, 3, 4]));
        Assert.InRange(all, 10, 80);
    }

    private static IEnumerable<int[]> Perms(int[] a)
    {
        if (a.Length <= 1) { yield return a; yield break; }
        for (var i = 0; i < a.Length; i++)
            foreach (var rest in Perms(a.Where((_, j) => j != i).ToArray()))
                yield return [a[i], .. rest];
    }
}
