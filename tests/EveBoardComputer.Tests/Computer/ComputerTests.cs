using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Computer;

public class ComputerTests
{
    private static SdeLite Sde()
    {
        var sde = new SdeLite
        {
            Types =
            {
                [587] = new("Rifter", 25, true, 27289),
                [484] = new("125mm Gatling AutoCannon I", 55, true, 5),
                [178] = new("EMP S", 83, true, 0.0025),
                [2454] = new("Hobgoblin I", 100, true, 5),
                [2046] = new("Damage Control I", 60, true, 5),
                [5973] = new("5MN Microwarpdrive I", 46, true, 5),
                [31718] = new("Small Projectile Burst Aerator I", 777, true, 5),
            },
            Groups = { [100] = new("Combat Drone", 18), [25] = new("Frigate", 6) },
            Systems = { [30002813] = new("Tama", 0.3, 1, 1), [30000142] = new("Jita", 0.95, 1, 1), [30000001] = new("Old Man Star", 0.5, 1, 1) }
        };
        sde.Index();
        return sde;
    }

    [Fact]
    public void EftToFitting_UsesMetadataAndExplicitGaps()
    {
        const string eft = """
            [Rifter, Brawler]
            Damage Control I

            5MN Microwarpdrive I

            125mm Gatling AutoCannon I, EMP S
            [Empty High slot]
            125mm Gatling AutoCannon I, EMP S

            Small Projectile Burst Aerator I

            Hobgoblin I x2
            EMP S x400
            """;

        var dogma = new DogmaData
        {
            TypeEffects = { [2046] = [1], [5973] = [2], [484] = [3], [31718] = [4] },
            Effects = { [1] = new("loPower", 0, []), [2] = new("medPower", 0, []),
                [3] = new("hiPower", 0, []), [4] = new("rigSlot", 0, []) }
        };
        var (ship, name, items, unknown) = ActionTools.EftToFitting(eft, Sde(), dogma);

        Assert.Equal(587, ship);
        Assert.Equal("Brawler", name);
        Assert.Empty(unknown);
        Assert.Contains(items, i => i.TypeId == 2046 && i.Flag == "LoSlot0");
        Assert.Contains(items, i => i.TypeId == 5973 && i.Flag == "MedSlot0");
        Assert.Contains(items, i => i.TypeId == 484 && i.Flag == "HiSlot0");
        Assert.Contains(items, i => i.TypeId == 484 && i.Flag == "HiSlot2"); // empty slot skipped
        Assert.Contains(items, i => i.TypeId == 31718 && i.Flag == "RigSlot0");
        Assert.Contains(items, i => i.TypeId == 2454 && i.Flag == "DroneBay" && i.Quantity == 2);
        Assert.Equal(402, items.Single(i => i.TypeId == 178 && i.Flag == "Cargo").Quantity);
    }

    [Theory]
    [InlineData("1,234 km", 1234.0)]
    [InlineData("12 AU", 12 * 149_597_870.7)]
    [InlineData("500 m", 0.5)]
    [InlineData("0.5 AU", 0.5 * 149_597_870.7)]
    [InlineData("-", null)]
    public void DScanDistance_Parses(string text, double? km)
    {
        var v = DScanParser.ParseDistance(text);
        if (km is null) Assert.Null(v);
        else Assert.Equal(km.Value, v!.Value, 1);
    }

    [Fact]
    public void Intel_FindsSystemsIncludingMultiWordNames()
    {
        var sde = Sde();
        var found = EveBoardComputer.Computer.ChatIntelFeature.FindSystems(sde, "tama +5 reds on gate, old man star clr").ToList();

        Assert.Contains(30002813L, found);
        Assert.Contains(30000001L, found);
    }
}
