using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tests.Services;

public sealed class ContractAppraiserTests
{
    private const long Confessor = 34317, ConfessorBlueprint = 34318, HeatSink = 2364, Plex = 44992;

    private static SdeLite Sde()
    {
        var sde = new SdeLite();
        sde.Groups[1] = new SdeGroup("Tactical Destroyer", 6);
        sde.Groups[2] = new SdeGroup("Heat Sink", 7);
        sde.Groups[3] = new SdeGroup("Tactical Destroyer Blueprint", 9);
        sde.Groups[4] = new SdeGroup("PLEX", 2100);
        sde.Types[Confessor] = new SdeType("Confessor", 1, true, 47000);
        sde.Types[ConfessorBlueprint] = new SdeType("Confessor Blueprint", 3, true, 0.01);
        sde.Types[HeatSink] = new SdeType("Heat Sink II", 2, true, 5);
        sde.Types[Plex] = new SdeType("PLEX", 4, true, 0.01);
        sde.Index();
        return sde;
    }

    private static readonly Dictionary<long, double> Sell = new() { [Confessor] = 60e6, [HeatSink] = 1e6, [Plex] = 5e6 };
    private static readonly Dictionary<long, double> Buy = new() { [Confessor] = 50e6, [HeatSink] = 0.8e6 };

    private static PublicContract Contract(double price, string? title = null) => new()
    {
        ContractId = 1, Type = "item_exchange", Price = price, Title = title, DateExpired = DateTime.UtcNow.AddDays(5)
    };

    private static ContractItem Item(long type, long qty = 1, bool included = true, bool copy = false)
        => new() { TypeId = type, Quantity = qty, IsIncluded = included, IsBlueprintCopy = copy, Runs = copy ? 10 : null };

    [Fact]
    public void FittedShip_IsValuedAsItsParts()
    {
        var a = ContractAppraiser.Appraise(Contract(50e6), [Item(Confessor), Item(HeatSink, 2)], Sde(), Sell, Buy);
        Assert.Equal(62e6, a.Value);
        Assert.Equal(12e6, a.Profit);
        Assert.Equal(19.4, a.DiscountPct);
        Assert.Equal(51.6e6, a.ResaleValue);
        Assert.Empty(a.Warnings);
    }

    [Fact]
    public void ItemsYouMustHandOver_CountAsPrice()
    {
        // "Free" Confessor that asks for 20 PLEX (100M) back: a bad deal, and said so
        var a = ContractAppraiser.Appraise(Contract(0), [Item(Confessor), Item(Plex, 20, included: false)], Sde(), Sell, Buy);
        Assert.True(a.DiscountPct < 0);
        Assert.Contains(a.Warnings, w => w.StartsWith("You must also hand over 20× PLEX"));
    }

    [Fact]
    public void BlueprintCopySoldAsTheShip_IsFlagged()
    {
        var a = ContractAppraiser.Appraise(Contract(30e6, "Confessor cheap!"), [Item(ConfessorBlueprint, copy: true)], Sde(), Sell, Buy);
        Assert.True(a.Unvalued);
        Assert.Contains(a.Warnings, w => w.Contains("only a blueprint copy"));
    }

    [Fact]
    public void TitleNamingSomethingNotInside_IsFlagged()
    {
        var a = ContractAppraiser.Appraise(Contract(30e6, "Confessor fitted"), [Item(HeatSink)], Sde(), Sell, Buy);
        Assert.Contains(a.Warnings, w => w.Contains("does not contain one"));
        var ok = ContractAppraiser.Appraise(Contract(30e6, "Confessor fitted"), [Item(Confessor)], Sde(), Sell, Buy);
        Assert.Empty(ok.Warnings);
    }

    [Fact]
    public void HandInWarningUsesInvariantIsk()
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            var a = ContractAppraiser.Appraise(Contract(0), [Item(Confessor), Item(Plex, 300, included: false)], Sde(), Sell, Buy);
            Assert.Equal("You must also hand over 300× PLEX (worth 1.5B).", Assert.Single(a.Warnings));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void PartiallyPricedBasketOmitsTotalsForEachMissingSide()
    {
        var sde = Sde();
        const long mutated = 900001;
        sde.Types[mutated] = new("Abyssal Heat Sink", 2, true, 5);
        var a = ContractAppraiser.Appraise(Contract(10e6), [Item(Confessor), Item(HeatSink), Item(mutated)], sde, Sell, Buy);
        Assert.True(a.Unvalued);
        Assert.Null(a.Value);
        Assert.Null(a.Profit);
        Assert.Null(a.DiscountPct);
        Assert.Null(a.ResaleValue);
        Assert.Null(a.Included[2].UnitValue);

        var sellOnly = ContractAppraiser.Appraise(Contract(1e6), [Item(Plex)], sde, Sell, Buy);
        Assert.Equal(5e6, sellOnly.Value);
        Assert.Null(sellOnly.ResaleValue);

        var buyOnly = ContractAppraiser.Appraise(Contract(1e6), [Item(HeatSink)], sde, new Dictionary<long, double>(), Buy);
        Assert.Null(buyOnly.Value);
        Assert.Equal(0.8e6, buyOnly.ResaleValue);
    }
}
