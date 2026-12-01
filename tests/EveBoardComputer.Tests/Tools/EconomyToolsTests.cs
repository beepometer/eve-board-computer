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
        sde.Groups[999] = new("Ore", 25);
        sde.Types[1230] = new("Veldspar", 999, true, 1);
        sde.TypeMaterials[1230] = [new(34, 100)];
        sde.Index();
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var opts = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(opts, new TokenStore(opts), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.QueueJsonResponse(new[] { new { price = 1_000, location_id = 60003760, volume_remain = 200, is_buy_order = true } })
            .QueueJsonResponse(Array.Empty<object>());

        using var result = JsonDocument.Parse(oreValues ? await EconomyTools.Reprocess(data.Service, market, me, "Veldspar", view: EconomyTools.ReprocessView.OreRank)
            : await EconomyTools.Reprocess(data.Service, market, me, "Veldspar", yield: 1));
        var row = Assert.Single(result.RootElement.GetProperty(oreValues ? "ores" : "items").EnumerateArray());
        Assert.Equal("missing_buy_prices", row.GetProperty("status").GetString());
        Assert.True(row.TryGetProperty(oreValues ? "isk_per_m3_raw" : "sell_as_is", out _));
        Assert.False(row.TryGetProperty(oreValues ? "isk_per_m3_reprocessed" : "reprocessed_value", out _));
        Assert.False(row.TryGetProperty(oreValues ? "best" : "better", out _));
        Assert.False(result.RootElement.TryGetProperty("total_best", out _));
    }

    [Theory]
    [InlineData("Tritanium x0")]
    [InlineData("Tritanium x-2")]
    [InlineData("-2x Tritanium")]
    [InlineData("Tritanium\t0")]
    [InlineData("[Rifter, Demo]\nTritanium x0")]
    public async Task ReprocessRejectsExplicitNonpositiveQuantities(string items)
    {
        using var data = new FakeSde();
        var error = await EconomyTools.Reprocess(data.Service, null!, null!, items, yield: 0.5);
        Assert.Contains("quantity", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("items", error);
    }

    [Fact]
    public async Task OreValuesReportsNonOreAndMissesAndRefiningReportsIncompletePortions()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Groups[999] = new("Ore", 25);
        sde.Types[1230] = new("Veldspar", 999, true, 1);
        sde.TypeMaterials[1230] = [new(34, 100)];
        sde.PortionSizes[1230] = 100;
        sde.Index();
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var options = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var auth = new EveSsoService(options, new TokenStore(options), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        using var rejected = JsonDocument.Parse(await EconomyTools.Reprocess(data.Service, market, me, "Tritanium,Veldsapr", view: EconomyTools.ReprocessView.OreRank));
        Assert.Empty(rejected.RootElement.GetProperty("ores").EnumerateArray());
        Assert.Equal("Tritanium", rejected.RootElement.GetProperty("non_ore")[0].GetString());
        Assert.Equal("Veldsapr", rejected.RootElement.GetProperty("unresolved")[0].GetString());
        Assert.Empty(handler.Requests);

        object Bid() => new { price = 10, location_id = 60003760, volume_remain = 200, is_buy_order = true };
        handler.QueueJsonResponse(new[] { Bid() }).QueueJsonResponse(new[] { Bid() });
        using var result = JsonDocument.Parse(await EconomyTools.Reprocess(data.Service, market, me, "Veldspar,Tritanium,Veldsapr", yield: 0.5));
        var rows = result.RootElement.GetProperty("items").EnumerateArray().ToDictionary(r => r.GetProperty("item").GetString()!);
        Assert.Equal("insufficient_quantity", rows["Veldspar"].GetProperty("refining_status").GetString());
        Assert.Equal(100, rows["Veldspar"].GetProperty("portion_size").GetInt64());
        Assert.Equal(1, rows["Veldspar"].GetProperty("leftover").GetInt64());
        Assert.Equal("no_recipe", rows["Tritanium"].GetProperty("refining_status").GetString());
        Assert.Equal("Veldsapr", result.RootElement.GetProperty("unknown")[0].GetString());

        handler.QueueJsonResponse(new[] { Bid() }).QueueJsonResponse(new[] { Bid() });
        using var rank = JsonDocument.Parse(await EconomyTools.Reprocess(data.Service, market, me, "Veldspar",
            yield: 0.5, view: EconomyTools.ReprocessView.OreRank));
        var ranked = Assert.Single(rank.RootElement.GetProperty("ores").EnumerateArray());
        Assert.Equal(10, ranked.GetProperty("isk_per_m3_raw").GetDouble());
        Assert.Equal(5, ranked.GetProperty("isk_per_m3_reprocessed").GetDouble());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WormholeShortcutsRequirePositiveSavingsAgainstTheGateRoute(bool directRoute)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        for (var id = 1; id <= 4; id++)
            sde.Systems[id] = new($"System {id}", 0.9, 1, 1);
        sde.Gates[1] = [2];
        sde.Gates[2] = [1, 3];
        sde.Gates[3] = directRoute ? [2, 4] : [2];
        sde.Gates[4] = directRoute ? [3] : [];
        sde.Index();
        var scout = new MockHttpMessageHandler().QueueJsonResponse(new[] { 1, 2, 4 }.Select(id => new
        {
            id = $"hole-{id}", out_system_name = "Thera", in_system_id = id, in_system_name = $"System {id}",
            in_system_class = "hs", in_signature = $"SIG-00{id}", max_ship_size = "medium", remaining_hours = 7
        }).ToArray());
        using var result = JsonDocument.Parse(await EconomyTools.WormholeShortcut(
            data.Service, null!, new Factory(scout), "System 4", "System 1", highSecOnly: true));
        var root = result.RootElement;
        var shortcuts = root.GetProperty("shortcuts").EnumerateArray();

        if (!directRoute)
        {
            Assert.Empty(shortcuts);
            Assert.Equal("No stargate route to compare.", root.GetProperty("note").GetString());
            return;
        }

        Assert.Equal(3, root.GetProperty("gate_route_jumps").GetInt32());
        var shortcut = Assert.Single(shortcuts);
        Assert.Equal(2, shortcut.GetProperty("total_jumps").GetInt32());
        Assert.Equal(1, shortcut.GetProperty("saves").GetInt32());
        Assert.StartsWith("System 1", shortcut.GetProperty("enter").GetString());
        Assert.StartsWith("System 4", shortcut.GetProperty("exit").GetString());
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
