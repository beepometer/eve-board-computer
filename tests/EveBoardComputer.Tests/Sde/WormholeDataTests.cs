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

    [Fact]
    public void JSpaceSystems_HaveClassEffectAndStatics()
    {
        if (Data() is not { } wh) return;

        Assert.True(wh.SystemsByName.Count > 2500);
        var thera = wh.SystemsByName["Thera"];
        Assert.Equal("Thera", wh.Area(thera.Class));
        var shattered = wh.SystemsByName.Values.First(s => s.Shattered && s.Class == 13);
        Assert.True(shattered.Shattered);
    }

    [Fact]
    public void Holes_KnowMassAndSignatureStrength()
    {
        if (Data() is not { } wh) return;

        var h296 = wh.Holes["H296"];
        Assert.Equal("C5", wh.Area(h296.Destination));
        Assert.True(h296.JumpMass >= 1_000_000_000);
        Assert.NotNull(wh.Holes["K162"]);
    }

    [Fact]
    public void Effects_ScaleWithClass()
    {
        if (Data() is not { } wh) return;

        var c1 = wh.EffectFor("Red Giant", 1)!;
        var c6 = wh.EffectFor("Red Giant", 6)!;
        Assert.Equal("+30%", c1["Buffs"]["Smart Bomb Damage"]);
        Assert.Equal("+100%", c6["Buffs"]["Smart Bomb Damage"]);
    }

    [Fact]
    public void Sites_AreCategorised()
    {
        if (Data() is not { } wh) return;

        var site = wh.Sites.First(s => s.Name.StartsWith("Forgotten Perimeter", StringComparison.Ordinal));
        Assert.Equal("Relic Site", site.Category);
        Assert.Contains(wh.Sites, s => s.WormholeCode == "K162");
    }
}
