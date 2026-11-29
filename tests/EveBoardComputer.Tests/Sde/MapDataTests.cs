using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Sde;

/// <summary>Wormhole types, statics and multi-stop routes against CCP's real static data (skipped without it).</summary>
public sealed class MapDataTests
{
    private static readonly string Zip = TestData.SdeZip;
    private static readonly Lazy<SdeLite?> Data = new(() =>
    {
        if (!File.Exists(Zip)) return null;
        var d = SdeService.BuildFromZip(Zip, CancellationToken.None);
        d.Index();
        return d;
    });

    [SdeFact]
    public void RealSde_WormholeTypesAndClasses()
    {
        var sde = Data.Value!;
        var h296 = sde.Wormholes.Values.Single(w => w.Code == "H296");
        Assert.Equal(5, h296.TargetClass);           // H296 leads to C5
        Assert.True(h296.LifetimeHours >= 16);
        Assert.True(h296.JumpMass > 1e9);             // capital-capable
        Assert.Contains(sde.Wormholes.Values, w => w.Code == "K162");
        Assert.NotEmpty(sde.RegionWormholeClass);
    }

    [SdeFact(Wormholes = true)]
    public void Statics_CsvMapsJSpaceSystemsToWormholeTypes()
    {
        var sde = Data.Value!;
        var csv = TestData.WormholesCsv;
        var line = File.ReadLines(csv).Skip(1).First().Split(';');
        var system = long.Parse(line[1]);
        var type = long.Parse(line[2]);
        Assert.True(sde.Systems.ContainsKey(system));
        Assert.True(sde.Wormholes.ContainsKey(type));
    }

    [SdeFact]
    public void RealSde_MultiStopRouteBeatsGivenOrder()
    {
        var sde = Data.Value!;
        var names = new[] { "Jita", "Rens", "Dodixie", "Hek" };
        var nodes = new List<long> { sde.SystemByName["Amarr"] };
        nodes.AddRange(names.Select(n => sde.SystemByName[n]));
        var d = nodes.Select(n => Galaxy.Distances(sde, n, 200, false)).ToList();
        int Cost(IEnumerable<int> order) { var c = 0; var p = 0; foreach (var o in order) { c += d[p][nodes[o]]; p = o; } return c; }
        var permutations = Perms([1, 2, 3, 4]).ToList();
        var minimum = permutations.Min(Cost);
        var poorOrder = permutations.MaxBy(Cost)!;
        Assert.True(Cost(poorOrder) > minimum);
        var targets = poorOrder.Select(i => nodes[i]).ToList();

        var result = NavTools.PlanMultiRoute(sde, nodes[0], targets, returnToStart: false, highSecOnly: false);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result);
        var returned = json.GetProperty("order").EnumerateArray()
            .Select(n => nodes.IndexOf(sde.SystemByName[n.GetString()!])).ToArray();
        Assert.Equal(4, returned.Distinct().Count());
        Assert.Equal(minimum, Cost(returned));
        Assert.Equal(minimum, json.GetProperty("total_jumps").GetInt32());
    }

    [Fact]
    public async Task HighSecRoute_ReportsUnreachableReturnToLowSecOrigin()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Gates[30002813] = [30000142];
        var outward = await NavTools.RouteMulti(data.Service, null!, "Jita", "Tama");
        Assert.Contains("\"total_jumps\":1", outward);

        var roundTrip = await NavTools.RouteMulti(data.Service, null!, "Jita", "Tama", returnToStart: true);
        Assert.Contains("Return to Tama is unreachable through high-sec", roundTrip);
        Assert.DoesNotContain("9999", roundTrip);
    }

    private static IEnumerable<int[]> Perms(int[] a)
    {
        if (a.Length <= 1) { yield return a; yield break; }
        for (var i = 0; i < a.Length; i++)
            foreach (var rest in Perms(a.Where((_, j) => j != i).ToArray()))
                yield return [a[i], .. rest];
    }
}
