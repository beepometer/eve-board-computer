using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Dogma;

/// <summary>Fitting engine against the real SDE (skipped when it is not installed).</summary>
public class FitEngineTests
{
    private static readonly string Zip = TestData.SdeZip;
    private static readonly Lazy<(SdeLite Sde, DogmaData Dogma)?> Data = new(() =>
    {
        if (!File.Exists(Zip)) return null;
        var sde = SdeService.BuildFromZip(Zip, CancellationToken.None);
        sde.Index();
        return (sde, ClientEffects.Patch(DogmaData.Build(Zip, sde, CancellationToken.None)));
    });

    private static FitEngine Engine(string eft, bool allFive)
    {
        var (sde, dogma) = Data.Value!.Value;
        var fit = FitParser.Parse(eft, sde, dogma);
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

    [Theory]
    [InlineData(7, 0, 0, 2)]
    [InlineData(7, 2, 0, 4)]
    [InlineData(12, 5, 2, 9)]
    [InlineData(3, 5, 5, 3)]
    public void TargetLimitRespectsHullAndPilot(int hull, int targeting, int advanced, int expected)
    {
        var dogma = new DogmaData { TypeAttributes = { [1] = new() { [192] = hull } } };
        var engine = new FitEngine(dogma, new SdeLite(), 1);
        engine.AddSkill(3429, targeting);
        engine.AddSkill(3430, advanced);
        engine.Wire();

        Assert.Equal(expected, FitStats.Compute(engine).Targeting.MaxTargets);
    }

    [SdeFact]
    public void VexorChoosesHighestDpsLegalDroneFlight()
    {
        var engine = Engine("[Vexor, mixed]\nOgre II x3\nHammerhead II x2\nHobgoblin II x1", allFive: true);
        var drones = engine.Drones;
        double Dps(DogmaItem d) => new[] { 114, 116, 117, 118 }.Sum(a => engine.Get(d, a))
            * engine.Get(d, 64) / (engine.Get(d, 51) / 1000);
        var best =
            from ogres in Enumerable.Range(0, drones[0].Quantity + 1)
            from hammerheads in Enumerable.Range(0, drones[1].Quantity + 1)
            from hobgoblins in Enumerable.Range(0, drones[2].Quantity + 1)
            where ogres + hammerheads + hobgoblins <= engine.Get(engine.Character, 352)
                && ogres * engine.Get(drones[0], 1272) + hammerheads * engine.Get(drones[1], 1272)
                + hobgoblins * engine.Get(drones[2], 1272) <= engine.Get(engine.Ship, 1271)
            select ogres * Dps(drones[0]) + hammerheads * Dps(drones[1]) + hobgoblins * Dps(drones[2]);

        var damage = FitStats.Compute(engine).Damage;
        Assert.Equal(Math.Round(best.Max(), 1), damage.DroneDps);
        Assert.Equal(new[] { "Ogre II x2", "Hammerhead II x2", "Hobgoblin II x1" }, damage.DronesLaunched);
    }

    [SdeFact]
    public void OfflineExpandedCargoholdKeepsDrawbacksWithoutCargoBonus()
    {
        var absent = Engine("[Iteron Mark V, absent]", allFive: false);
        var offline = Engine("[Iteron Mark V, offline]\nExpanded Cargohold II /offline", allFive: false);
        var online = Engine("[Iteron Mark V, online]\nExpanded Cargohold II", allFive: false);
        Assert.Equal(ModuleState.Offline, Assert.Single(offline.Modules).State);

        var baseSpeed = FitStats.Compute(absent).Navigation.MaxVelocity;
        var offlineSpeed = FitStats.Compute(offline).Navigation.MaxVelocity;
        Assert.True(offlineSpeed < baseSpeed);
        Assert.Equal(FitStats.Compute(online).Navigation.MaxVelocity, offlineSpeed);
        Assert.Equal(online.Get(online.Ship, 9), offline.Get(offline.Ship, 9));
        Assert.Equal(absent.Get(absent.Ship, 38), offline.Get(offline.Ship, 38));
        Assert.True(online.Get(online.Ship, 38) > offline.Get(offline.Ship, 38));
    }

    [SdeFact]
    public void PasteLoadedArmorRepairReportsBurstAndReloadAdjustedSustainedRates()
    {
        var empty = FitStats.Compute(Engine("[Rifter, unloaded]\nSmall Ancillary Armor Repairer", allFive: false)).Tank;
        var loaded = FitStats.Compute(Engine("[Rifter, loaded]\nSmall Ancillary Armor Repairer, Nanite Repair Paste", allFive: false)).Tank;

        Assert.Null(empty.ArmorBurstRepHpPerSecond);
        Assert.Equal(8.7, empty.ArmorRepHpPerSecond);
        Assert.Equal(26.0, loaded.ArmorBurstRepHpPerSecond);
        // Eight cycles repairing 156 HP every six seconds, followed by a 60-second reload.
        Assert.Equal(Math.Round(156.0 * 8 / (6 * 8 + 60), 1), loaded.ArmorRepHpPerSecond);
        Assert.True(loaded.BurstRepEhpPerSecond > loaded.ActiveRepEhpPerSecond);
    }

    [SdeFact]
    public void ChargedShieldBoosterReportsBurstAndReloadAdjustedSustainedRates()
    {
        var empty = FitStats.Compute(Engine("[Rifter, unloaded]\nSmall Ancillary Shield Booster", allFive: false)).Tank;
        var loaded = FitStats.Compute(Engine("[Rifter, loaded]\nSmall Ancillary Shield Booster, Navy Cap Booster 50", allFive: false)).Tank;

        Assert.Null(empty.ShieldBurstBoostHpPerSecond);
        Assert.Equal(26.0, empty.ShieldBoostHpPerSecond);
        Assert.Equal(26.0, loaded.ShieldBurstBoostHpPerSecond);
        Assert.Equal(Math.Round(52.0 * 4 / (2 * 4 + 60), 1), loaded.ShieldBoostHpPerSecond);
        Assert.Equal(empty.ActiveRepEhpPerSecond, loaded.BurstRepEhpPerSecond);
        Assert.True(loaded.BurstRepEhpPerSecond > loaded.ActiveRepEhpPerSecond);
    }

    [SdeFact]
    public void SkillBonuses_MatchPublishedValues()
    {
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
    public void RepeatedDamageModifiersDiminishWithoutSde()
    {
        const long gunId = 2, gyroId = 3;
        const int damageMultiplier = 64, effectId = 4;
        var dogma = new DogmaData
        {
            Attributes = { [damageMultiplier] = new("damageMultiplier", 1, Stackable: false, HighIsGood: true) },
            TypeAttributes =
            {
                [gunId] = new() { [damageMultiplier] = 2.5 },
                [gyroId] = new() { [damageMultiplier] = 1.1 }
            },
            TypeEffects = { [gyroId] = [effectId] },
            Effects =
            {
                [effectId] = new("projectileDamage", 0,
                    [new("LocationGroupModifier", "shipID", damageMultiplier, damageMultiplier, 4, 55, null)])
            }
        };
        var sde = new SdeLite { Types = { [gunId] = new("Autocannon", 55, true, 5) } };
        var engine = new FitEngine(dogma, sde, 1);
        var gun = engine.AddModule(gunId, "HiSlot0", ModuleState.Active, null);
        for (var i = 0; i < 3; i++)
            engine.AddModule(gyroId, $"LoSlot{i}", ModuleState.Online, null);
        engine.Wire();

        Assert.Equal(2.5 * 1.1 * 1.08691 * 1.05706, engine.Get(gun, damageMultiplier), 4);
    }

    [SdeFact]
    public void StackingPenalty_AppliesToRepeatedDamageMods()
    {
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

    [SdeFact]
    public void TacticalMode_SharpshooterMultipliesDamageByFourThirds()
    {
        var (sde, dogma) = Data.Value!.Value;
        const string fit = """
            [Confessor, modes]
            True Sansha Heat Sink

            [Empty Med slot]

            Small Focused Pulse Laser II, Conflagration S
            """;
        double Dps(string? mode)
        {
            var parsed = FitParser.Parse(fit, sde);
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

    [SdeFact]
    public void Stats_ProduceSaneNumbersForARealFit()
    {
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
