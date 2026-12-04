using System.Net;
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
        var auth = new EveSsoService(opts, new TokenStore(opts, null), http, NullLogger<EveSsoService>.Instance);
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
        var auth = new EveSsoService(opts, new TokenStore(opts, null), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        handler.QueueJsonResponse(new[] { new { price = 1_000, location_id = 60003760, volume_remain = 200, is_buy_order = true } })
            .QueueJsonResponse(Array.Empty<object>());

        using var result = JsonDocument.Parse(oreValues ? await EconomyTools.Reprocess(data.Service, market, me, "Veldspar", view: EconomyTools.ReprocessView.OreRank)
            : await EconomyTools.Reprocess(data.Service, market, me, "Veldspar", yield: 1));
        var row = Assert.Single(result.RootElement.GetProperty(oreValues ? "ores" : "items").EnumerateArray());
        Assert.Equal(oreValues ? "missing_buy_prices" : "empty", row.GetProperty("status").GetString());
        Assert.True(row.TryGetProperty(oreValues ? "isk_per_m3_raw" : "sell_as_is", out _));
        Assert.False(row.TryGetProperty(oreValues ? "isk_per_m3_reprocessed" : "reprocessed_value", out _));
        Assert.False(row.TryGetProperty(oreValues ? "best" : "better", out _));
        Assert.False(result.RootElement.TryGetProperty("total_best", out _));
    }

    [Theory]
    [InlineData(999, 1, null)]
    [InlineData(998, 1, "insufficient_depth")]
    [InlineData(999, 2, "partial")]
    public async Task ReprocessLotRequiresCompleteDepthAndPricesAcrossBids(int secondBidVolume, int requiredPages, string? status)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.PortionSizes[587] = 1000;
        sde.TypeMaterials[587] = [new(34, 1000)];
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        object Bid(double price, int volume, int minimum = 1) => new
        {
            price, order_id = (long)price, location_id = 60003760, volume_remain = volume, min_volume = minimum, is_buy_order = true
        };
        handler.QueueJsonResponse(new[] { Bid(3, 100), Bid(2, 1000) });
        handler.QueueJsonResponse(new[] { Bid(200, 2000, 2000), Bid(100, 1), Bid(1, secondBidVolume) }, pages: requiredPages);
        if (requiredPages > 1) handler.Queue404();

        using var result = JsonDocument.Parse(await EconomyTools.Reprocess(data.Service, market, null!, "Rifter x1050", yield: 1));
        var row = result.RootElement.GetProperty("items")[0];
        Assert.Equal(2200, row.GetProperty("sell_as_is").GetDouble());
        Assert.Equal(150, row.GetProperty("leftover_proceeds").GetDouble());
        if (status is null)
        {
            Assert.Equal(1249, row.GetProperty("reprocessed_value").GetDouble());
            Assert.Equal("sell", row.GetProperty("better").GetString());
            Assert.Equal(2200, result.RootElement.GetProperty("total_best").GetDouble());
        }
        else
        {
            Assert.Equal(status, row.GetProperty("status").GetString());
            Assert.False(row.TryGetProperty("reprocessed_value", out _));
            Assert.False(row.TryGetProperty("better", out _));
            Assert.False(result.RootElement.TryGetProperty("total_best", out _));
        }
    }

    [Fact]
    public async Task ReprocessLotDoesNotCountSharedBidDepthTwice()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.TypeMaterials[587] = [new(34, 10)];
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        object Bid(int price, int volume) => new { price, location_id = 60003760, volume_remain = volume, is_buy_order = true };
        handler.QueueJsonResponse(new[] { Bid(1, 100) }).QueueJsonResponse(new[] { Bid(2, 100) });

        using var result = JsonDocument.Parse(await EconomyTools.Reprocess(data.Service, market, null!, "Rifter x10,Tritanium x100", yield: 1));
        var root = result.RootElement;
        Assert.Equal("REPROCESS", root.GetProperty("items")[0].GetProperty("better").GetString());
        Assert.Equal(210, root.GetProperty("total_sell_as_is").GetDouble());
        Assert.False(root.TryGetProperty("total_best", out _));
        Assert.Equal("insufficient_depth", root.GetProperty("total_best_status").GetString());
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
        var auth = new EveSsoService(options, new TokenStore(options, null), http, NullLogger<EveSsoService>.Instance);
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
            in_system_class = "hs", in_signature = $"SYS-00{id}", out_signature = $"HUB-00{id}", max_ship_size = "medium", remaining_hours = 7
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
        Assert.Contains("System 1 (hs) sig SYS-001", shortcut.GetProperty("enter").GetString());
        Assert.StartsWith("Thera sig HUB-004 to System 4", shortcut.GetProperty("exit").GetString());
        Assert.Equal("SYS-004", shortcut.GetProperty("arrival_signature").GetString());
    }

    [Theory]
    [InlineData(null, null, 1)]
    [InlineData("max-age=300", -10, 1)]
    [InlineData("max-age=0", 300, 2)]
    [InlineData("no-store", 300, 2)]
    [InlineData(null, 300, 1)]
    [InlineData(null, -10, 2)]
    public async Task WormholeShortcutPagesHonorFeedCachePolicy(string? policy, int? expiresInSeconds, int downloads)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        for (var id = 1; id <= 6; id++)
        {
            sde.Systems[id] = new($"System {id}", 0.9, 1, 1);
            if (id > 1) sde.Gates[id] = id < 6 ? [id - 1, id + 1] : [id - 1];
        }
        sde.Gates[1] = [2];
        sde.Index();
        var signatures = new[] { 1, 2, 5, 6 }.Select(id => new
        {
            id = $"hole-{id}", out_system_name = "Thera", in_system_id = id, in_system_name = $"System {id}"
        }).ToArray();
        var scout = new MockHttpMessageHandler();
        for (var i = 0; i < downloads; i++)
            scout.QueueResponse(HttpStatusCode.OK, signatures, cacheControl: policy,
                expiresIn: expiresInSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scout.BeforeResponse = (_, ct) =>
        {
            started.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        var factory = new Factory(scout);
        Task<string> Read(string? cursor = null) => EconomyTools.WormholeShortcut(data.Service, null!, factory,
            "System 6", "System 1", detail: "/shortcuts", limit: 1, cursor: cursor);

        var firstRead = Read();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var concurrentRead = Read();
        release.SetResult();
        var firstResult = await firstRead;
        Assert.Equal(firstResult, await concurrentRead);
        using var first = JsonDocument.Parse(firstResult);
        using var second = JsonDocument.Parse(await Read(first.RootElement.GetProperty("next_cursor").GetString()));
        Assert.Equal(2, first.RootElement.GetProperty("data")[0].GetProperty("total_jumps").GetInt32());
        Assert.Equal(3, second.RootElement.GetProperty("data")[0].GetProperty("total_jumps").GetInt32());
        Assert.Equal(downloads, scout.Requests.Count);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
