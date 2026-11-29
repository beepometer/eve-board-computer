using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Sde;

/// <summary>The NPC catalog against CCP's static data (needs the SDE; skips otherwise).</summary>
public sealed class NpcCatalogTests
{
    private static readonly Lazy<NpcCatalog?> Catalog = new(() => File.Exists(TestData.SdeZip) ? NpcCatalog.Build(TestData.SdeZip) : null);

    [SdeFact]
    public void Breaker_FiresMissiles_ScramsAndWebs()
    {
        var n = Catalog.Value?.Find("Gistum Breaker") ?? throw TestData.NoData();
        Assert.True(n.Damage[3] > n.Damage[2] && n.Damage[2] > 0, "explosive/kinetic missiles");
        Assert.Equal(0, n.Damage[0]);
        Assert.True(n.Scram);
        Assert.True(n.Web);
        Assert.Equal(3500, n.Orbit);
        Assert.Equal(0.46, n.Resonance[0][0]); // shield EM
    }

    [SdeFact]
    public void Nullifier_Jams_AndEngraver_FiresLasers()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        Assert.True(c.Find("Pithum Nullifier")!.Jam);
        var engraver = c.Find("Corpum Arch Engraver")!;
        Assert.True(engraver.Damage[0] > 0 && engraver.Damage[1] > 0, "EM/thermal");
        Assert.False(engraver.Scram);
        Assert.True(engraver.Ehp([0.5, 0.5, 0, 0]) > engraver.Hp.Sum(), "resists make EHP larger than raw HP");
    }

    [SdeFact]
    public void FireCadence_IsKnownPerWeapon()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        var breaker = c.Find("Gistum Breaker")!;   // turrets every 5 s and missiles every 7.5 s
        Assert.Equal(5, breaker.TurretCycle);
        Assert.Equal(7.5, breaker.MissileCycle);
        Assert.False(string.IsNullOrEmpty(breaker.MissileName));
        Assert.Equal(7.5, breaker.CycleFor(breaker.MissileName));
        Assert.Equal(5, breaker.CycleFor(null));
        Assert.Equal(breaker.Dps, breaker.StreamDamage(true).Sum() + breaker.StreamDamage(false).Sum(), 1);
        Assert.Equal(225, breaker.CruiseSpeed);
        var herald = c.Find("Corpii Herald")!;
        Assert.Equal((2.5, 0.0), (herald.TurretCycle, herald.MissileCycle));
    }

    [SdeFact]
    public void MissionSentriesAndStructures_ResolveFromTheWikisShortNames()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        // Category 11 holds the mission sentries with their weapons
        var battery = c.Find("Sansha Light Missile Battery")!;
        Assert.True(battery.Dps > 0 && battery.MissileCycle == 20, $"{battery.Dps} dps every {battery.MissileCycle} s");
        Assert.True(c.Find("Angel Light Missile Battery") is { Dps: > 0 });
        Assert.Equal("Sansha Stasis Tower", Assert.Single(c.Resolve("Starbase Stasis Tower", ["Sansha"])).Name);
        Assert.True(c.Find("Sansha Stasis Tower")!.Web);
        Assert.Equal("Blood Heavy Missile Battery", Assert.Single(c.Resolve("Heavy Missile Launcher Battery", ["Blood"])).Name);
        Assert.Equal("Tower Sentry Bloodraider I", Assert.Single(c.Resolve("Light Sentry", ["Blood"])).Name);
        Assert.Equal("Angel Light Missile Battery", Assert.Single(c.Resolve("Light Missile Battery", NpcCatalog.FactionsIn("Striking Down Two Flies With One Swing (Angel Catel & Mercenaries)"))).Name);
        // No faction known: every faction's tower
        Assert.True(c.Resolve("Stasis Tower").Count >= 5);
        Assert.Equal("Corpii Herald", Assert.Single(c.Resolve("Corpii Herald", ["Sansha"])).Name);
    }

    [Fact]
    public void FactionsIn_ReadsTheMissionTitle()
    {
        Assert.Equal(["Sansha"], NpcCatalog.FactionsIn("The Blockade (Sansha's Nation) (Level 3)"));
        Assert.Equal(["Blood"], NpcCatalog.FactionsIn("The Blockade (Blood Raiders) (Level 2)"));
        Assert.Equal(["Amarr", "Caldari"], NpcCatalog.FactionsIn("Surprise Surprise (Amarr & Caldari)"));
        Assert.Empty(NpcCatalog.FactionsIn(null));
    }

    [SdeFact]
    public void ManyNpcs_AreKnown()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        Assert.True(c.ByName.Count > 5000, $"{c.ByName.Count} NPCs");
    }
}
