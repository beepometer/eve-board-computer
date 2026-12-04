using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Tools;

public sealed class MarketAdvisorToolsTests
{
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task BuildCost_DistinguishesFailedAndEmptyMaterialBooks()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[35] = new("Pyerite", 18, true, 1);
        sde.Types[90] = new("Rifter Blueprint", 105, true, 0.01, MarketGroupId: 264);
        sde.ManufacturedBy[587] = new SdeBlueprint(90, [new(34, 1), new(35, 1)], 1, 60);
        sde.Index();
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var options = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(options, new TokenStore(options, null), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.Queue500().QueueJsonResponse(Array.Empty<object>()).QueueJsonResponse(new[] { Order(1, 100, 10) })
            .QueueJsonResponse(Array.Empty<object>()).QueueJsonResponse(Array.Empty<object>());

        using var build = JsonDocument.Parse(await EconomyTools.BuildCost(data.Service, market, new InfrastructureService(esi), me, "Rifter", system: "Jita"));
        var result = build.RootElement;
        Assert.False(result.TryGetProperty("total_cost", out _));
        Assert.False(result.TryGetProperty("profit_sell_order", out _));
        var materials = result.GetProperty("materials").EnumerateArray().ToDictionary(r => r.GetProperty("item").GetString()!);
        Assert.Equal("unavailable", materials["Tritanium"].GetProperty("status").GetString());
        Assert.Equal("empty", materials["Pyerite"].GetProperty("status").GetString());

        handler.Queue500().QueueJsonResponse(Array.Empty<object>());
        using var prices = JsonDocument.Parse(await MarketAdvisorTools.PriceCheck(data.Service, market, "Tritanium, Pyerite"));
        Assert.Equal("Pyerite", Assert.Single(prices.RootElement.GetProperty("no_sell_orders").EnumerateArray()).GetString());
        var rows = prices.RootElement.GetProperty("items");
        Assert.Equal("unavailable", rows[0].GetProperty("instant_sell_status").GetString());
        Assert.Equal("empty", rows[1].GetProperty("instant_sell_status").GetString());
        Assert.False(rows[0].TryGetProperty("instant_sell_quantity", out _));
        Assert.Equal(0, rows[1].GetProperty("instant_sell_quantity").GetInt64());
        foreach (var row in rows.EnumerateArray())
            foreach (var field in new[] { "buy_each", "sell_each", "buy_now_total", "instant_sell_total" })
                Assert.False(row.TryGetProperty(field, out _), field);
        Assert.False(prices.RootElement.TryGetProperty("total_buy_now", out _));
        Assert.False(prices.RootElement.TryGetProperty("total_instant_sell", out _));
    }

    [SdeFact]
    public void BuildCost_DistinguishesPlaceholderAndUsableOffMarketBlueprints()
    {
        var sde = SdeService.BuildFromZip(TestData.SdeZip, default);
        bool NeedsOwnedBlueprint(long productId)
        {
            var bp = sde.ManufacturedBy[productId];
            return EconomyTools.NeedsOwnedBlueprint(bp, sde.Types[bp.BlueprintId]);
        }

        Assert.True(NeedsOwnedBlueprint(3756)); // Gnosis
        Assert.Empty(sde.ManufacturedBy[29266].Materials); // Apotheosis
        Assert.False(NeedsOwnedBlueprint(2456)); // Invented Hobgoblin II
        Assert.False(NeedsOwnedBlueprint(33470)); // Stratios blueprint copy
        Assert.NotNull(sde.Types[sde.ManufacturedBy[587].BlueprintId].MarketGroupId);
    }

    [Theory]
    [InlineData(false, 264, 1)]
    [InlineData(true, 0, 1)]
    [InlineData(true, 0, 0)]
    public async Task BuildCost_PlaceholdersAndUnpublishedBlueprintsReturnStatusWithoutMarketReads(
        bool published, long marketGroup, long quantity)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[90] = new("Rifter Blueprint", 105, published, 0.01, MarketGroupId: marketGroup == 0 ? null : marketGroup);
        sde.ManufacturedBy[587] = new(90, quantity > 0 ? [new(34, quantity)] : [], 1, 60);
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var login = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(login, new TokenStore(login, null), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);

        using var build = JsonDocument.Parse(await EconomyTools.BuildCost(data.Service, market,
            new InfrastructureService(esi), me, "Rifter", system: "Jita"));

        Assert.Equal("not_player_buildable", build.RootElement.GetProperty("status").GetString());
        Assert.False(build.RootElement.TryGetProperty("profit_sell_order", out _));
        Assert.False(build.RootElement.TryGetProperty("margin_pct", out _));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(10, false, false)]
    [InlineData(1000, true, false)]
    [InlineData(1000, true, true)]
    public async Task BuildCost_FlagsUnusuallyHighMargins(double salePrice, bool warning, bool needsOwnedBlueprint)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[90] = new("Rifter Blueprint", 105, true, 0.01, MarketGroupId: needsOwnedBlueprint ? null : 264);
        sde.ManufacturedBy[587] = new(90, [new(34, 1)], 1, 60);
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var login = new SsoOptions { ClientId = needsOwnedBlueprint ? "test-client" : "", TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var store = new TokenStore(login, null);
        var auth = new EveSsoService(login, store, http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        if (needsOwnedBlueprint)
        {
            var pilot = new StoredCharacter(1, "Demo Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow);
            store.Upsert(pilot);
            auth.SeedAccessToken(pilot.CharacterId, "demo", TimeSpan.FromMinutes(20));
            handler.QueueJsonResponse(new[] { new { type_id = 90, material_efficiency = 0, time_efficiency = 0 } })
                .QueueJsonResponse(new CharSkills()).QueueJsonResponse(new CharAttributes());
        }
        handler.QueueJsonResponse(new[] { Order(1, 4, 1) }).QueueJsonResponse(new[] { Order(2, salePrice, 1) })
            .QueueJsonResponse(new[] { new { type_id = 34, adjusted_price = 0 } })
            .QueueJsonResponse(new[] { new { solar_system_id = 30000142, cost_indices = new[] { new { activity = "manufacturing", cost_index = 0 } } } });

        using var build = JsonDocument.Parse(await EconomyTools.BuildCost(data.Service, market,
            new InfrastructureService(esi), me, "Rifter", system: "Jita"));

        Assert.Equal((salePrice - 4) / 4 * 100, build.RootElement.GetProperty("margin_pct").GetDouble());
        Assert.Equal(warning, build.RootElement.TryGetProperty("margin_warning", out _));
        Assert.Equal(needsOwnedBlueprint, build.RootElement.TryGetProperty("own_blueprint", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LpStore_OmitsMissingHistoryAndUnpricedOfferReturns(bool historyFailed)
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var options = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(options, new TokenStore(options, null), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.QueueJsonResponse(new[]
        {
            new { offer_id = 1, type_id = 587, quantity = 1, lp_cost = 100, isk_cost = 50,
                required_items = new[] { new { type_id = 34, quantity = 10 } } }
        }).QueueJsonResponse(Array.Empty<object>()) // CCP reference prices
            .QueueJsonResponse(new[] { Order(1, 150, 10, buy: true) })
            .QueueJsonResponse(Array.Empty<object>()); // no sell orders for the required item
        if (historyFailed) handler.Queue500();
        else handler.QueueJsonResponse(Array.Empty<object>());

        using var result = JsonDocument.Parse(await MarketAdvisorTools.LpStore(data.Service, market, new InfrastructureService(esi), me, "1000035"));
        var offer = Assert.Single(result.RootElement.GetProperty("best").EnumerateArray());
        Assert.Equal("empty", offer.GetProperty("required_items")[0].GetProperty("status").GetString());
        foreach (var field in new[] { "daily_volume_30d", "estimated_isk_needed", "isk_per_lp_before_tax", "net_isk_per_lp", "affordable_now" })
            Assert.False(offer.TryGetProperty(field, out _), field);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BuildCost_ReadsInputsInParallelAndWithholdsCostForMissingInputs(bool hasIndex, bool hasAdjustedPrice)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[90] = new("Rifter Blueprint", 105, true, 0.01, MarketGroupId: 264);
        sde.ManufacturedBy[587] = new(90, [new(34, 2)], 1, 60);
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        handler.QueueJsonResponse(new[] { Order(1, 4, 2) }).QueueJsonResponse(new[] { Order(2, 100, 1) })
            .QueueJsonResponse(new[] { new { type_id = 34, average_price = 4, adjusted_price = hasAdjustedPrice ? 5d : (double?)null } })
            .QueueJsonResponse(hasIndex
                ? new[] { new IndustrySystem { SolarSystemId = 30000142, CostIndices = [new() { Activity = "manufacturing", CostIndexValue = 0.02 }] } }
                : Array.Empty<IndustrySystem>());
        using var http = new HttpClient();
        var options = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        var auth = new EveSsoService(options, new TokenStore(options, null), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);

        var allRequestsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        handler.BeforeResponse = (_, ct) =>
        {
            if (Interlocked.Increment(ref started) == 4) allRequestsStarted.SetResult();
            return allRequestsStarted.Task.WaitAsync(ct);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var result = JsonDocument.Parse(await EconomyTools.BuildCost(data.Service, market,
            new InfrastructureService(esi), me, "Rifter", system: "Jita", ct: timeout.Token));
        Assert.True(allRequestsStarted.Task.IsCompletedSuccessfully);
        var root = result.RootElement;
        Assert.Equal(8, root.GetProperty("material_cost").GetDouble());
        Assert.Equal(hasIndex, root.TryGetProperty("cost_index", out _));
        Assert.Equal(hasAdjustedPrice ? 0 : 1, root.GetProperty("missing_adjusted_prices").GetArrayLength());
        foreach (var field in new[] { "job_cost", "total_cost", "profit_sell_order", "profit_instant" })
            Assert.False(root.TryGetProperty(field, out _), field);
    }

    [Fact]
    public void LpValuationRequiresFullDepthAndPayment()
    {
        var now = DateTimeOffset.UtcNow;
        MarketOrder Tier(long units, double price) => new() { Price = price, VolumeRemain = units };
        var offer = new LoyaltyStoreOffer
        {
            TypeId = 587, Quantity = 2, LpCost = 100, IskCost = 50,
            RequiredItems = [new() { TypeId = 34, Quantity = 10 }]
        };
        var quotes = new Dictionary<long, MarketQuotes.Quote>
        {
            [587] = new([], [Tier(1, 150)], "complete", now, now.AddMinutes(1)),
            [34] = new([Tier(5, 5)], [], "complete", now, now.AddMinutes(1))
        };
        TradingOpportunities.LpOffer Value(decimal wallet) => TradingOpportunities.ValueLp(offer, 1, quotes, 30, 100, wallet, 0, now);
        var shallow = Value(100);
        Assert.Equal(1L, shallow.BidDepth);
        Assert.Equal(5L, Assert.Single(shallow.Inputs).Fillable);
        Assert.Null(shallow.GrossPerLp);
        Assert.Null(shallow.Affordable);

        quotes[34].Asks.Add(Tier(5, 10));
        Assert.False(Value(100).Affordable);
        Assert.Equal(125, Value(100).Cost);
        quotes[587].Bids.Add(Tier(1, 100));
        Assert.True(Value(125).Affordable);
        Assert.Equal(1.25, Value(125).NetPerLp);
        offer.AkCost = 5;
        Assert.Equal(5L, Value(125).AnalysisKredits);
        Assert.Null(Value(125).Affordable);
        Assert.Null(Value(125).NetPerLp);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("stale")]
    [InlineData("unavailable")]
    public async Task CompareHubsWithholdsWinnersWhenAnyBookIsUnverified(string state)
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var home = TradeHubs.All[0];
        var rows = new[] { Order(1, 10, 100), Order(2, 20, 100, buy: true) };
        if (state == "unavailable") handler.Queue404();
        else if (state == "stale") handler.QueueJsonResponse(rows, expiresIn: TimeSpan.FromSeconds(-5));
        else handler.QueueJsonResponse(rows, pages: 4).Queue404();
        foreach (var hub in TradeHubs.All.Skip(1))
            handler.QueueJsonResponse(new[] { Order(hub.StationId, 30, 100, station: hub.StationId),
                Order(hub.StationId + 1, 50, 100, buy: true, station: hub.StationId) });

        using var output = JsonDocument.Parse(await MarketAdvisorTools.PriceCheck(data.Service, new MarketService(esi), "Tritanium", view: MarketAdvisorTools.PriceView.CompareHubs));
        var item = output.RootElement.GetProperty("items")[0];
        Assert.Equal(state, item.GetProperty("hubs").GetProperty(home.Key).GetProperty("coverage").GetString());
        foreach (var field in new[] { "buy_cheapest_at", "instant_sell_best_at", "instant_haul_margin_pct", "relist_margin_pct" })
            Assert.False(item.TryGetProperty(field, out _), field);
    }

    [Fact]
    public async Task PriceCheckKeepsExpiredObservationButWithholdsFullTotals()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { Order(1, 10, 100), Order(2, 8, 100, buy: true) }, expiresIn: TimeSpan.FromSeconds(-5));

        using var output = JsonDocument.Parse(await MarketAdvisorTools.PriceCheck(data.Service, new MarketService(esi), "Tritanium"));
        var root = output.RootElement;
        Assert.Equal("stale", root.GetProperty("items")[0].GetProperty("coverage").GetString());
        Assert.False(root.TryGetProperty("total_buy_now", out _));
        Assert.False(root.TryGetProperty("total_instant_sell", out _));
    }

    [Fact]
    public async Task QuoteIncludesRemoteBidsThatCanTakeDeliveryAtHub()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var hub = TradeHubs.All[0];
        object Row(long id, string range, long system, double price, bool buy = true, long loc = 60000001)
            => new { order_id = id, range, system_id = system, price, is_buy_order = buy, volume_remain = 2, location_id = loc };
        var rows = new[] { Row(1, "region", 30002813, 30), Row(2, "station", 30000142, 99),
            Row(3, "solarsystem", 30000142, 25), Row(4, "1", 30002813, 20),
            Row(5, "station", 30000142, 1, false), Row(6, "station", 30000142, 10, false, hub.StationId) };
        handler.QueueJsonResponse(rows);
        var market = new MarketService(esi, new UniverseService(esi, data.Tables, data.Service));
        var quote = (await MarketQuotes.QuoteAsync(market, hub, [34], default))[34];
        Assert.True(quote.Fresh());
        Assert.Equal(10, quote.BestSell);
        Assert.Equal([1L, 3L, 4L], quote.Bids.Select(b => b.OrderId));

        handler.QueueJsonResponse(rows.Append(Row(7, "5", 1, 75)).ToArray());
        var unknown = (await MarketQuotes.QuoteAsync(market, hub, [35], default))[35];
        Assert.False(unknown.Fresh());
        Assert.True(unknown.Fresh(requireBids: false));
        Assert.Equal("partial", unknown.BuyStatus(1, unknown.InstantSell(1)));
    }

    [Fact]
    public async Task PriceCheck_ReportsInventoryBeyondTheQuoteLimit()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        var (esi, handler) = TestEsiClientFactory.Create();
        for (var i = 1; i <= 81; i++)
        {
            sde.Types[1000 + i] = new($"Test material {i}", 18, true, 1);
            if (i <= 80) handler.QueueJsonResponse(new[] { Order(i, 10, 1) });
        }
        sde.Index();
        var input = string.Join("\n", Enumerable.Range(1, 81).Select(i => $"Test material {i} x{i / 81 + 1}"));
        using var quoted = JsonDocument.Parse(await MarketAdvisorTools.PriceCheck(data.Service, new MarketService(esi), input));

        var result = quoted.RootElement;
        Assert.False(result.TryGetProperty("total_buy_now", out _));
        Assert.Equal(800, result.GetProperty("partial_buy_now_total").GetDouble());
        var omitted = Assert.Single(result.GetProperty("omitted").EnumerateArray());
        Assert.Equal("Test material 81", omitted.GetProperty("item").GetString());
        Assert.Equal(2, omitted.GetProperty("quantity").GetInt64());
    }

    [Fact]
    public async Task CompareHubs_QuotesGlobalItemsOnceWithoutHubRankings()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[44992] = new("PLEX", 18, true, 1);
        sde.Index();
        var (esi, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { Order(1, 500, 10, station: 123) });
        foreach (var hub in TradeHubs.All)
        {
            if (hub.Key == "amarr") handler.QueueJsonResponse(Array.Empty<object>());
            else handler.QueueJsonResponse(new[] { Order(hub.StationId, 10, 100, station: hub.StationId) });
        }

        using var quoted = JsonDocument.Parse(await MarketAdvisorTools.PriceCheck(data.Service, new MarketService(esi), "PLEX x500, Tritanium", view: MarketAdvisorTools.PriceView.CompareHubs));
        Assert.Single(handler.Requests, r => r.RequestUri!.Query.Contains("type_id=44992"));
        Assert.Contains("unit prices", quoted.RootElement.GetProperty("price_basis").GetString());
        var items = quoted.RootElement.GetProperty("items");
        Assert.Equal("global", items[0].GetProperty("market").GetString());
        Assert.Equal(500, items[0].GetProperty("sell").GetDouble());
        Assert.False(items[0].TryGetProperty("hubs", out _));
        Assert.False(items[0].TryGetProperty("instant_haul_margin_pct", out _));
        Assert.Equal(5, items[1].GetProperty("hubs").EnumerateObject().Count());
        var empty = items[1].GetProperty("hubs").GetProperty("amarr");
        Assert.Equal("no_orders", empty.GetProperty("status").GetString());
        Assert.False(empty.TryGetProperty("sell", out _));
        Assert.False(empty.TryGetProperty("buy", out _));
    }

    [Fact]
    public async Task HaulPlanner_ReportsCandidatesWithUnavailableBooks()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        const long typeId = 88_000_001;
        sde.Types[typeId] = new("Test material", 18, true, 1);
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var options = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var authHttp = new HttpClient();
        var auth = new EveSsoService(options, new TokenStore(options, null), authHttp, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.QueueJsonResponse(new[] { new { type_id = typeId, average_price = 100_000 } })
            .Queue500().QueueJsonResponse(Array.Empty<object>());
        var aggregates = new Dictionary<long, object>
        {
            [typeId] = new { buy = new { percentile = "1000", volume = "100" }, sell = new { percentile = "500", volume = "100" } }
        };
        using var fuzzwork = new MockHttpMessageHandler().QueueJsonResponse(aggregates).QueueJsonResponse(aggregates);
        var quoteIds = new HaulQuoteIds(new ComputerOptions { DataPath = data.Folder });

        using var result = JsonDocument.Parse(await WorldTools.HaulPlanner(data.Service, market, me, new FuzzworkClient(new Factory(fuzzwork)), quoteIds));
        Assert.Equal(1, result.RootElement.GetProperty("books_checked").GetInt32());
        Assert.Equal(1, result.RootElement.GetProperty("items_with_incomplete_books").GetInt32());
        Assert.Empty(result.RootElement.GetProperty("deals").EnumerateArray());
    }

    [Fact]
    public void HaulDepth_ReducesSizeWhenMostBidsWouldLoseMoney()
    {
        var origin = new MarketQuotes.Quote([new MarketOrder { Price = 100, VolumeRemain = 100 }], [], "complete");
        var destination = new MarketQuotes.Quote([], [new MarketOrder { Price = 150, VolumeRemain = 1 },
            new MarketOrder { Price = 60, VolumeRemain = 99 }], "complete");

        var fill = Assert.IsType<HaulPlanning.HaulFill>(HaulPlanning.VerifyHaul(origin, destination, 100, 10_000, 0, 8, 1));
        Assert.Equal(1, fill.Units);
        Assert.Equal(50, fill.Profit);
        Assert.Equal(100, fill.BuyDepth);
        Assert.Equal(100, fill.SellDepth);
    }

    [Fact]
    public void UnfillableTopBidDoesNotHideTheProfitableLoad()
    {
        var origin = new MarketQuotes.Quote([new() { Price = 10, VolumeRemain = 20 }], [], "complete");
        var destination = new MarketQuotes.Quote([], [
            new() { Price = 50, VolumeRemain = 100, MinVolume = 100 },
            new() { Price = 30, VolumeRemain = 5 },
            new() { Price = 1, VolumeRemain = 30 }
        ], "complete");

        var fill = Assert.IsType<HaulPlanning.HaulFill>(HaulPlanning.VerifyHaul(origin, destination, 20, 200, 0, 0, 50));
        Assert.Equal(5, fill.Units);
        Assert.Equal(100, fill.Profit);
    }

    [Fact]
    public void SavedQuoteRefreshDoesNotSubstituteASmallerLoad()
    {
        var origin = new MarketQuotes.Quote([new() { Price = 100, VolumeRemain = 10 }], [], "complete");
        var destination = new MarketQuotes.Quote([], [new() { Price = 150, VolumeRemain = 9 }], "complete");

        Assert.Equal(9, HaulPlanning.VerifyHaul(origin, destination, 10, 1_000, 0, 0, 0)?.Units);
        Assert.Null(HaulPlanning.VerifyHaul(origin, destination, 10, 1_000, 0, 0, 0, exactUnits: 10));
        destination.Bids[0].VolumeRemain = 10;
        Assert.Equal(10, HaulPlanning.VerifyHaul(origin, destination, 10, 1_000, 0, 0, 0, exactUnits: 10)?.Units);
    }

    [Theory]
    [InlineData(1, 100, 19900, 7030)]
    [InlineData(4, 50, 9900, 3530)]
    public async Task PriceCheck_FillsBothSidesAcrossTiersAndDisclosesCoverage(int pages, int volume, double buy, double sell)
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { Order(1, 100, 1), Order(2, 200, volume - 1),
            Order(3, 100, 1, buy: true), Order(4, 70, volume - 1, buy: true) }, pages: pages);
        if (pages > 1)
            for (var p = 2; p <= 3; p++) handler.QueueJsonResponse(Array.Empty<object>(), pages: pages);
        using var json = JsonDocument.Parse(await MarketAdvisorTools.PriceCheck(data.Service, new MarketService(esi), "Tritanium x100"));
        var root = json.RootElement;
        var row = root.GetProperty("items")[0];
        Assert.Equal(pages == 1 ? "complete" : "partial", row.GetProperty("coverage").GetString());
        Assert.Equal(volume, row.GetProperty("buy_now_quantity").GetInt64());
        Assert.Equal(volume, row.GetProperty("instant_sell_quantity").GetInt64());
        Assert.Equal(buy, row.GetProperty("buy_now_total").GetDouble());
        Assert.Equal(sell, row.GetProperty("instant_sell_total").GetDouble());
        Assert.Equal(pages == 1, root.TryGetProperty("total_buy_now", out _));
    }

    private static object Order(long id, double price, long quantity, bool buy = false, long station = 60003760)
        => new { order_id = id, price, volume_remain = quantity, location_id = station, is_buy_order = buy };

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

        var (items, unknown, _) = ItemList.ParseItems(input, sde);
        Assert.Empty(unknown);
        Assert.Collection(items, item => { Assert.Equal(first, item.Name); Assert.Equal(1, item.Quantity); },
            item => { Assert.Equal(second, item.Name); Assert.Equal(quantity, item.Quantity); });
    }

    [Fact]
    public async Task FitCheck_FlagsUnknownItemsBeforeRequestingQuotes()
    {
        using var data = new FakeSde();
        var invalid = await MarketAdvisorTools.FitCheck(data.Service, null!, null!, "[Imaginary Hull, Test]\nRif");
        Assert.Contains("Unrecognized ship hull 'Imaginary Hull'", invalid);
        var noHeader = await MarketAdvisorTools.FitCheck(null!, null!, null!, "Tritanium");
        Assert.Contains("EFT fit", noHeader);
    }

    [Fact]
    public async Task FitCheckLeavesEligibilityOpenWhenAComponentIsUnresolved()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var tokens = new TokenStore(options, null);
        tokens.Upsert(new StoredCharacter(1, "Demo Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow));
        var auth = new EveSsoService(options, tokens, http, NullLogger<EveSsoService>.Instance);
        auth.SeedAccessToken(1, "test-token", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.QueueJsonResponse(new[] { Order(1, 1000, 1) })
            .QueueJsonResponse(new { skills = Array.Empty<object>() }).QueueJsonResponse(new { });

        using var result = JsonDocument.Parse(await MarketAdvisorTools.FitCheck(data.Service, market, me,
            "[Rifter, Demo]\nUnknown Module"));
        var root = result.RootElement;
        Assert.Equal("Unknown Module", root.GetProperty("unknown")[0].GetString());
        var skills = root.GetProperty("skills");
        Assert.Equal("partial", skills.GetProperty("eligibility_coverage").GetString());
        Assert.False(skills.TryGetProperty("can_fly_everything_now", out _));
        Assert.False(skills.TryGetProperty("training_to_fly_all", out _));
    }

    [Fact]
    public async Task FitCheck_BuysTheFullFitAcrossAskTiers()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var options = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(options, new TokenStore(options, null), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.QueueJsonResponse(new[] { Order(1, 1000, 1) })
            .QueueJsonResponse(new[] { Order(2, 100, 1), Order(3, 200, 99) });

        using var result = JsonDocument.Parse(await MarketAdvisorTools.FitCheck(data.Service, market, me,
            "[Rifter, Test]\n\nTritanium x100"));
        Assert.Equal(20_900, result.RootElement.GetProperty("total_cost_buy_now").GetDouble());
    }
}
