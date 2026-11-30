using System.Net;
using System.Text.Json;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class PriceTrendToolsTests
{
    private sealed class Factory(HttpClient http) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => http;
    }

    [Fact]
    public async Task PriceTrend_OmitsErrorRowWithoutDroppingValidHistoryInTheSameBatch()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[34133] = new("Multiple Pilot Training Certificate", 18, true, 1);
        sde.Index();
        var handler = new MockHttpMessageHandler();
        using var http = new HttpClient(handler);
        handler.QueueJsonResponse(new Dictionary<string, object>
        {
            ["34133"] = new { last_data = "ERROR: 400", avg_price_week = 0, avg_price_month = 0, avg_price_quarter = 0,
                avg_price_year = 0, _52w_low = 0, _52w_high = 0, vwap_quarter = 0, vol_week = 0 },
            ["34"] = new { last_data = "2026-11-28", avg_price_quarter = 4, vwap_quarter = 0, _52w_low = 2, _52w_high = 6 }
        }).QueueJsonResponse(new { minSell = 0, maxBuy = 0 }).QueueJsonResponse(new { minSell = 5, maxBuy = 4 });

        var response = await PriceTrendTools.PriceTrend(data.Service, new Factory(http), "Multiple Pilot Training Certificate, Tritanium");
        using var result = JsonDocument.Parse(response);
        var items = result.RootElement.GetProperty("items");
        Assert.Equal("no_market_history", items[0].GetProperty("history_status").GetString());
        Assert.Equal("no_orders", items[0].GetProperty("live_status").GetString());
        Assert.Equal(4, items[0].EnumerateObject().Count());
        Assert.DoesNotContain("ERROR", response);
        Assert.Equal("2026-11-28", items[1].GetProperty("data_date").GetString());
        Assert.Equal(4, items[1].GetProperty("vwap_quarter").GetDouble());
        Assert.Equal(25, items[1].GetProperty("buy_now").GetProperty("vs_quarter_pct").GetDouble());
    }

    [Theory]
    [InlineData("{}", "no_market_history")]
    [InlineData("{\"34\":{\"last_data\":\"ERROR: 503\",\"avg_price_week\":12}}", "unavailable")]
    [InlineData("{\"34\":{\"last_data\":400,\"avg_price_week\":12}}", "unavailable")]
    [InlineData("{\"34\":{\"last_data\":\"2026-02-31\",\"avg_price_week\":12}}", "unavailable")]
    [InlineData("", "unavailable")]
    [InlineData(null, "unavailable")]
    public async Task PriceTrend_PreservesLivePricesWithoutHistory(string? history, string status)
    {
        using var data = new FakeSde();
        var handler = new MockHttpMessageHandler();
        using var http = new HttpClient(handler);
        if (history is null) handler.QueueResponse(HttpStatusCode.ServiceUnavailable);
        else if (history.Length == 0) handler.QueueResponse(HttpStatusCode.OK);
        else
        {
            using var document = JsonDocument.Parse(history);
            handler.QueueJsonResponse(document.RootElement);
        }
        handler.QueueJsonResponse(new { minSell = 5, maxBuy = 0 });

        using var result = JsonDocument.Parse(await PriceTrendTools.PriceTrend(data.Service, new Factory(http), "Tritanium"));
        var item = result.RootElement.GetProperty("items")[0];
        Assert.Equal(status, item.GetProperty("history_status").GetString());
        Assert.Equal(5, item.GetProperty("best_sell").GetDouble());
        foreach (var field in new[] { "average", "data_date", "buy_now", "best_buy", "live_status" })
            Assert.False(item.TryGetProperty(field, out _), field);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PriceTrend_SeparatesLiveSidesAndDatesHistoricalComparisons(bool live)
    {
        using var sde = new FakeSde();
        var handler = new MockHttpMessageHandler();
        using var http = new HttpClient(handler);
        handler.QueueJsonResponse(new Dictionary<string, object>
        {
            ["34"] = new { vwap_quarter = 100, avg_price_yesterday = 145, last_data = "2026-11-28" }
        });
        if (live) handler.QueueJsonResponse(new { minSell = 150, maxBuy = 60 });
        else handler.Queue500();

        using var result = JsonDocument.Parse(await PriceTrendTools.PriceTrend(sde.Service, new Factory(http), "Tritanium"));
        var item = result.RootElement.GetProperty("items")[0];
        if (live)
        {
            Assert.Equal(50, item.GetProperty("buy_now").GetProperty("vs_quarter_pct").GetDouble());
            Assert.Equal(-40, item.GetProperty("instant_sell").GetProperty("vs_quarter_pct").GetDouble());
            Assert.Equal("low sell bid", item.GetProperty("instant_sell").GetProperty("verdict").GetString());
        }
        else
        {
            Assert.Equal("unavailable", item.GetProperty("live_status").GetString());
            Assert.False(item.TryGetProperty("instant_sell", out _));
            var history = item.GetProperty("historical_comparison");
            Assert.Equal("2026-11-28", history.GetProperty("data_date").GetString());
            Assert.False(history.GetProperty("comparison").TryGetProperty("verdict", out _));
        }
    }
}
