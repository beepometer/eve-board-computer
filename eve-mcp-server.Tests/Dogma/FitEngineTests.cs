using eve_mcp_server.Dogma;
using eve_mcp_server.Sde;
using eve_mcp_server.Tools;

namespace eve_mcp_server.Tests.Dogma;

/// <summary>Fitting engine against the real SDE (skipped when it is not installed).</summary>
public class FitEngineTests
{
    private static readonly string Zip = Path.Combine("C:\\Tools\\eve-mcp-server-data\\sde", "sde.zip");
    private static readonly Lazy<(SdeLite Sde, DogmaData Dogma)?> Data = new(() =>
    {
        if (!File.Exists(Zip)) return null;
        var sde = SdeService.BuildFromZip(Zip, CancellationToken.None);
        sde.Index();
        return (sde, DogmaData.Build(Zip, sde, CancellationToken.None));
    });

    private static FitEngine Engine(string eft, bool allFive)
    {
        var (sde, dogma) = Data.Value!.Value;
        var fit = FitTools.Parse(eft, sde);
        var e = new FitEngine(dogma, sde, fit.ShipTypeId);
        foreach (var m in fit.Modules) e.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
        foreach (var d in fit.Drones) e.AddDrone(d.TypeId, d.Quantity);
        if (allFive)
            foreach (var s in sde.Skills.Keys.Where(s => sde.Types[s].Published)) e.AddSkill(s, 5);
        e.Wire();
        return e;
    }

    private static double BaseOf(string type, int attr)
    {
        var (sde, dogma) = Data.Value!.Value;
        return dogma.TypeAttributes[sde.TypeByName[type]][attr];
    }

    [Fact]
    public void SkillBonuses_MatchPublishedValues()
    {
        if (Data.Value is null) return;
        var none = Engine("[Rifter, x]", allFive: false);
        var five = Engine("[Rifter, x]", allFive: true);

        Assert.Equal(BaseOf("Rifter", 263), none.Get(none.Ship, 263), 3);              // no skills: base shield
        Assert.Equal(BaseOf("Rifter", 263) * 1.25, five.Get(five.Ship, 263), 3);       // Shield Management V
        Assert.Equal(BaseOf("Rifter", 265) * 1.25, five.Get(five.Ship, 265), 3);       // Hull Upgrades V
        Assert.Equal(BaseOf("Rifter", 482) * 1.25, five.Get(five.Ship, 482), 3);       // Capacitor Management V
        Assert.Equal(BaseOf("Rifter", 55) * 0.75, five.Get(five.Ship, 55), 3);         // Capacitor Systems Operation V
        Assert.Equal(BaseOf("Rifter", 37) * 1.25, five.Get(five.Ship, 37), 3);         // Navigation V
    }

    [Fact]
    public void StackingPenalty_AppliesToRepeatedDamageMods()
    {
        if (Data.Value is null) return;
        const string fit = """
            [Rifter, gyros]
            Gyrostabilizer II
            Gyrostabilizer II
            Gyrostabilizer II

            [Empty Med slot]

            200mm AutoCannon II, EMP S
            """;
        var e = Engine(fit, allFive: false);
        var gun = e.Modules.First(m => m.Flag.StartsWith("HiSlot"));
        var gyro = e.Modules.First(m => m.Name == "Gyrostabilizer II");
        var bonus = e.Base(gyro, 64) - 1; // damage multiplier bonus per gyro, e.g. 0.10
        var expected = e.Base(gun, 64)
                       * (1 + bonus)
                       * (1 + bonus * Math.Exp(-Math.Pow(1 / 2.67, 2)))
                       * (1 + bonus * Math.Exp(-Math.Pow(2 / 2.67, 2)));

        Assert.Equal(expected, e.Get(gun, 64), 4);
    }

    [Fact]
    public void TacticalMode_SharpshooterMultipliesDamageByFourThirds()
    {
        if (Data.Value is null) return;
        var (sde, dogma) = Data.Value!.Value;
        const string fit = """
            [Confessor, modes]
            True Sansha Heat Sink

            [Empty Med slot]

            Small Focused Pulse Laser II, Conflagration S
            """;
        double Dps(string? mode)
        {
            var parsed = FitTools.Parse(fit, sde);
            var e = new FitEngine(dogma, sde, parsed.ShipTypeId);
            if (mode is not null) e.SetMode(sde.Types.First(kv => kv.Value.Name == $"Confessor {mode} Mode").Key);
            foreach (var m in parsed.Modules) e.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
            foreach (var s in sde.Skills.Keys.Where(s => sde.Types[s].Published)) e.AddSkill(s, 5);
            e.Wire();
            return System.Text.Json.JsonSerializer.SerializeToElement(FitStats.Compute(e)).GetProperty("damage").GetProperty("dps").GetDouble();
        }
        // In-game check 2026-11-29: 4 guns showed 337 without the mode and 449 in Sharpshooter (x1.333, not stacking-penalized)
        Assert.Equal(Dps("Defense") / 0.75, Dps("Sharpshooter"), 0);
    }

    [Fact]
    public void Stats_ProduceSaneNumbersForARealFit()
    {
        if (Data.Value is null) return;
        const string fit = """
            [Gnosis, test]
            Damage Control II
            Medium Armor Repairer II
            Energized Adaptive Nano Membrane II

            10MN Afterburner II
            Cap Recharger II

            Heavy Pulse Laser II, Scorch M
            Heavy Pulse Laser II, Scorch M
            Heavy Pulse Laser II, Scorch M

            Hobgoblin II x5
            """;
        var e = Engine(fit, allFive: true);
        var stats = System.Text.Json.JsonSerializer.SerializeToElement(FitStats.Compute(e));

        var dps = stats.GetProperty("damage").GetProperty("dps").GetDouble();
        var ehp = stats.GetProperty("tank").GetProperty("ehp").GetDouble();
        var speed = stats.GetProperty("navigation").GetProperty("velocity_with_prop").GetDouble();
        Assert.InRange(dps, 150, 700);        // 3 HPL II + 5 Hobgoblin II at all V
        Assert.InRange(ehp, 8000, 60000);
        Assert.InRange(speed, 250, 600);      // battlecruiser with a 10MN AB
        Assert.True(stats.GetProperty("tank").GetProperty("armor_rep_hp_per_s").GetDouble() > 0);
    }
}
