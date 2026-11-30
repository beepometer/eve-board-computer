using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Tools;

public sealed class MarketAdvisorToolsTests
{
    [Fact]
    public async Task BuildCost_DistinguishesFailedAndEmptyMaterialBooks()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[35] = new("Pyerite", 18, true, 1);
        sde.ManufacturedBy[587] = new SdeBlueprint(90, [new(34, 1), new(35, 1)], 1, 60);
        sde.Index();
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var options = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(options, new TokenStore(options), http, NullLogger<EveSsoService>.Instance);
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
            handler.QueueJsonResponse(new[] { Order(hub.StationId, 10, 100, station: hub.StationId) });

        using var quoted = JsonDocument.Parse(await MarketAdvisorTools.CompareHubs(data.Service, new MarketService(esi), "PLEX, Tritanium"));
        Assert.Single(handler.Requests.Where(r => r.RequestUri!.Query.Contains("type_id=44992")));
        var items = quoted.RootElement.GetProperty("items");
        Assert.Equal("global", items[0].GetProperty("market").GetString());
        Assert.Equal(500, items[0].GetProperty("sell").GetDouble());
        Assert.False(items[0].TryGetProperty("hubs", out _));
        Assert.False(items[0].TryGetProperty("instant_haul_margin_pct", out _));
        Assert.Equal(5, items[1].GetProperty("hubs").EnumerateObject().Count());
    }

    [Fact]
    public void HaulDepth_ReducesSizeWhenMostBidsWouldLoseMoney()
    {
        var origin = new MarketAdvisorTools.Quote([new MarketOrder { Price = 100, VolumeRemain = 100 }], [], "complete");
        var destination = new MarketAdvisorTools.Quote([], [new MarketOrder { Price = 150, VolumeRemain = 1 },
            new MarketOrder { Price = 60, VolumeRemain = 99 }], "complete");

        var fill = Assert.IsType<WorldTools.HaulFill>(WorldTools.VerifyHaul(origin, destination, 100, 10_000, 0, 8, 1));
        Assert.Equal(1, fill.Units);
        Assert.Equal(50, fill.Profit);
        Assert.Equal(100, fill.BuyDepth);
        Assert.Equal(100, fill.SellDepth);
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

        var (items, unknown, _) = MarketAdvisorTools.ParseItems(input, sde);
        Assert.Empty(unknown);
        Assert.Collection(items, item => { Assert.Equal(first, item.Name); Assert.Equal(1, item.Quantity); },
            item => { Assert.Equal(second, item.Name); Assert.Equal(quantity, item.Quantity); });
    }

    [Fact]
    public async Task FitCheck_BuysTheFullFitAcrossAskTiers()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var options = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(options, new TokenStore(options), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.QueueJsonResponse(new[] { Order(1, 1000, 1) })
            .QueueJsonResponse(new[] { Order(2, 100, 1), Order(3, 200, 99) });

        using var result = JsonDocument.Parse(await MarketAdvisorTools.FitCheck(data.Service, market, me,
            "[Rifter, Test]\n\nTritanium x100"));
        Assert.Equal(20_900, result.RootElement.GetProperty("total_cost_buy_now").GetDouble());
    }
}
