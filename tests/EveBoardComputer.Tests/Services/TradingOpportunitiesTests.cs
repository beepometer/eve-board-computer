using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class TradingOpportunitiesTests
{
    [Fact]
    public void Pricing_RequiresFreshCompleteDepthForTheWholeQuantity()
    {
        var now = DateTimeOffset.UtcNow;
        var quote = new MarketQuotes.Quote([], [
            new() { Price = 100, VolumeRemain = 2 },
            new() { Price = 50, VolumeRemain = 8, MinVolume = 3 }
        ], "complete", now.AddMinutes(-2), now.AddMinutes(3));

        Assert.Equal(350, TradingOpportunities.Sell(quote, 5));
        Assert.Null(TradingOpportunities.Sell(quote, 3));
        Assert.Null(TradingOpportunities.Sell(quote, 11));
        Assert.Null(TradingOpportunities.Sell(quote with { Coverage = "partial" }, 5));
        Assert.Null(TradingOpportunities.Sell(quote with { FreshUntil = now.AddMinutes(-1) }, 5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HaulFreshnessEndsAtTheFirstSupportingOrderExpiry(bool saved)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddMinutes(1);
        var origin = TradeHubs.Resolve("amarr");
        var destination = TradeHubs.Resolve("jita");
        var pilot = new StoredCharacter(90000001, "Test Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), now);
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        using var client = esi;
        using var replay = new ReplayEngine(now.UtcDateTime, new ComputerConfig(), esi,
            configure: b => b.Services.AddSingleton(data.Service));
        replay.Get<TokenStore>().Upsert(pilot);
        replay.Get<EveSsoService>().SeedAccessToken(pilot.CharacterId, "test", TimeSpan.FromMinutes(20));
        handler.QueueJsonResponse(new { skills = Array.Empty<object>() }, expiresIn: TimeSpan.FromMinutes(5));
        handler.QueueJsonResponse(new[]
        {
            new MarketOrder { OrderId = 1, LocationId = origin.StationId, Price = 5, VolumeRemain = 2,
                Issued = expires.UtcDateTime.AddDays(-1).AddMinutes(1), Duration = 1 }
        }, expiresIn: TimeSpan.FromMinutes(5));
        handler.QueueJsonResponse(new[]
        {
            new MarketOrder { OrderId = 2, LocationId = destination.StationId, Price = 10, VolumeRemain = 2,
                IsBuyOrder = true, Issued = expires.UtcDateTime.AddDays(-1), Duration = 1 }
        }, expiresIn: TimeSpan.FromMinutes(5));
        var plan = saved ? new HaulBoardRoute(origin.Key, destination.Key, 34, 2) : null;

        var result = await replay.Get<TradingOpportunities>().HaulAsync("Tritanium", origin, destination, 100,
            1, 0, pilot, default, plan);

        var row = Assert.Single(result.Rows);
        Assert.Equal(2, row.Units);
        Assert.Equal(2, row.SellDepth);
        Assert.Equal(expires, row.Books.FreshUntil);
        Assert.Null(row.Books.State(now));
        Assert.Equal("Stale", row.Books.State(expires));
    }

    [Fact]
    public async Task ContractResale_UsesAllContentsPagesAndKeepsLosses()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        var now = DateTime.UtcNow;
        var (esi, handler) = TestEsiClientFactory.Create();
        var market = new MarketService(esi);
        var login = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient();
        var sso = new EveSsoService(login, new TokenStore(login, null), http, NullLogger<EveSsoService>.Instance);
        var me = new CharacterDataService(esi, sso, new UniverseService(esi, data.Tables, data.Service),
            new SearchService(esi), market);
        var contracts = ContractSourcesTests.EsiService(esi, data.Folder, out var cache);

        handler.QueueJsonResponse(new[] { new
        {
            contract_id = 22, type = "item_exchange", start_location_id = 60003760,
            price = 190, date_issued = now.AddMinutes(-10), date_expired = now.AddHours(1)
        } }, expiresIn: TimeSpan.FromMinutes(10));
        handler.QueueJsonResponse(new[] { new { record_id = 1, type_id = 34, quantity = 1, is_included = true } }, pages: 2);
        handler.QueueJsonResponse(new[] { new { record_id = 2, type_id = 34, quantity = 1, is_included = true } }, pages: 2);
        handler.QueueJsonResponse(new[]
        {
            new { order_id = 1, location_id = 60003760, price = 120, volume_remain = 1, is_buy_order = false },
            new { order_id = 2, location_id = 60003760, price = 130, volume_remain = 1, is_buy_order = false },
            new { order_id = 3, location_id = 60003760, price = 100, volume_remain = 1, is_buy_order = true },
            new { order_id = 4, location_id = 60003760, price = 40, volume_remain = 1, is_buy_order = true }
        }, expiresIn: TimeSpan.FromMinutes(3));

        var hub = TradeHubs.Resolve("jita");
        await cache.PrefetchAsync(hub.RegionId, _ => true, default);
        var result = await ContractFinder.OpportunitiesAsync(contracts, sde, me, market,
            hub, hub.RegionId, "Tritanium", null, null, 0.05, null, null, default);

        var row = Assert.Single(result.Rows);
        Assert.Equal("2× Tritanium", row.Contents);
        Assert.Equal(250, row.Parts);
        Assert.Equal(24, row.Discount);
        Assert.Equal(-57, row.Resale);
        Assert.Equal("1/1 checked", result.Coverage);
        Assert.Contains(handler.Requests, r => r.RequestUri!.PathAndQuery.Contains("/contracts/public/items/22?page=2"));
    }

    [Fact]
    public async Task Refining_UsesWholePortionsAndKeepsTheRemainder()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.PortionSizes[123] = 100;
        sde.TypeMaterials[123] = [new(34, 200)];
        var result = Reprocessing.Refine(sde, 123, 289, 0.72);
        Assert.Equal(89, result.Leftover);
        Assert.Equal((34L, 288L), Assert.Single(result.Outputs));
    }
}
