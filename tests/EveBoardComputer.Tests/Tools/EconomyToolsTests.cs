using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class EconomyToolsTests
{
    [Fact]
    public void TradingProfit_MatchesOnlyLotsPurchasedBeforeSales()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        EconomyTools.Transaction Tx(int day, bool buy, long quantity, double price)
            => new() { Date = start.AddDays(day), IsBuy = buy, Quantity = quantity, UnitPrice = price };

        var result = EconomyTools.MatchSales([Tx(4, true, 3, 50), Tx(3, false, 3, 100),
            Tx(1, false, 1, 100), Tx(2, true, 2, 50)]);

        Assert.Equal((2L, 2L, 100d), result);
        Assert.Equal((0L, 1L, 0d), EconomyTools.MatchSales([Tx(1, false, 1, 100), Tx(2, true, 1, 50)]));
    }
}
