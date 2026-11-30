using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Services;

public sealed class FitAliasTests
{
    private static SdeLite StaticData() => new()
    {
        Types =
        {
            [587] = new("Rifter", 25, true, 1),
            [17841] = new("Federation Navy Comet", 25, true, 1),
            [11269] = new("Multispectrum Energized Membrane II", 98, true, 1),
            [1306] = new("Multispectrum Coating II", 98, true, 1),
            [2364] = new("Heat Sink II", 98, true, 1),
            [2363] = new("Heat Sink I", 98, true, 1),
            [2456] = new("Hobgoblin II", 100, true, 1),
            [178] = new("EMP S", 83, true, 1),
            [484] = new("125mm Gatling AutoCannon I", 98, true, 1),
            [19814] = new("Phased Scoped Target Painter", 98, true, 1),
            [200_001] = new("Example-X", 98, true, 1),
            [200_002] = new("Example X", 98, true, 1),
        },
        Groups =
        {
            [25] = new("Frigate", 6),
            [98] = new("Module", 7),
            [100] = new("Drone", 18),
            [83] = new("Projectile Ammo", 8),
        },
    };

    [Fact]
    public void ThreeFitReadersUseTheSameAliasesAndUnknownNames()
    {
        var sde = StaticData();
        var dogma = new DogmaData
        {
            TypeEffects = { [11269] = [1], [1306] = [1], [484] = [2] },
            Effects = { [1] = new("loPower", 0, []), [2] = new("hiPower", 0, []) },
        };
        const string eft = """
            [cOmEt, Fit with legacy names]
            Energized Adaptive Nano Membrane II
            Adaptive Nano Plating II
            Example–X
            Heat Sink

            2x 125 MM Gatling Auto-Cannon I (EMP S) /OFFLINE
            125mm Gatling AutoCannon I, Imaginary Charge
            Unlisted Turret, Another Imaginary Charge

            hobgoblin ii ×2
            """;

        var simulation = FitParser.Parse(eft, sde, dogma);
        var fitting = ActionTools.EftToFitting(eft, sde, dogma);
        var appraisal = MarketAdvisorTools.ParseItems(eft, sde);
        Assert.Equal(17841L, simulation.ShipTypeId);
        Assert.Equal(17841L, fitting.ShipId);
        Assert.Equal("Federation Navy Comet", appraisal.ShipName);
        Assert.Equal(simulation.Unknown, fitting.Unknown);
        Assert.Equal(simulation.Unknown, appraisal.Unknown);
        Assert.Equal(5, simulation.Unknown.Count);
        Assert.Contains("Heat Sink", simulation.Unknown);
        Assert.Contains("Example–X", simulation.Unknown);
        Assert.Contains("Another Imaginary Charge", simulation.Unknown);
        Assert.Equal([11269L, 1306L, 484L, 484L, 484L], simulation.Modules.Select(m => m.TypeId));
        Assert.All(simulation.Modules.Skip(2).Take(2), m =>
        {
            Assert.Equal(178L, m.ChargeTypeId);
            Assert.Equal(ModuleState.Offline, m.State);
        });
        Assert.Equal(2, fitting.Items.Single(i => i.TypeId == 178).Quantity);
        Assert.Equal(2, appraisal.Lines.Single(i => i.LoadedCharge).Quantity);
        Assert.Equal(2, Assert.Single(simulation.Drones).Quantity);
        Assert.Equal(simulation.Resolutions, fitting.Resolutions);
        Assert.Equal(simulation.Resolutions, appraisal.Resolutions);
        Assert.Equal(["renamed to Multispectrum Energized Membrane II", "renamed to Multispectrum Coating II"],
            simulation.Resolutions.Select(r => r.Note));
    }

    [Fact]
    public void DocumentedTiericideConversionUsesItsReplacementType()
    {
        var fit = FitParser.Parse("[Rifter, Conversion]\nPartial Weapon Navigation", StaticData());
        Assert.Empty(fit.Unknown);
        Assert.Equal(19814L, Assert.Single(fit.Modules).TypeId);
        Assert.Equal("converted to Phased Scoped Target Painter", Assert.Single(fit.Resolutions).Note);
    }

    [SdeFact]
    public void PyfaAndKillboardMutationsKeepTheBaseTypeAndFlag()
    {
        var sde = SdeService.BuildFromZip(TestData.SdeZip, CancellationToken.None);
        const string eft = """
            [Rifter, Mutations]
            Abyssal Heat Sink
            Heat Sink II [1]
            Damage Control II (Abyssal)
            Large Abyssal Armor Plates
            Abyssal 1MN Afterburner
            Mining Laser (Abyssal)

            Hobgoblin II x2 [2]


            [1] Heat Sink II
              Gravid Heat Sink Mutaplasmid
              Damage Modifier: 1.2

            [2] Hobgoblin II
              Drone Mutaplasmid
            """;
        var fit = FitParser.Parse(eft, sde);
        Assert.Empty(fit.Unknown);
        Assert.Equal(["Heat Sink I", "Heat Sink II", "Damage Control II", "1600mm Steel Plates I", "1MN Afterburner I", "Miner I"],
            fit.Modules.Select(m => sde.Types[m.TypeId].Name));
        Assert.Equal(2, Assert.Single(fit.Drones).Quantity);
        Assert.Equal(7, fit.Resolutions.Count);
        Assert.All(fit.Resolutions, r => Assert.True(r.Mutated));
        Assert.Contains("source variant is unspecified", fit.Resolutions[0].Note);
    }
}
