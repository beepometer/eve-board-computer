using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tests.Services;

public sealed class TradingOrderServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly StoredCharacter Pilot = new(1, "Trader", "", [], Now);

    [Theory]
    [InlineData(1_000_000, false, 999_900)]
    [InlineData(999_900, true, 1_000_000)]
    [InlineData(1_000_000, true, 1_001_000)]
    [InlineData(100, false, 99.99)]
    [InlineData(99.99, true, 100)]
    [InlineData(100.03, false, 100)]
    [InlineData(100.03, true, 100.1)]
    [InlineData(0.01, true, 0.02)]
    public void NextPrice_RespectsTickBands(double rival, bool buy, double expected)
        => Assert.Equal((decimal)expected, TradingOrderService.NextPrice((decimal)rival, buy));

    [Fact]
    public void Compare_OnlyCountsEligibleRivalsAndPreservesTies()
    {
        var order = Sell();
        var own = new HashSet<long> { order.OrderId, 2 };
        var atStation = new List<MarketOrder>
        {
            Listing(order.OrderId, order.Price),
            Listing(2, 80), // linked alt
            Listing(3, 10, order.LocationId + 1),
            Listing(4, 99, buy: true),
            Listing(5, 100),
            Listing(6, 10)
        };
        atStation[^1].Issued = Now.AddDays(-2).UtcDateTime; // expired
        var book = new MarketService.OrderBook(atStation, 1, false, Now, Now.AddMinutes(5));

        var tied = TradingOrderService.Compare(Pilot, order, book, own, Now);
        Assert.Equal(TradingOrderStatus.Tied, tied.Status);
        Assert.Equal(100m, tied.RivalPrice);
        Assert.Equal(TradingVerdict.Wait, tied.Suggest(Now).Verdict);
        Assert.Equal(0, tied.UnitsAhead);
        Assert.Equal(TradingBookCoverage.Stale, tied.At(Now.AddMinutes(5)).Coverage);
        Assert.Null(tied.At(Now.AddMinutes(5)).RivalPrice);

        atStation.RemoveAt(4);
        var only = TradingOrderService.Compare(Pilot, order, book, own, Now);
        Assert.Equal(TradingOrderStatus.OnlyOrder, only.Status);
        Assert.Null(only.RivalPrice);

        atStation[0] = Listing(order.OrderId, 101);
        var outOfSync = TradingOrderService.Compare(Pilot, order, book, own, Now);
        Assert.Equal(TradingBookCoverage.Partial, outOfSync.Coverage);
        Assert.Equal(TradingOrderStatus.Unknown, outOfSync.Status);
    }

    [Fact]
    public void Compare_LeavesRangedBuysAndStructuresUnchecked()
    {
        var order = Sell();
        order.IsBuyOrder = true;
        order.Range = "region";
        var book = new MarketService.OrderBook([], 1, false, Now, Now.AddMinutes(5));
        var own = new HashSet<long> { order.OrderId };
        Assert.Equal(TradingBookCoverage.Unchecked, TradingOrderService.Compare(Pilot, order, book, own, Now).Coverage);

        order.IsBuyOrder = false;
        order.LocationId = SearchService.FirstPlayerItemId;
        Assert.Equal(TradingBookCoverage.Unchecked, TradingOrderService.Compare(Pilot, order, book, own, Now).Coverage);
    }

    [Fact]
    public void NpcFees_UseUnmodifiedStandingsAndActiveSkills()
    {
        var skills = new CharSkills
        {
            Skills =
            [
                new() { SkillId = 16622, ActiveLevel = 2, TrainedLevel = 5 },
                new() { SkillId = 3446, ActiveLevel = 3, TrainedLevel = 5 },
                new() { SkillId = 16597, ActiveLevel = 4, TrainedLevel = 5 }
            ]
        };
        var rates = TradingFeeService.NpcRates(skills, 8, 6);
        Assert.Equal(new TradingFees(0.0174m, 0.74m, 0.0585m), rates);
        Assert.Equal(135.72m + 174m, rates.RelistFee(20_000m, 30_000m));
    }

    [Fact]
    public void Suggest_UsesRemainingValueAndGatesOnMarginAndCoverage()
    {
        var order = Sell();
        var book = new MarketService.OrderBook([Listing(1, 100), Listing(2, 90)], 1, false, Now, Now.AddMinutes(5));
        var fees = new TradingFees(0.03m, 0.5m, 0.075m);
        var row = TradingOrderService.Compare(Pilot, order, book, new HashSet<long> { 1 }, Now) with { Fees = fees, RecentFills = new(70) };
        Assert.Equal(100, row.UnitsAhead);
        Assert.Equal(new TradingSuggestion(TradingVerdict.Hold, RelistFee: 134.985m), row.Suggest(Now));
        var profitable = row with { SellBasis = 7_000m };
        Assert.Equal(new TradingSuggestion(TradingVerdict.Reprice, 89.99m, 134.985m, 1189.09m, 2250m), profitable.Suggest(Now));
        Assert.Equal(TradingVerdict.Wait, (profitable with { RecentFills = new(1400) }).Suggest(Now).Verdict);
        Assert.Equal(TradingVerdict.Hold, (profitable with { RecentFills = null }).Suggest(Now).Verdict);
        Assert.Equal(TradingVerdict.Hold, (row with { SellBasis = 9_000m }).Suggest(Now).Verdict);
        Assert.Equal(new TradingSuggestion(TradingVerdict.Hold), profitable.Suggest(Now.AddMinutes(5)));

        var partial = row with { Coverage = TradingBookCoverage.Partial, SellBasis = 7_000m };
        Assert.Equal(new TradingSuggestion(TradingVerdict.Hold), partial.Suggest(Now));

        var buy = row with { Buy = true, Status = TradingOrderStatus.Outbid, Price = 85m };
        Assert.Null(buy.Suggest(Now).Price);
        Assert.Equal(new TradingSuggestion(TradingVerdict.Reprice, 90.01m, 150.045m, 1023.955m, 1675m), buy.Suggest(Now, 110m));
        Assert.Equal(TradingVerdict.Hold, buy.Suggest(Now, 90m).Verdict);
    }

    [Fact]
    public void Compare_AccountsForOffStationBuyRangesOrLeavesOrderUnchecked()
    {
        var order = Sell();
        order.IsBuyOrder = true;
        var own = Listing(order.OrderId, order.Price, buy: true);
        own.SystemId = 30000142;
        var rival = Listing(2, 101, order.LocationId + 1, buy: true);
        rival.SystemId = own.SystemId;
        rival.Range = "solarsystem";
        var book = new MarketService.OrderBook([own, rival], 1, false, Now, Now.AddMinutes(5));
        var ids = new HashSet<long> { order.OrderId };
        Assert.Equal(100, TradingOrderService.Compare(Pilot, order, book, ids, Now).UnitsAhead);
        rival.SystemId++;
        Assert.Equal(0, TradingOrderService.Compare(Pilot, order, book, ids, Now).UnitsAhead);
        rival.Range = "5";
        var uncheckedRow = TradingOrderService.Compare(Pilot, order, book, ids, Now);
        Assert.Equal(TradingBookCoverage.Unchecked, uncheckedRow.Coverage);
        Assert.Null(uncheckedRow.UnitsAhead);
    }

    [Fact]
    public void Sort_PrioritizesRemainingExposureThenExpiry()
    {
        var row = TradingOrderService.Compare(Pilot, Sell(), null, new HashSet<long>(), Now);
        var high = row with { OrderId = 4, Status = TradingOrderStatus.Undercut, Remaining = 500, ExpiresAt = Now.AddDays(10) };
        var low = row with { OrderId = 5, Status = TradingOrderStatus.Outbid, Remaining = 25, ExpiresAt = Now.AddHours(1) };
        var imminent = row with { OrderId = 6, Status = TradingOrderStatus.Best, ExpiresAt = Now.AddHours(4) };
        var quiet = row with { OrderId = 7, Status = TradingOrderStatus.Best, ExpiresAt = Now.AddDays(2) };
        Assert.Equal([4L, 5L, 6L, 7L], TradingOrderService.Sort([quiet, imminent, low, high], Now).Select(o => o.OrderId));
        Assert.False(TradingOrderService.NeedsReview(quiet, Now));
        Assert.True(TradingOrderService.NeedsReview(imminent, Now));
    }

    private static CharOrder Sell() => new()
    {
        OrderId = 1, TypeId = 34, LocationId = 60003760, Price = 100, VolumeRemain = 100, Range = "station",
        Issued = Now.UtcDateTime, Duration = 1
    };

    private static MarketOrder Listing(long id, double price, long station = 60003760, bool buy = false) => new()
    {
        OrderId = id, LocationId = station, Price = price, IsBuyOrder = buy,
        VolumeRemain = 100, Issued = Now.UtcDateTime, Duration = 1
    };
}
