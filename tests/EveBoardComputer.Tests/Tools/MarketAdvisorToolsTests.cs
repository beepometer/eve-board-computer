using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class MarketAdvisorToolsTests
{
    [Theory]
    [InlineData("Tritanium, Pyerite x1000", "Tritanium", "Pyerite", 1000)]
    [InlineData("Tritanium, 1,000x Pyerite", "Tritanium", "Pyerite", 1000)]
    [InlineData("Tritanium, Pyerite x1,000", "Tritanium", "Pyerite", 1000)]
    [InlineData("Tritanium, Research Notes, Vol. I x2", "Tritanium", "Research Notes, Vol. I", 2)]
    public void ParseItems_HandlesListsQuantitiesAndExactNames(string input, string first, string second, long quantity)
    {
        var sde = new SdeLite
        {
            Types = { [34] = new("Tritanium", 1, true, 1), [35] = new("Pyerite", 1, true, 1),
                [123] = new("Research Notes, Vol. I", 1, true, 1) }
        };
        sde.Index();

        var (items, unknown, _) = MarketAdvisorTools.ParseItems(input, sde);
        Assert.Empty(unknown);
        Assert.Collection(items, item => { Assert.Equal(first, item.Name); Assert.Equal(1, item.Quantity); },
            item => { Assert.Equal(second, item.Name); Assert.Equal(quantity, item.Quantity); });
    }
}
