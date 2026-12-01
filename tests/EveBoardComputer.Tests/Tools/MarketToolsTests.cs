using System.Net;
using System.Text.Json;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public class MarketToolsTests
{
    private readonly MarketService _svc;
    private readonly SearchService _search;
    private readonly UniverseService _universe;
    private readonly InfrastructureService _infrastructure;
    private readonly MockHttpMessageHandler _handler;

    public MarketToolsTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new MarketService(client);
        _search = new SearchService(client);
        _universe = new UniverseService(client);
        _infrastructure = new InfrastructureService(client);
    }

    [Fact]
    public async Task GetMarketPrices_ReturnsOnlyRequestedTypes()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { type_id = 34, average_price = 5.50000000001, adjusted_price = 5.19999999999 },
            new { type_id = 35, average_price = 9.9, adjusted_price = 9.1 }
        });
        _handler.QueueJsonResponse(new[] { new { id = 34, name = "Tritanium", category = "inventory_type" } });

        var result = await MarketTools.GetMarketPrices(_svc, _search, "34", CancellationToken.None);

        Assert.Contains("Tritanium", result);
        using var doc = JsonDocument.Parse(result);
        var item = Assert.Single(doc.RootElement.GetProperty("prices").EnumerateArray());
        Assert.Equal("5.5", item.GetProperty("average_price").GetRawText());
        Assert.Equal("5.2", item.GetProperty("adjusted_price").GetRawText());
        Assert.DoesNotContain("9.9", result);
    }

    [Fact]
    public async Task GetMarketPrices_WithoutTypeIds_IsRejectedWithoutHttpCall()
    {
        var result = await MarketTools.GetMarketPrices(_svc, _search, "", CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task GetMarketSummary_ComputesBestPricesSpreadAndDepth()
    {
        _handler.QueueJsonResponse(new object[]
        {
            new { order_id = 1, type_id = 34, location_id = 60003760, price = 4.0, volume_remain = 100, is_buy_order = false },
            new { order_id = 2, type_id = 34, location_id = 60003760, price = 4.1, volume_remain = 50, is_buy_order = false },
            new { order_id = 3, type_id = 34, location_id = 60003760, price = 9.0, volume_remain = 999, is_buy_order = false },
            new { order_id = 4, type_id = 34, location_id = 60003760, price = 3.0, volume_remain = 70, is_buy_order = true }
        });
        _handler.QueueJsonResponse(Array.Empty<object>()); // names lookup

        var result = await MarketTools.GetMarketSummary(_svc, _search, 10000002, "34", null, CancellationToken.None);

        using var doc = JsonDocument.Parse(result);
        var item = doc.RootElement.GetProperty("items")[0];
        var sell = item.GetProperty("sell");
        Assert.Equal(4.0, sell.GetProperty("best_price").GetDouble());
        Assert.Equal(150, sell.GetProperty("volume_within_5pct_of_best").GetInt64());
        Assert.Equal(1149, sell.GetProperty("total_volume").GetInt64());
        Assert.Equal(3.0, item.GetProperty("buy").GetProperty("best_price").GetDouble());
        Assert.Equal(25.0, item.GetProperty("spread_pct").GetDouble());
    }

    [Fact]
    public async Task GetMarketSummary_FollowsPagination()
    {
        _handler.QueueJsonResponse(new[] { new { order_id = 1, type_id = 34, price = 5.0, volume_remain = 1, is_buy_order = false } }, pages: 2);
        _handler.QueueJsonResponse(new[] { new { order_id = 2, type_id = 34, price = 4.0, volume_remain = 1, is_buy_order = false } }, pages: 2);
        _handler.QueueJsonResponse(Array.Empty<object>());

        var result = await MarketTools.GetMarketSummary(_svc, _search, 10000002, "34", null, CancellationToken.None);

        Assert.Contains("page=2", _handler.Requests[1].RequestUri!.ToString());
        using var doc = JsonDocument.Parse(result);
        Assert.Equal(4.0, doc.RootElement.GetProperty("items")[0].GetProperty("sell").GetProperty("best_price").GetDouble());
    }

    [Fact]
    public async Task GetMarketSummary_DistinguishesEmptyAndUnavailableBooks()
    {
        _handler.QueueJsonResponse(Array.Empty<object>()).Queue500().Queue404()
            .QueueJsonResponse(Array.Empty<object>()); // names lookup

        using var doc = JsonDocument.Parse(await MarketTools.GetMarketSummary(_svc, _search, 10000002, "34,35,36"));
        var items = doc.RootElement.GetProperty("items");
        Assert.Equal("no_orders", items[0].GetProperty("status").GetString());
        Assert.Equal("unavailable", items[1].GetProperty("status").GetString());
        Assert.Equal("unavailable", items[2].GetProperty("status").GetString());
        Assert.All(items.EnumerateArray(), item =>
        {
            Assert.False(item.TryGetProperty("buy", out _));
            Assert.False(item.TryGetProperty("sell", out _));
        });
    }

    [Fact]
    public async Task GlobalOrdersAndMixedSummaryIdentifyTheirBooksAndOriginFilter()
    {
        const long forge = 10000002, jita = 60003760;
        var plex = new[] { new { order_id = 1, type_id = 44992, location_id = 60008494, price = 50, volume_remain = 1 } };
        _handler.QueueJsonResponse(plex);
        using var list = JsonDocument.Parse(await MarketTools.GetMarketOrders(_svc, forge, typeId: 44992, locationId: jita));
        Assert.Equal(MarketService.GlobalPlexRegion, list.RootElement.GetProperty("region_id").GetInt64());
        Assert.Equal("global", list.RootElement.GetProperty("market").GetString());
        Assert.Equal(jita, list.RootElement.GetProperty("order_origin_location_id").GetInt64());
        Assert.Empty(list.RootElement.GetProperty("orders").EnumerateArray());

        _handler.QueueJsonResponse(plex).QueueJsonResponse(Array.Empty<object>()).QueueJsonResponse(Array.Empty<object>());
        using var summary = JsonDocument.Parse(await MarketTools.GetMarketSummary(_svc, _search, forge, "44992,34", jita));
        var root = summary.RootElement;
        Assert.Equal(jita, root.GetProperty("order_origin_location_id").GetInt64());
        Assert.Equal(MarketService.GlobalPlexRegion, root.GetProperty("items")[0].GetProperty("region_id").GetInt64());
        Assert.Equal(forge, root.GetProperty("items")[1].GetProperty("region_id").GetInt64());
        Assert.Equal("regional", root.GetProperty("items")[1].GetProperty("market").GetString());
    }

    [Fact]
    public async Task GetMarketOrders_PassesParametersAndReportsPages()
    {
        _handler.QueueJsonResponse(Array.Empty<object>(), pages: 7);

        var result = await MarketTools.GetMarketOrders(_svc, 10000002, "sell", 34, 1, 25, null, CancellationToken.None);

        var uri = _handler.LastRequest.RequestUri!.ToString();
        Assert.Contains("/markets/10000002/orders/", uri);
        Assert.Contains("order_type=sell", uri);
        Assert.Contains("type_id=34", uri);
        using var doc = JsonDocument.Parse(result);
        Assert.Equal(7, doc.RootElement.GetProperty("total_pages").GetInt32());
    }

    [Fact]
    public async Task GetMarketOrders_SortsBestFirstAndLimits()
    {
        _handler.QueueJsonResponse(new object[]
        {
            new { order_id = 1, type_id = 34, price = 6.0, volume_remain = 1, is_buy_order = false },
            new { order_id = 2, type_id = 34, price = 4.0, volume_remain = 1, is_buy_order = false },
            new { order_id = 3, type_id = 34, price = 5.0, volume_remain = 1, is_buy_order = false }
        });

        var result = await MarketTools.GetMarketOrders(_svc, 10000002, "sell", 34, 1, 2, null, CancellationToken.None);

        using var doc = JsonDocument.Parse(result);
        var orders = doc.RootElement.GetProperty("orders");
        Assert.Equal(2, orders.GetArrayLength());
        Assert.Equal(4.0, orders[0].GetProperty("price").GetDouble());
        Assert.Equal(5.0, orders[1].GetProperty("price").GetDouble());
    }

    [Fact]
    public async Task GetMarketOrders_ContinuesWithinAndAcrossEsiPages()
    {
        var first = new[]
        {
            new { order_id = 11, type_id = 34, price = 4.0 },
            new { order_id = 10, type_id = 34, price = 4.0 }
        };
        _handler.QueueJsonResponse(first, pages: 2).QueueJsonResponse(first, pages: 2)
            .QueueJsonResponse(new[] { new { order_id = 12, type_id = 34, price = 3.0 } }, pages: 2);

        async Task<JsonDocument> Read(string? cursor = null)
            => JsonDocument.Parse(await MarketTools.GetMarketOrders(_svc, 10000002, typeId: 34, limit: 1, cursor: cursor));

        using var a = await Read();
        var firstCursor = a.RootElement.GetProperty("next_cursor").GetString();
        Assert.Equal(10, a.RootElement.GetProperty("orders")[0].GetProperty("order_id").GetInt64());
        Assert.StartsWith("Invalid parameter", await MarketTools.GetMarketOrders(_svc, 10000002, typeId: 35, cursor: firstCursor));
        using var b = await Read(firstCursor);
        Assert.Equal(11, b.RootElement.GetProperty("orders")[0].GetProperty("order_id").GetInt64());
        Assert.Equal(1, b.RootElement.GetProperty("page").GetInt32());
        using var c = await Read(b.RootElement.GetProperty("next_cursor").GetString());
        Assert.Equal(12, c.RootElement.GetProperty("orders")[0].GetProperty("order_id").GetInt64());
        Assert.Equal(2, c.RootElement.GetProperty("page").GetInt32());
        Assert.False(c.RootElement.TryGetProperty("next_cursor", out _));
        Assert.Contains("page=2", _handler.LastRequest.RequestUri!.Query);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "no_orders_on_page")]
    [InlineData(HttpStatusCode.NotFound, "unavailable")]
    public async Task GetMarketOrders_DistinguishesEmptyAndUnavailablePages(HttpStatusCode code, string status)
    {
        _handler.QueueResponse(code, Array.Empty<object>());

        using var doc = JsonDocument.Parse(await MarketTools.GetMarketOrders(_svc, 10000002, typeId: 34133));
        Assert.Equal(status, doc.RootElement.GetProperty("status").GetString());
        Assert.Empty(doc.RootElement.GetProperty("orders").EnumerateArray());
    }

    [Fact]
    public async Task GetMarketHistory_ReturnsMostRecentDays()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { date = "2024-01-01", average = 5.5, volume = 1000000L },
            new { date = "2024-01-02", average = 5.6, volume = 1000000L }
        });

        var result = await MarketTools.GetMarketHistory(_svc, 10000002, 34, 1, CancellationToken.None);

        Assert.Contains("2024-01-02", result);
        Assert.DoesNotContain("2024-01-01", result);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "no_market_history")]
    [InlineData(HttpStatusCode.BadRequest, "no_market_history")]
    [InlineData(HttpStatusCode.NotFound, "unavailable")]
    public async Task GetMarketHistory_ReportsMissingHistory(HttpStatusCode code, string status)
    {
        object body = code == HttpStatusCode.BadRequest ? new { error = "Type not tradable on market!" } : Array.Empty<object>();
        _handler.QueueResponse(code, body);

        using var doc = JsonDocument.Parse(await MarketTools.GetMarketHistory(_svc, 10000002, 34133));
        Assert.Equal(status, doc.RootElement.GetProperty("status").GetString());
        Assert.Single(doc.RootElement.EnumerateObject());
    }

    [Fact]
    public async Task GetMarketHistory_LeavesOtherBadRequestsAsToolErrors()
    {
        _handler.QueueResponse(HttpStatusCode.BadRequest, new { error = "Invalid region" });

        var (result, failed) = await ToolRunner.WithErrorTrackingAsync(() => new ValueTask<string>(
            MarketTools.GetMarketHistory(_svc, 10000002, 34133)));

        Assert.True(failed);
        Assert.StartsWith("ESI request failed", result);
    }

    [Fact]
    public async Task GetMarketGroup_WhenNotFound_ReturnsMessage()
    {
        _handler.Queue404();

        var result = await UniverseTools.ItemCatalog(_universe, _svc, _infrastructure, UniverseTools.ItemKind.MarketGroup, 999999);

        Assert.Contains("""{"status":"not_found","message":"Catalogue record not found."}""", result);
    }

    [Fact]
    public async Task ItemCatalog_MarketGroupUsesItsOwnEsiHierarchy()
    {
        _handler.QueueJsonResponse(new { market_group_id = 25, parent_group_id = 11, name = "Market group", types = new[] { 34, 100 } });
        using var result = JsonDocument.Parse(await UniverseTools.ItemCatalog(
            _universe, _svc, _infrastructure, UniverseTools.ItemKind.MarketGroup, 25, "children", limit: 1));
        var root = result.RootElement;
        Assert.Equal(11, root.GetProperty("summary").GetProperty("parent_group_id").GetInt64());
        Assert.Equal(34, root.GetProperty("data")[0].GetInt64());
        Assert.Equal(2, root.GetProperty("total").GetInt32());
        Assert.Contains("/markets/groups/25/", Assert.Single(_handler.Requests).RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task GetMarketOrders_InvalidOrderType_IsRejectedWithoutHttpCall()
    {
        var result = await MarketTools.GetMarketOrders(_svc, 10000002, "sell&page=99", null, 1, 25, null, CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task GetMarketOrders_InvalidPage_IsRejectedWithoutHttpCall()
    {
        var result = await MarketTools.GetMarketOrders(_svc, 10000002, "all", null, 0, 25, null, CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }
}
