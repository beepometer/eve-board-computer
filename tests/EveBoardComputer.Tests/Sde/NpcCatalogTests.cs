using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Sde;

/// <summary>The NPC catalog against CCP's static data (needs the SDE; skips otherwise).</summary>
public sealed class NpcCatalogTests
{
    private static readonly Lazy<NpcCatalog?> Catalog = new(() => File.Exists(TestData.SdeZip) ? NpcCatalog.Build(TestData.SdeZip) : null);

    [Fact]
    public void Breaker_FiresMissiles_ScramsAndWebs()
    {
        if (Catalog.Value?.Find("Gistum Breaker") is not { } n) return;
        Assert.True(n.Damage[3] > n.Damage[2] && n.Damage[2] > 0, "explosive/kinetic missiles");
        Assert.Equal(0, n.Damage[0]);
        Assert.True(n.Scram);
        Assert.True(n.Web);
        Assert.Equal(3500, n.Orbit);
        Assert.Equal(0.46, n.Resonance[0][0]); // shield EM
    }

    [Fact]
    public void Nullifier_Jams_AndEngraver_FiresLasers()
    {
        if (Catalog.Value is not { } c) return;
        Assert.True(c.Find("Pithum Nullifier")!.Jam);
        var engraver = c.Find("Corpum Arch Engraver")!;
        Assert.True(engraver.Damage[0] > 0 && engraver.Damage[1] > 0, "EM/thermal");
        Assert.False(engraver.Scram);
        Assert.True(engraver.Ehp([0.5, 0.5, 0, 0]) > engraver.Hp.Sum(), "resists make EHP larger than raw HP");
    }

    [Fact]
    public void ManyNpcs_AreKnown()
    {
        if (Catalog.Value is not { } c) return;
        Assert.True(c.ByName.Count > 5000, $"{c.ByName.Count} NPCs");
    }
}
