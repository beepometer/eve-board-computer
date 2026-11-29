using System.Text.Json;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class PriceTrendToolsTests
{
    private sealed class Factory(HttpClient http) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => http;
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
            Assert.False(item.TryGetProperty("instant_sell", out _));
            var history = item.GetProperty("historical_comparison");
            Assert.Equal("2026-11-28", history.GetProperty("data_date").GetString());
            Assert.False(history.GetProperty("comparison").TryGetProperty("verdict", out _));
        }
    }
}
