using System.Text.Json;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class SignatureTests
{
    [Theory]
    [InlineData("Collapsed Drifter Cache", "Collapsed Drifter Cache", "Relic Site", "C3")]
    [InlineData("fabricated drone", "Rogue Fabricated Cache", "Relic Site", "C1")]
    [InlineData("Ambushed State Expedition", "Ambushed State Expedition", "Combat Site", "Low-sec")]
    [InlineData("SARO Surveillance Outpost", "SARO Surveillance Outpost", "Data Site", "High-sec")]
    [InlineData("SARO Ore Holding", "SARO Ore Holding", "Ore Site", "High-sec")]
    [InlineData("Phased Asteroid Field", "Phased Field", "Ore Site", "High-sec")]
    public async Task CuratedSitesIncludeCategorySpawnAreaAndSource(string query, string name, string category, string spawn)
    {
        var wormholes = new WormholeStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        using var json = JsonDocument.Parse(await NavTools.Signature(wormholes, query));
        var match = Assert.Single(json.RootElement.GetProperty("results")[0].GetProperty("matches").EnumerateArray());
        Assert.Equal(name, match.GetProperty("name").GetString());
        Assert.Equal(category, match.GetProperty("category").GetString());
        Assert.Contains(spawn, match.GetProperty("spawns_in").EnumerateArray().Select(area => area.GetString()));
        Assert.StartsWith("https://", match.GetProperty("source").GetString());
    }

    [Fact]
    public async Task MissingDownloadStillReportsKnownSitesAndExplainsMisses()
    {
        var wormholes = new WormholeStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        using var json = JsonDocument.Parse(await NavTools.Signature(wormholes, "Infested Research Facility\nUnknown Test Site"));
        var results = json.RootElement.GetProperty("results");
        var match = Assert.Single(results[0].GetProperty("matches").EnumerateArray());
        Assert.Equal("Combat Site", match.GetProperty("category").GetString());
        Assert.Empty(match.GetProperty("spawns_in").EnumerateArray());
        Assert.Empty(results[1].GetProperty("matches").EnumerateArray());
        Assert.Contains("Update static data", results[1].GetProperty("note").GetString());
    }

    [WormholeFact]
    public async Task ProbeScannerPasteMatchesBothCatalogsAndExplainsUnknownNames()
    {
        var store = new WormholeStore(TestData.WormholesDir);
        const string paste = "AAA-123\tCosmic Signature\tRelic Site\tCollapsed Drifter Cache\t100%\t1 AU\n"
            + "BBB-234\tCosmic Signature\tCombat Site\tSansha Hideaway\t100%\t2 AU\n"
            + "CCC-345\tCosmic Signature\tData Site\tUnknown Test Site\t100%\t3 AU\n"
            + "DDD-456\tCosmic Signature\t\t\t12%\t4 AU";
        using var json = JsonDocument.Parse(await NavTools.Signature(store, paste));
        var results = json.RootElement.GetProperty("results");
        Assert.Single(results[0].GetProperty("matches").EnumerateArray());
        Assert.Contains(results[1].GetProperty("matches").EnumerateArray(), match =>
            match.GetProperty("name").GetString() == "Sansha Hideaway");
        Assert.Empty(results[2].GetProperty("matches").EnumerateArray());
        Assert.Equal("Not in signature data.", results[2].GetProperty("note").GetString());
        Assert.Contains("Unknown%20Test%20Site", results[2].GetProperty("wiki").GetString());
        Assert.Equal("DDD-456", results[3].GetProperty("signature").GetString());
        Assert.StartsWith("Not scanned down yet", results[3].GetProperty("note").GetString());
    }
}
