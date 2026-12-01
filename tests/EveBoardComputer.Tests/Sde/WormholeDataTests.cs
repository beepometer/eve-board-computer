using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Sde;

/// <summary>WormholeSystems' tables, when downloaded (skips otherwise).</summary>
public sealed class WormholeDataTests
{
    private static WormholeData? Data()
    {
        var folder = Environment.GetEnvironmentVariable("EVEBC_WORMHOLES_DIR") is { Length: > 0 } d ? d : DataPaths.Wormholes;
        return WormholeData.Load(folder);
    }

    [WormholeFact]
    public void JSpaceSystems_HaveClassEffectAndStatics()
    {
        var wh = Data() ?? throw TestData.NoData();

        Assert.True(wh.SystemsByName.Count > 2500);
        var thera = wh.SystemsByName["Thera"];
        Assert.Equal("Thera", wh.Area(thera.Class));
        var shattered = wh.SystemsByName.Values.First(s => s.Shattered && s.Class == 13);
        Assert.True(shattered.Shattered);
    }

    [WormholeFact]
    public void Holes_KnowMassAndSignatureStrength()
    {
        var wh = Data() ?? throw TestData.NoData();

        var h296 = wh.Holes["H296"];
        Assert.Equal("C5", wh.Area(h296.Destination));
        Assert.True(h296.JumpMass >= 1_000_000_000);
        Assert.NotNull(wh.Holes["K162"]);
    }

    [WormholeFact(Sde = true)]
    public void Effects_ScaleWithClass()
    {
        var wh = Data() ?? throw TestData.NoData();

        var sde = SdeService.BuildFromZip(TestData.SdeZip, default);
        sde.Index();
        var dogma = wh.NeedsDogma("Red Giant", 1) ? DogmaData.Build(TestData.SdeZip, sde, default) : null;
        var c1 = wh.EffectFor("Red Giant", 1, sde, dogma)!;
        var c6 = wh.EffectFor("Red Giant", 6, sde, dogma)!;
        Assert.Equal("+30%", c1["Buffs"]["Smart Bomb Damage"]);
        Assert.Equal("+100%", c6["Buffs"]["Smart Bomb Damage"]);
    }

    [WormholeFact]
    public void Sites_AreCategorised()
    {
        var wh = Data() ?? throw TestData.NoData();

        var site = wh.Sites.First(s => s.Name.StartsWith("Forgotten Perimeter", StringComparison.Ordinal));
        Assert.Equal("Relic Site", site.Category);
        Assert.Contains(wh.Sites, s => s.WormholeCode == "K162");
    }
}
