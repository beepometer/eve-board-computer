using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlightAltBlocksRivalVerdictOnlyWhenEnrolled(bool enrolled)
    {
        using var fixture = new TradingFixture();
        fixture.Store.Upsert(new(2, "Demo Scout", "refresh-alt", SsoOptions.DefaultScopes.ToList(), Now));
        if (enrolled) fixture.Settings.Update(c => c.TradingAlts.Add(2));
        var issued = DateTime.UtcNow.AddHours(-1);
        var order = Sell();
        order.Issued = issued;
        order.RegionId = 10000002;
        fixture.Esi.QueueJsonResponse(new[] { order });
        var listings = new[] { Listing(1, 100), Listing(2, 90) };
        foreach (var listing in listings) listing.Issued = issued;
        fixture.Esi.QueueJsonResponse(listings);

        var review = await fixture.Service.ReviewAsync([fixture.Pilot], default, includePricing: false);

        var row = Assert.Single(review.Orders);
        Assert.Equal(TradingBookCoverage.Complete, row.Coverage);
        Assert.Equal(!enrolled, row.OwnershipComplete);
        Assert.Equal(enrolled ? TradingOrderStatus.Unknown : TradingOrderStatus.Undercut, row.Status);
        Assert.Equal(enrolled ? null : 90m, row.RivalPrice);
        Assert.Equal(enrolled ? 90m : null, row.PublicPrice);
        Assert.Equal(enrolled ? null : 100L, row.UnitsAhead);
        Assert.Equal(TradingVerdict.Unchecked, row.Suggest(DateTimeOffset.UtcNow).Verdict);
        Assert.DoesNotContain(fixture.Esi.Requests, r => r.RequestUri!.AbsolutePath.Contains("/characters/2/"));
    }

    [Fact]
    public async Task BriefingUsesConfirmedRivalsAndDisclosesUncheckedOrders()
    {
        using var fixture = new TradingFixture();
        var now = DateTimeOffset.UtcNow;
        var own = Sell();
        own.Issued = now.UtcDateTime.AddMinutes(-5);
        own.RegionId = 10000002;
        var second = Sell();
        second.OrderId = 2;
        second.Price = 99;
        second.RegionId = own.RegionId;
        second.Issued = own.Issued;
        var uncheckedOrder = Sell();
        uncheckedOrder.OrderId = 3;
        uncheckedOrder.Issued = own.Issued;
        uncheckedOrder.LocationId = SearchService.FirstPlayerItemId;
        var listings = new[] { Listing(1, 100), Listing(2, 99) };
        foreach (var listing in listings) listing.Issued = own.Issued;
        fixture.Esi.QueueJsonResponse(new[] { own, second, uncheckedOrder }).QueueJsonResponse(listings)
            .Queue404(); // structure name
        var review = await fixture.Service.ReviewAsync([fixture.Pilot], default, includePricing: false);

        var market = AdvisorTools.BriefingMarket.From(review, now);
        Assert.Equal(new AdvisorTools.BriefingMarket(3, 2, 2, 0), market);
        Assert.Null(fixture.History.ReadRestingOrders(fixture.Pilot.CharacterId));
    }

    [Fact]
    public async Task ReviewDoesNotUseImmediateWalletPurchasesForARestingBuy()
    {
        using var fixture = new TradingFixture();
        var now = DateTime.UtcNow;
        var order = Sell();
        order.Issued = now.AddHours(-1);
        order.Duration = 2;
        order.RegionId = 10000002;
        order.IsBuyOrder = true;
        order.VolumeTotal = 100;
        fixture.History.Wallet(fixture.Pilot.CharacterId).Merge(
            [new() { Id = 1, JournalRefId = 2, TypeId = 34, LocationId = order.LocationId, Date = now.AddDays(-1),
                IsPersonal = true, IsBuy = true, Quantity = 7_000, UnitPrice = 100 }], new(now.AddDays(-8), now), [], null);
        fixture.Esi.QueueJsonResponse(new[] { order });
        var listings = new[] { Listing(1, 100, buy: true), Listing(2, 105, buy: true) };
        foreach (var listing in listings) listing.Issued = order.Issued;
        fixture.Esi.QueueJsonResponse(listings).Queue404(); // no fee data

        var review = await fixture.Service.ReviewAsync([fixture.Pilot], default);

        var row = Assert.Single(review.Orders);
        Assert.Equal(TradingOrderStatus.Outbid, row.Status);
        Assert.Null(row.RecentFills);
        Assert.Equal(TradingVerdict.Hold, (row with { Fees = new(0.03m, 0.5m, 0.075m) }).Suggest(now, 200m).Verdict);
    }

    [Fact]
    public async Task PublishedSalesLedgerLoadsInMcpAndDesktopSummary()
    {
        using var fixture = new TradingFixture();
        var now = DateTime.UtcNow;
        var today = now.Date;
        var trades = Enumerable.Range(1, 24).Select(i => new WalletTransaction
        {
            Id = i, JournalRefId = 200 + i, IsPersonal = true, TypeId = 34, Quantity = 2,
            Date = i == 1 ? today.AddHours(-1) : today, UnitPrice = 20, LocationId = 60003760
        }).ToArray();
        var journal = trades.Select(sale => new WalletJournalEntry
        {
            Id = sale.JournalRefId, Date = sale.Date.UtcDateTime, RefType = "market_transaction", Amount = 40
        }).Concat(Enumerable.Range(400, 49).Select(i => new WalletJournalEntry
        {
            Id = i, Date = today.AddHours(-2), RefType = "bounty_prizes", Amount = 200
        })).Append(new() { Id = 500, Date = today.AddHours(-3), RefType = "brokers_fee", Amount = -25 }).ToArray();
        var coverage = new LedgerSpan(today.AddDays(-30), now);
        fixture.History.Wallet(fixture.Pilot.CharacterId).Merge(trades, coverage, journal, coverage);
        fixture.History.Add(new(now, fixture.Pilot.CharacterId, 1_099_968_329.73, null, null, 20_000, null, null,
            BuyEscrow: 0, SellStock: 0));

        var reply = await EconomyTools.Trading(fixture.Me, new(fixture.Me, fixture.History), fixture.Sde.Service);
        using var json = JsonDocument.Parse(reply);
        var mcp = json.RootElement;
        Assert.True(mcp.GetProperty("fills_covered").GetBoolean());
        Assert.True(mcp.GetProperty("fees_covered").GetBoolean());
        Assert.Equal(2, mcp.GetProperty("unmatched_sale_quantity").GetInt64());
        Assert.Equal(25, mcp.GetProperty("unallocated_fees").GetDecimal());
        var item = Assert.Single(mcp.GetProperty("items").EnumerateArray());
        Assert.Equal(0, item.GetProperty("bought").GetInt64());
        Assert.Equal(2, item.GetProperty("sold").GetInt64());

        var sell = Sell();
        sell.Issued = now.AddMinutes(-1);
        sell.RegionId = 10000002;
        fixture.Esi.QueueJsonResponse(new[] { sell }).QueueJsonResponse(Array.Empty<object>())
            .QueueJsonResponse(1_099_968_329.73m);
        var desktop = await fixture.Service.ReviewAsync([fixture.Pilot], default, includeSummary: true, days: 7);
        var summary = Assert.IsType<TradingSummary>(desktop.Summary);
        Assert.Equal(1_099_968_329.73m, summary.Wallet);
        Assert.Equal(0, summary.BuyEscrow);
        Assert.Equal(1_099_988_329.73, summary.NetWorth);
        Assert.Equal(100, Assert.Single(desktop.Orders).BasisGap?.Units);
        Assert.True(summary.Performance.FillsCovered);
        Assert.Equal(2, summary.Performance.MissingBasis);
        Assert.Null(summary.Performance.Net);
        Assert.Null(summary.Performance.PerDay);
    }

    [Fact]
    public async Task McpTrading_KeepsObservedFillsAndMatchedGrossInLongWindows()
    {
        using var fixture = new TradingFixture();
        var today = DateTime.UtcNow.Date;
        var buy = new WalletTransaction
        {
            Id = 1, JournalRefId = 101, TypeId = 34, IsPersonal = true, IsBuy = true,
            Date = today.AddDays(-10), Quantity = 3, UnitPrice = 10, LocationId = 60003760
        };
        var sale = new WalletTransaction
        {
            Id = 2, JournalRefId = 102, TypeId = 34, IsPersonal = true,
            Date = today.AddDays(-2), Quantity = 2, UnitPrice = 25, LocationId = 60003760
        };
        var span = new LedgerSpan(today.AddDays(-30), today.AddHours(1));
        fixture.History.Wallet(fixture.Pilot.CharacterId).Merge([buy, sale], span, [], span);

        using var response = JsonDocument.Parse(await EconomyTools.Trading(fixture.Me,
            new(fixture.Me, fixture.History), fixture.Sde.Service, days: 3650));

        var root = response.RootElement;
        Assert.False(root.GetProperty("fills_covered").GetBoolean());
        Assert.Equal(buy.Date.UtcDateTime, root.GetProperty("oldest_fill_utc").GetDateTime());
        var item = Assert.Single(root.GetProperty("items").EnumerateArray());
        Assert.Equal(3, item.GetProperty("bought").GetInt64());
        Assert.Equal(2, item.GetProperty("sold").GetInt64());
        Assert.Equal(50, item.GetProperty("sale_proceeds").GetDecimal());
        Assert.Equal(100, item.GetProperty("sales_with_basis_pct").GetDecimal());
        Assert.Equal(30, item.GetProperty("matched_gross").GetDecimal());
        Assert.False(root.TryGetProperty("net_realized", out _));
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
        Assert.Equal(new TradingSuggestion(TradingVerdict.Unchecked, RelistFee: 134.985m), row.Suggest(Now));
        var profitable = row with { SellBasis = 7_000m };
        Assert.Equal(new TradingSuggestion(TradingVerdict.Reprice, 89.99m, 134.985m, 1189.09m, 2250m), profitable.Suggest(Now));
        Assert.Equal(TradingVerdict.Wait, (profitable with { RecentFills = new(1400) }).Suggest(Now).Verdict);
        Assert.Equal(TradingVerdict.Hold, (profitable with { RecentFills = null }).Suggest(Now).Verdict);
        Assert.Equal(TradingVerdict.Hold, (row with { SellBasis = 9_000m }).Suggest(Now).Verdict);
        Assert.Equal(new TradingSuggestion(TradingVerdict.Unchecked), profitable.Suggest(Now.AddMinutes(5)));

        var partial = row with { Coverage = TradingBookCoverage.Partial, SellBasis = 7_000m };
        Assert.Equal(new TradingSuggestion(TradingVerdict.Unchecked), partial.Suggest(Now));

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

    private sealed class TradingFixture : IDisposable
    {
        internal readonly FakeSde Sde = new();
        internal readonly StoredCharacter Pilot = new(1, "Trader", "refresh", SsoOptions.DefaultReadScopes.ToList(), Now);
        internal readonly MockHttpMessageHandler Esi;
        internal readonly TokenStore Store;
        internal readonly HistoryStore History;
        internal readonly CharacterDataService Me;
        internal readonly TradingOrderService Service;
        internal readonly SettingsStore Settings = new(null);
        private readonly HttpClient _ssoHttp = new();

        internal TradingFixture()
        {
            var (client, handler) = TestEsiClientFactory.Create();
            Esi = handler;
            var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(Sde.Folder, "tokens.bin") };
            Store = new TokenStore(options, null);
            Store.Upsert(Pilot);
            var sso = new EveSsoService(options, Store, _ssoHttp, NullLogger<EveSsoService>.Instance);
            sso.SeedAccessToken(Pilot.CharacterId, "trader", TimeSpan.FromMinutes(20));
            Me = new CharacterDataService(client, sso, new UniverseService(client, Sde.Tables, Sde.Service),
                new SearchService(client), new MarketService(client));
            History = new HistoryStore(new ComputerOptions { DataPath = Sde.Folder });
            Service = new(Me, sso, History, settings: Settings);
        }

        public void Dispose()
        {
            Settings.Dispose();
            _ssoHttp.Dispose();
            Sde.Dispose();
        }
    }
}
