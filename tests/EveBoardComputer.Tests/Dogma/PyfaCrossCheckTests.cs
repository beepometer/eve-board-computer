using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Dogma;

/// <summary>
/// Reference numbers from Pyfa 2.70.1 (all skills V, no implants), computed headlessly on
/// 2026-11-29 for the same fits; the engine must stay within 1%. Needs the SDE (skips otherwise).
/// Pyfa's data was client build 3724492, ours 3754864: no differences showed for these fits.
/// </summary>
public sealed class PyfaCrossCheckTests
{
    private static readonly Lazy<(SdeLite Sde, DogmaData Dogma)?> Data = new(() =>
    {
        if (!File.Exists(TestData.SdeZip)) return null;
        var sde = SdeService.BuildFromZip(TestData.SdeZip, CancellationToken.None);
        sde.Index();
        return (sde, ClientEffects.Patch(DogmaData.Build(TestData.SdeZip, sde, CancellationToken.None)));
    });

    private static JsonElement? Stats(string eft)
    {
        if (Data.Value is not { } d) return null;
        var fit = FitParser.Parse(eft, d.Sde, d.Dogma);
        var e = new FitEngine(d.Dogma, d.Sde, fit.ShipTypeId);
        foreach (var m in fit.Modules) e.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
        foreach (var dr in fit.Drones) e.AddDrone(dr.TypeId, dr.Quantity);
        foreach (var s in d.Sde.Skills.Keys.Where(s => d.Sde.Types[s].Published)) e.AddSkill(s, 5);
        e.Wire();
        return JsonSerializer.SerializeToElement(FitStats.Compute(e));
    }

    private static void Near(double expected, double actual, double tolerance = 0.01)
        => Assert.InRange(actual, expected * (1 - tolerance), expected * (1 + tolerance));

    [SdeFact]
    public void Missiles_GetTheirSkillDamageBonuses()
    {
        // Light Missiles ×1.25 and Warhead Upgrades come from client-implemented effects
        var s = Stats("[Caracal, T]\nBallistic Control System II\nBallistic Control System II\nDamage Control II\n\n10MN Afterburner II\nLarge Shield Extender II\nMultispectrum Shield Hardener II\nMedium Shield Booster II\nCap Recharger II\n\nRapid Light Missile Launcher II, Scourge Fury Light Missile\nRapid Light Missile Launcher II, Scourge Fury Light Missile\nRapid Light Missile Launcher II, Scourge Fury Light Missile\nRapid Light Missile Launcher II, Scourge Fury Light Missile\nRapid Light Missile Launcher II, Scourge Fury Light Missile\n\nMedium Core Defense Field Extender I\nMedium Core Defense Field Extender I\nMedium Core Defense Field Extender I") ?? throw TestData.NoData();
        Near(363.8, s.GetProperty("damage").GetProperty("dps").GetDouble());
        Near(953.5, s.GetProperty("damage").GetProperty("volley").GetDouble());
    }

    [SdeFact]
    public void Drones_GetTheirSkillDamageBonuses()
    {
        var s = Stats("[Vexor, T]\nDrone Damage Amplifier II\nDrone Damage Amplifier II\nMedium Armor Repairer II\nMultispectrum Energized Membrane II\n\n10MN Afterburner II\nCap Recharger II\nOmnidirectional Tracking Link II\n\nHeavy Neutron Blaster II, Void M\nHeavy Neutron Blaster II, Void M\nHeavy Neutron Blaster II, Void M\nHeavy Neutron Blaster II, Void M\n\nMedium Auxiliary Nano Pump I\nMedium Auxiliary Nano Pump I\nMedium Capacitor Control Circuit I\n\nHammerhead II x5") ?? throw TestData.NoData();
        Near(337.3, s.GetProperty("damage").GetProperty("drone_dps").GetDouble());
        Near(663.8, s.GetProperty("damage").GetProperty("dps").GetDouble());
    }

    [SdeFact]
    public void CapBoosters_UseTheirClipAndReload()
    {
        // Two Navy 200 charges cycle for 12 s each before a 10 s reload.
        // At 3m33s the shield booster needs 54 GJ and the capacitor holds about 48 GJ.
        // The injector is ready at the same timestamp and covers that activation.
        var s = Stats("[Hawk, T]\nBallistic Control System II\nDamage Control II\n\n1MN Afterburner II\nMedium Shield Booster II\nMultispectrum Shield Hardener II\nSmall Capacitor Booster II, Navy Cap Booster 200\n\nRocket Launcher II, Caldari Navy Scourge Rocket\nRocket Launcher II, Caldari Navy Scourge Rocket\nRocket Launcher II, Caldari Navy Scourge Rocket\nRocket Launcher II, Caldari Navy Scourge Rocket\n\nSmall Capacitor Control Circuit I\nSmall Core Defense Field Purger I") ?? throw TestData.NoData();
        var cap = s.GetProperty("capacitor");
        Assert.False(cap.GetProperty("stable").GetBoolean());
        Assert.Equal(11.8, cap.GetProperty("booster_per_s").GetDouble());
        Assert.Equal("4m 40s", cap.GetProperty("lasts").GetString());
    }

    [SdeFact]
    public void EmptySectionsDoNotShiftModulesIntoTheWrongSlots()
    {
        // No high slots: the rigs must still be rigs (Pyfa places modules by their slot type)
        var s = Stats("[Myrmidon, T]\nMedium Armor Repairer II\nMedium Armor Repairer II\nMultispectrum Energized Membrane II\nMultispectrum Energized Membrane II\nDrone Damage Amplifier II\nDamage Control II\n\n10MN Afterburner II\nMedium Capacitor Booster II, Navy Cap Booster 400\nCap Recharger II\n\n\nMedium Auxiliary Nano Pump I\nMedium Auxiliary Nano Pump I\nMedium Nanobot Accelerator I\n\nHammerhead II x5") ?? throw TestData.NoData();
        var slots = s.GetProperty("fitting").GetProperty("slots");
        Assert.Equal("0 / 5", slots.GetProperty("high").GetString());
        Assert.Equal("3 / 3", slots.GetProperty("rig").GetString());
        Assert.True(s.GetProperty("capacitor").GetProperty("stable").GetBoolean());
    }

    [SdeFact]
    public void AlignWithProp_CountsThePropModuleMass()
    {
        var s = Stats("[Confessor, T]\nHeat Sink II\nHeat Sink II\nDamage Control II\n\n1MN Afterburner II\nSmall Cap Battery II\nCap Recharger II\n\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S\n\nSmall Energy Locus Coordinator II\nSmall Energy Collision Accelerator II") ?? throw TestData.NoData();
        Near(6.46, s.GetProperty("navigation").GetProperty("align_with_prop_s").GetDouble());
    }
}
