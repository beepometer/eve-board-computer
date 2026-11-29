using System.IO.Compression;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Sde;

/// <summary>Lighter start-up data (#21): gate names from SdeLite, throttled SDE zip stamp checks.</summary>
public sealed class StartupDataTests : IDisposable
{
    private readonly FakeSde _fake = new();

    public void Dispose() => _fake.Dispose();

    [Fact]
    public void GateName_ComesFromTheGateDestinationMap()
    {
        var sde = new SdeLite
        {
            Systems = { [30000142] = new("Jita", 0.95, 10000002, 20000020), [30002813] = new("Tama", 0.3, 10000002, 20000020) },
            GateDestinations = { [50001248] = 30002813, [50009999] = 31999999 }
        };

        Assert.Equal("the Tama gate", sde.GateName(50001248));
        Assert.Null(sde.GateName(50009999)); // destination system unknown
        Assert.Null(sde.GateName(1));         // not a stargate
    }

    [Fact]
    public void SdeLiteVersion_WasBumpedForTheGateMap()
        => Assert.True(SdeLite.CurrentVersion >= 8, "SdeLite gained GateDestinations: old caches must rebuild");

    private void ReplaceZip(string regionName)
    {
        var zipPath = _fake.Service.ZipPath;
        File.Delete(zipPath);
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using var w = new StreamWriter(zip.CreateEntry("mapRegions.jsonl").Open());
            w.WriteLine("{\"_key\":10000002,\"name\":{\"en\":\"" + regionName + "\"}}");
        }
        File.SetLastWriteTimeUtc(zipPath, DateTime.UtcNow.AddMinutes(5));
    }

    [Fact]
    public void ZipStamp_IsCheckedAtMostEvery30Seconds()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var tables = new SdeTables(_fake.Service, () => now);
        Assert.Equal("The Forge", SdeTables.Text(tables.Find("mapRegions", 10000002)!.Value, "name"));

        ReplaceZip("Updated Forge");

        now += TimeSpan.FromSeconds(10); // within the interval: the cached index is used, the zip not looked at
        Assert.Equal("The Forge", SdeTables.Text(tables.Find("mapRegions", 10000002)!.Value, "name"));

        now += SdeTables.StampCheckInterval; // past it: the new stamp drops the caches
        Assert.Equal("Updated Forge", SdeTables.Text(tables.Find("mapRegions", 10000002)!.Value, "name"));
    }

    [Fact]
    public void ZipStamp_IsCheckedAgainWhenTheClockGoesBack()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var tables = new SdeTables(_fake.Service, () => now);
        tables.Find("mapRegions", 10000002);
        ReplaceZip("Updated Forge");

        now -= TimeSpan.FromHours(1);
        Assert.Equal("Updated Forge", SdeTables.Text(tables.Find("mapRegions", 10000002)!.Value, "name"));
    }
}
