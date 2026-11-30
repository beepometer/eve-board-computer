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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefiningTools_OmitRefinedValueWhenOutputHasNoBids(bool oreValues)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.TypeMaterials[587] = [new(34, 100)];
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var opts = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(opts, new TokenStore(opts), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.QueueJsonResponse(new[] { new { price = 1_000, location_id = 60003760, volume_remain = 200, is_buy_order = true } })
            .QueueJsonResponse(Array.Empty<object>());

        using var result = JsonDocument.Parse(oreValues ? await EconomyTools.OreValues(data.Service, market, me, "Rifter")
            : await EconomyTools.Reprocess(data.Service, market, me, "Rifter", yield: 1));
        var row = Assert.Single(result.RootElement.GetProperty(oreValues ? "ores" : "items").EnumerateArray());
        Assert.Equal("missing_buy_prices", row.GetProperty("status").GetString());
        Assert.True(row.TryGetProperty(oreValues ? "isk_per_m3_raw" : "sell_as_is", out _));
        Assert.False(row.TryGetProperty(oreValues ? "isk_per_m3_reprocessed" : "reprocessed_value", out _));
        Assert.False(row.TryGetProperty(oreValues ? "best" : "better", out _));
        Assert.False(result.RootElement.TryGetProperty("total_best", out _));
    }
}
