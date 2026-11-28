using eve_mcp_server.Sde;
using eve_mcp_server.Tools;

namespace eve_mcp_server.Tests.Sde;

public class AdvisorTests
{
    private static SdeLite Sde()
    {
        var sde = new SdeLite
        {
            Types =
            {
                [587] = new("Rifter", 25, true, 27289),
                [484] = new("125mm Gatling AutoCannon I", 55, true, 5),
                [178] = new("EMP S", 83, true, 0.0025),
                [34] = new("Tritanium", 18, true, 0.01),
                [2454] = new("Hobgoblin I", 100, true, 5),
                [2046] = new("Damage Control I", 60, true, 5),
            }
        };
        sde.Index();
        return sde;
    }

    [Fact]
    public void ParseItems_ReadsEftFit()
    {
        const string eft = """
            [Rifter, My Rifter]
            Damage Control I
            [Empty Med slot]

            125mm Gatling AutoCannon I, EMP S
            125mm Gatling AutoCannon I, EMP S

            Hobgoblin I x2
            """;

        var (lines, unknown, ship) = MarketAdvisorTools.ParseItems(eft, Sde());

        Assert.Equal("Rifter", ship);
        Assert.Empty(unknown);
        Assert.Equal(2, lines.Where(l => l.TypeId == 484).Sum(l => l.Quantity));
        Assert.Contains(lines, l => l.TypeId == 178 && l.LoadedCharge);
        Assert.Equal(2, lines.Single(l => l.TypeId == 2454).Quantity);
        Assert.Single(lines, l => l.TypeId == 587);
    }

    [Theory]
    [InlineData("Tritanium x1000", 1000)]
    [InlineData("1,000x Tritanium", 1000)]
    [InlineData("Tritanium\t25,000", 25000)]
    public void ParseItems_ReadsQuantities(string text, long qty)
    {
        var (lines, _, _) = MarketAdvisorTools.ParseItems(text, Sde());
        Assert.Equal(qty, Assert.Single(lines).Quantity);
    }

    [Fact]
    public void ParseItems_CommaListAndUnknowns()
    {
        var (lines, unknown, _) = MarketAdvisorTools.ParseItems("Tritanium, Rifter, Not An Item", Sde());
        Assert.Equal(2, lines.Count);
        Assert.Equal(["Not An Item"], unknown);
    }

    [Fact]
    public void RealSde_MissionsMasteriesImplants()
    {
        var zip = Path.Combine("C:\\Tools\\eve-mcp-server-data\\sde", "sde.zip");
        if (!File.Exists(zip)) return;
        var sde = SdeService.BuildFromZip(zip, CancellationToken.None);
        sde.Index();

        Assert.Equal(SdeLite.CurrentVersion, sde.Version);
        Assert.Contains(sde.Missions.Values, m => m.Name == "The Blockade" && m.Kind == "kill");
        Assert.Contains(sde.Missions.Values, m => m.Kind == "courier" && m.CourierTypeId > 0);
        Assert.True(sde.Masteries.ContainsKey(sde.TypeByName["Gnosis"]));
        Assert.Equal(5, sde.Masteries[sde.TypeByName["Gnosis"]].Count);
        Assert.Contains(sde.Certificates.Values, c => c.Name == "Small Energy Turret");

        // Limited Ocular Filter: +perception
        var filter = sde.TypeByName["Limited Ocular Filter"];
        Assert.True(sde.ImplantBonuses[filter][3] > 0);
    }
}
