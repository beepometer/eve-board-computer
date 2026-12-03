using System.Runtime.CompilerServices;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Tools;

/// <summary>
/// Golden files: the exact JSON a few tools return today, against the real SDE. Refactoring the
/// services behind the tools must not change a byte of it. When the output changes on purpose
/// (or the SDE build changes the numbers), rerun with EVEBC_UPDATE_GOLDEN=1 to rewrite the files
/// and review the diff.
/// </summary>
public sealed class GoldenOutputTests
{
    private const string Punisher = "[Punisher, Golden armor]\nSmall Armor Repairer II\nEnergized Adaptive Nano Membrane II\nDamage Control II\nHeat Sink II\n\n1MN Afterburner II\nWarp Scrambler II\n\nSmall Focused Pulse Laser II, Scorch S\nSmall Focused Pulse Laser II, Scorch S\nSmall Focused Pulse Laser II, Scorch S\n\nSmall Auxiliary Nano Pump I\nSmall Auxiliary Nano Pump I";
    private const string Drake = "[Drake, Golden shield]\nBallistic Control System II\nBallistic Control System II\nDamage Control II\n\n50MN Microwarpdrive II\nLarge Shield Extender II\nLarge Shield Extender II\nMultispectrum Shield Hardener II\nMedium Shield Booster II\n\nHeavy Missile Launcher II, Scourge Heavy Missile\nHeavy Missile Launcher II, Scourge Heavy Missile\nHeavy Missile Launcher II, Scourge Heavy Missile\nHeavy Missile Launcher II, Scourge Heavy Missile\nHeavy Missile Launcher II, Scourge Heavy Missile\n\nMedium Core Defense Field Extender I\nMedium Core Defense Field Extender I\nMedium Core Defense Field Extender I\n\nHobgoblin II x5";
    private const string Confessor = "[Confessor, Golden T3D]\nSmall Armor Repairer II\nDamage Control II\nHeat Sink II\nHeat Sink II\n\n1MN Afterburner II\nSmall Cap Battery II\n\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S\nSmall Focused Pulse Laser II, Conflagration S";
    private const string Vexor = "[Vexor, Golden RAH]\nMedium Armor Repairer II\nReactive Armor Hardener\nDrone Damage Amplifier II\nDamage Control II\nBogus Module That Does Not Exist\n\n10MN Microwarpdrive II\nCap Recharger II\nStasis Webifier II /offline\n\nDrone Link Augmentor I\n\nMedium Auxiliary Nano Pump I\nMedium Capacitor Control Circuit I\n\nHammerhead II x5\nHobgoblin II x5\nNanite Repair Paste x50";

    private static readonly Lazy<(SdeService Sde, DogmaService Dogma)> Services = new(() =>
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) }, NullLogger<SdeService>.Instance);
        return (sde, new DogmaService(sde, NullLogger<DogmaService>.Instance));
    });

    // "all5" needs no login: the character data service is never asked
    private static Task<string> Fit(string fit, string? enemy = null, string? compareWith = null, string? tacticalMode = null,
        bool overheat = false, string? environment = null, string? boosters = null)
        => FitTools.FitStatsTool(Services.Value.Dogma, Services.Value.Sde, null!, fit, "all5", enemy, compareWith, tacticalMode,
            overheat: overheat, environment: environment, boosters: boosters, ct: CancellationToken.None);

    [SdeFact]
    public async Task FitStats_ArmorFrigate() => Golden("fit-punisher", await Fit(Punisher));

    [SdeFact]
    public async Task FitStats_ShieldMissilesDronesMwd() => Golden("fit-drake", await Fit(Drake));

    [SdeFact]
    public async Task FitStats_TacticalDestroyerModes() => Golden("fit-confessor", await Fit(Confessor, tacticalMode: "sharpshooter"));

    [SdeFact]
    public async Task FitStats_ReactiveHardenerAgainstAFaction_WithUnknownAndOffline() => Golden("fit-vexor-guristas", await Fit(Vexor, enemy: "Guristas"));

    [SdeFact]
    public async Task FitStats_CompareWithProfileWeights() => Golden("fit-compare", await Fit(Punisher, enemy: "0,0.4,0.6,0", compareWith: Confessor));

    [SdeFact]
    public async Task FitStats_OverheatEnvironmentBoosters()
        => Golden("fit-heat-env", await Fit(Punisher, overheat: true, environment: "Wolf-Rayet C4", boosters: "Standard Exile Booster"));

    [SdeFact]
    public async Task FitStats_SingleAndComparisonDescribeAppliedEffects()
    {
        using var single = JsonDocument.Parse(await Fit(Vexor, enemy: "Guristas", overheat: true, boosters: "Standard Exile Booster"));
        using var comparison = JsonDocument.Parse(await Fit(Vexor, enemy: "Guristas", compareWith: Punisher,
            overheat: true, boosters: "Standard Exile Booster"));
        var a = comparison.RootElement.GetProperty("a").GetProperty("options");
        var b = comparison.RootElement.GetProperty("b").GetProperty("options");
        Assert.Equal(a.GetRawText(), single.RootElement.GetProperty("fit").GetProperty("options").GetRawText());
        Assert.True(a.GetProperty("overheat").GetBoolean());
        Assert.True(a.GetProperty("reactive_hardener_adaptation").GetBoolean());
        Assert.False(b.GetProperty("reactive_hardener_adaptation").GetBoolean());
        Assert.Equal("Standard Exile Booster", a.GetProperty("boosters")[0].GetString());
        Assert.False(a.GetProperty("booster_side_effects").GetBoolean());
        var limitations = single.RootElement.GetProperty("limitations").GetString();
        Assert.Equal(limitations, comparison.RootElement.GetProperty("limitations").GetString());
        Assert.Contains("Heat damage", limitations);
    }

    [SdeFact]
    public async Task FitStats_Issue223SimulatesBothRenamedLowsAndWarnsAboutRealMisses()
    {
        const string legacy = "[Omen, Issue 223]\nMedium Armor Repairer II\nEnergized Adaptive Nano Membrane II\nAdaptive Nano Plating II\nHeat Sink II\nDamage Control II";
        const string current = "[Omen, Issue 223]\nMedium Armor Repairer II\nMultispectrum Energized Membrane II\nMultispectrum Coating II\nHeat Sink II\nDamage Control II";
        using var result = JsonDocument.Parse(await Fit(legacy, compareWith: current + "\nHeat Sink"));
        var root = result.RootElement;
        var a = root.GetProperty("a");
        var b = root.GetProperty("b");
        Assert.Equal(a.GetProperty("stats").GetRawText(), b.GetProperty("stats").GetRawText());
        Assert.Equal("1 not recognised; stats exclude them", root.GetProperty("warning").GetString());
        Assert.Equal("Heat Sink", root.GetProperty("unknown")[0].GetString());
        Assert.Equal(2, a.GetProperty("resolutions").GetArrayLength());
    }

    [SdeFact]
    public async Task FitStats_CapStable()
        => Golden("fit-rifter-stable", await Fit("[Rifter, Stable]\nGyrostabilizer II\nDamage Control II\n\nSmall Shield Extender II\n\n200mm AutoCannon II, Republic Fleet EMP S\n200mm AutoCannon II, Republic Fleet EMP S"));

    [SdeFact]
    public async Task FitStats_Errors()
    {
        Golden("fit-error-header", await Fit("Small Armor Repairer II"));
        Golden("fit-error-mode", await Fit(Confessor, tacticalMode: "warp"));
        Golden("fit-error-enemy", await Fit(Punisher, enemy: "Nobody Faction"));
    }

    private const string Scan = "17715\tGila\tGila\t1,234 km\n22456\tBob's Sabre\tSabre\t2.1 AU\n30028\tScanner Probe\tCombat Scanner Probe\t5.3 AU\n29984\tTengu\tTengu\t-\n602\tKestrel\tKestrel\t800 m\n999999999\tSomething\tNot A Real Type\t1 AU\n12200\tLarge Mobile Warp Disruptor\tMobile Large Warp Disruptor I\t12 km";
    private const string CapitalScan = "19722\tNaglfar\tNaglfar\t3.4 AU\n23911\tThanatos\tThanatos\t3.4 AU\n587\tRifter\tRifter\t15 km";

    [SdeFact]
    public async Task DScan_ShipsThreatsStructuresAndUnknowns() => Golden("dscan-mixed", await IntelTools.DScan(Services.Value.Sde, Scan, CancellationToken.None));

    [SdeFact]
    public async Task DScan_Capitals() => Golden("dscan-capitals", await IntelTools.DScan(Services.Value.Sde, CapitalScan, CancellationToken.None));

    [SdeFact]
    public async Task DScan_NoShipsAndUnreadable()
    {
        Golden("dscan-noships", await IntelTools.DScan(Services.Value.Sde, "14\tMoon\tMoon\t2 AU", CancellationToken.None));
        Golden("dscan-error", await IntelTools.DScan(Services.Value.Sde, "nothing here", CancellationToken.None));
    }

    private static void Golden(string name, string actual, [CallerFilePath] string source = "")
    {
        var file = Path.Combine(Path.GetDirectoryName(source)!, "Golden", name + ".txt");
        if (Environment.GetEnvironmentVariable("EVEBC_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, actual);
            return;
        }
        Assert.True(File.Exists(file), $"No golden file {file}: run once with EVEBC_UPDATE_GOLDEN=1.");
        Assert.Equal(File.ReadAllText(file), actual);
    }
}
