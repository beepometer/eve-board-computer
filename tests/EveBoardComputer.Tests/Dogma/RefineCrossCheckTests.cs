using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Dogma;

/// <summary>
/// Reference numbers from refine (DarkFenX's Rust engine, commit b46c01f) for what Pyfa was not
/// checked on: overheating, wormhole effects, boosters and Reactive Armor Hardener adaptation.
/// All skills V, no implants, same SDE build (3754864), computed 2026-11-29. Needs the SDE.
/// </summary>
public sealed class RefineCrossCheckTests
{
    private const string Confessor = "[Confessor, T]\nHeat Sink II\nHeat Sink II\nDamage Control II\n\n1MN Afterburner II\nSmall Cap Battery II\nCap Recharger II\n\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S\n\nSmall Energy Locus Coordinator II\nSmall Energy Collision Accelerator II";
    private const string Rifter = "[Rifter, T]\nGyrostabilizer II\nDamage Control II\nSmall Armor Repairer II\n\n1MN Afterburner II\nWarp Scrambler II\nStasis Webifier II\n\n200mm AutoCannon II, Republic Fleet EMP S\n200mm AutoCannon II, Republic Fleet EMP S\n200mm AutoCannon II, Republic Fleet EMP S\n\nSmall Projectile Burst Aerator II\nSmall Projectile Collision Accelerator I\nSmall EM Armor Reinforcer I";
    private const string OmenRah = "[Omen, T]\nMedium Armor Repairer II\nReactive Armor Hardener\nHeat Sink II\nMultispectrum Energized Membrane II\nDamage Control II\n\n10MN Afterburner II\nCap Recharger II\nCap Recharger II\n\nFocused Medium Pulse Laser II, Imperial Navy Multifrequency M\nFocused Medium Pulse Laser II, Imperial Navy Multifrequency M\nFocused Medium Pulse Laser II, Imperial Navy Multifrequency M\nFocused Medium Pulse Laser II, Imperial Navy Multifrequency M\nFocused Medium Pulse Laser II, Imperial Navy Multifrequency M\n\nMedium Energy Collision Accelerator II\nMedium Auxiliary Nano Pump I\nMedium Capacitor Control Circuit I";

    private static readonly Lazy<(SdeLite Sde, DogmaData Dogma)?> Data = new(() =>
    {
        if (!File.Exists(TestData.SdeZip)) return null;
        var sde = SdeService.BuildFromZip(TestData.SdeZip, CancellationToken.None);
        sde.Index();
        return (sde, ClientEffects.Patch(DogmaData.Build(TestData.SdeZip, sde, CancellationToken.None)));
    });

    private static JsonElement? Stats(string eft, string? mode = null, bool overheat = false, string? environment = null,
        string[]? boosters = null, double[]? profile = null)
    {
        if (Data.Value is not { } d) return null;
        var fit = FitParser.Parse(eft, d.Sde, d.Dogma);
        var e = new FitEngine(d.Dogma, d.Sde, fit.ShipTypeId);
        if (mode is not null)
            e.SetMode(d.Sde.Types.First(kv => kv.Value.GroupId == 1306 && kv.Value.Name == $"{d.Sde.Types[fit.ShipTypeId].Name} {mode} Mode").Key);
        foreach (var m in fit.Modules)
            e.AddModule(m.TypeId, m.Flag, overheat && m.State == ModuleState.Active ? ModuleState.Overload : m.State, m.ChargeTypeId);
        if (environment is not null) e.AddSystemEffect(FitParser.ResolveEnvironment(environment, d.Sde));
        foreach (var b in boosters ?? []) e.AddBooster(d.Sde.TypeByName[b]);
        foreach (var s in d.Sde.Skills.Keys.Where(s => d.Sde.Types[s].Published)) e.AddSkill(s, 5);
        e.Wire();
        e.AdaptReactiveHardeners(profile ?? [1, 1, 1, 1]);
        return JsonSerializer.SerializeToElement(FitStats.Compute(e, profile));
    }

    private static void Near(double expected, double actual, double tolerance = 0.01)
        => Assert.InRange(actual, expected * (1 - tolerance), expected * (1 + tolerance));

    private static double ArmorResist(JsonElement s, string type)
        => s.GetProperty("tank").GetProperty("layers")[1].GetProperty("resists_pct").GetProperty(type).GetDouble();

    [SdeFact]
    public void Overheat_AddsTheHeatBonuses()
    {
        var s = Stats(Confessor, mode: "Defense", overheat: true) ?? throw TestData.NoData();
        Near(549.5, s.GetProperty("damage").GetProperty("dps").GetDouble());
        Near(828.4, s.GetProperty("navigation").GetProperty("velocity_with_prop").GetDouble());
    }

    [SdeFact]
    public void WolfRayet_DoublesSmallWeaponsAndCapsResistsAtZero()
    {
        var s = Stats(Confessor, mode: "Defense", environment: "Wolf-Rayet C4") ?? throw TestData.NoData();
        Near(1084.2, s.GetProperty("damage").GetProperty("dps").GetDouble());
        Near(1720, s.GetProperty("tank").GetProperty("layers")[1].GetProperty("hp").GetDouble());
        // -36% shield resists on a hull with 0% EM: the game stops at 0%, never negative
        Assert.Equal(0, s.GetProperty("tank").GetProperty("layers")[0].GetProperty("resists_pct").GetProperty("em").GetDouble());
    }

    [SdeFact]
    public void Pulsar_And_Magnetar()
    {
        if (Stats(Rifter, environment: "Pulsar C2") is { } p)
        {
            Near(810, p.GetProperty("tank").GetProperty("layers")[0].GetProperty("hp").GetDouble());
            Near(50.4, p.GetProperty("navigation").GetProperty("signature_m").GetDouble(), 0.02);
        }
        if (Stats(OmenRah.Replace("Reactive Armor Hardener", "Heat Sink II"), environment: "Magnetar C3") is { } m)
            Near(571.6, m.GetProperty("damage").GetProperty("dps").GetDouble());
    }

    [SdeFact]
    public void Boosters_ApplyMainEffectOnly()
    {
        var s = Stats(Rifter, boosters: ["Synth Drop Booster", "Standard Exile Booster"]) ?? throw TestData.NoData();
        Near(3001, s.GetProperty("tank").GetProperty("ehp").GetDouble());
        Near(562, s.GetProperty("tank").GetProperty("layers")[1].GetProperty("hp").GetDouble()); // no armor HP penalty
    }

    [SdeFact]
    public void ReactiveHardener_AdaptsToTheEnemy()
    {
        if (Stats(OmenRah, profile: [0, 0.4, 0.6, 0]) is { } g)
        {
            Near(70.3, ArmorResist(g, "thermal"), 0.005);
            Near(65.8, ArmorResist(g, "kinetic"), 0.005);
            Near(13741, g.GetProperty("tank").GetProperty("ehp").GetDouble());
        }
        if (Stats(OmenRah, profile: [0.5, 0.5, 0, 0]) is { } b)
        {
            Near(77.2, ArmorResist(b, "em"), 0.005);
            Near(14664, b.GetProperty("tank").GetProperty("ehp").GetDouble());
        }
    }

    [Fact]
    public void ReactiveHardener_ShiftStep_MatchesTheGame()
    {
        // Thermal/kinetic damage: EM and explosive each give 6%, split between thermal and kinetic
        var next = FitEngine.NextResonances([0.85, 0.85, 0.85, 0.85], [0, 0.4, 0.6, 0], 0.06);
        Assert.Equal([0.91, 0.79, 0.79, 0.91], next.Select(v => Math.Round(v, 4)));
        // A resonance at 1.0 has nothing left to give
        next = FitEngine.NextResonances([1.0, 0.7, 0.7, 1.0], [0, 0.4, 0.6, 0], 0.06);
        Assert.Equal([1.0, 0.7, 0.7, 1.0], next.Select(v => Math.Round(v, 4)));
    }

    [SdeFact]
    public void Environment_AcceptsTheUsualWaysOfSayingIt()
    {
        var d = Data.Value ?? throw TestData.NoData();
        var c4 = d.Sde.TypeByName["Class 4 Wolf Rayet Effects"];
        Assert.Equal(c4, FitParser.ResolveEnvironment("Wolf-Rayet C4", d.Sde));
        Assert.Equal(c4, FitParser.ResolveEnvironment("c4 wolf rayet", d.Sde));
        Assert.Equal(c4, FitParser.ResolveEnvironment("Class 4 Wolf Rayet Effects", d.Sde));
        Assert.Throws<ArgumentException>(() => FitParser.ResolveEnvironment("Pulsar", d.Sde));
    }
}
