using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Tools;

public sealed class EconomyToolsTests
{
    [Fact]
    public async Task Reprocess_ValuesLeftoversAndRejectsExcessYield()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.PortionSizes[587] = 100;
        sde.TypeMaterials[587] = [new(34, 100)];
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var opts = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(opts, new TokenStore(opts), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        object Bid(double price) => new { price, location_id = 60003760, volume_remain = 200, is_buy_order = true };
        handler.QueueJsonResponse(new[] { Bid(10) }).QueueJsonResponse(new[] { Bid(12) });

        var invalid = await EconomyTools.Reprocess(data.Service, market, me, "Rifter x150", yield: 1.1);
        Assert.StartsWith("Invalid parameter", invalid);
        Assert.Empty(handler.Requests);

        using var result = JsonDocument.Parse(await EconomyTools.Reprocess(data.Service, market, me, "Rifter x150", yield: 1));
        var row = result.RootElement.GetProperty("items")[0];
        Assert.Equal("REPROCESS", row.GetProperty("better").GetString());
        Assert.Equal(1700, row.GetProperty("reprocessed_value").GetDouble());
        Assert.Equal(500, row.GetProperty("leftover_proceeds").GetDouble());
        Assert.Equal(1500, row.GetProperty("sell_as_is").GetDouble());
    }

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
