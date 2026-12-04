using System.Net;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class ContractFinderTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();

    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData(false, false, new[] { 1 })]
    [InlineData(false, true, new[] { 1, 2 })]
    [InlineData(true, false, new[] { 1, 3 })]
    public async Task FindAsync_FetchesContentsOnlyForEligiblePickups(bool loggedIn, bool includeLowsec, int[] expected)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        const long jita = 30000142, tama = 30002813, tamaStation = 60000001;
        sde.StationSystem[tamaStation] = tama;
        var (esi, handler) = TestEsiClientFactory.Create();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens") };
        using var http = new HttpClient(new MockHttpMessageHandler());
        var store = new TokenStore(options, null);
        var auth = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        if (loggedIn)
        {
            var pilot = new StoredCharacter(1, "Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow);
            store.Upsert(pilot);
            auth.SeedAccessToken(pilot.CharacterId, "pilot", TimeSpan.FromMinutes(20));
            handler.QueueJsonResponse(new { solar_system_id = jita }, expiresIn: TimeSpan.FromMinutes(1));
        }

        var now = DateTime.UtcNow;
        PublicContract Listing(int id, long pickup) => new()
        {
            ContractId = id, Type = "item_exchange", StartLocationId = pickup, DateIssued = now, DateExpired = now.AddDays(1)
        };
        handler.QueueJsonResponse(new[] { Listing(1, 60003760), Listing(2, tamaStation), Listing(3, 1000000000001) });
        foreach (var _ in expected) handler.QueueJsonResponse(Array.Empty<ContractItem>());
        var universe = new UniverseService(esi, data.Tables, data.Service);
        var me = new CharacterDataService(esi, auth, universe, new SearchService(esi), new MarketService(esi));
        var service = ContractSourcesTests.EsiService(esi, data.Folder, out var cache);

        Task<ContractFinder.Result> Find() => ContractFinder.FindAsync(service, sde, universe, me, new FuzzworkClient(new Factory(http)),
            new(null, 0, "jita", 0, 0, null, includeLowsec, "jita", 5), null, default);
        Assert.False((await Find()).Complete);
        var area = Assert.Single(cache.RequestedAreas());
        await cache.PrefetchAsync(10000002, c => area.Contains(sde, c), default);
        var result = await Find();

        var requests = handler.Requests.Select(r => r.RequestUri!.AbsolutePath)
            .Where(p => p.StartsWith("/contracts/public/items/")).Order();
        Assert.Equal(expected.Select(id => $"/contracts/public/items/{id}"), requests);
        Assert.Equal(expected.Length, result.Listed);
        Assert.Equal(expected.Length, result.Known);
    }

    [Theory]
    [InlineData(null, 88000228L, 88000229L, 0.45)]
    [InlineData("Demo commodity", 88000230L, 88000231L, 0.46)]
    public async Task ContractDeals_SeparatesUnpricedHandInsFromRankedDeals(string? want, long goodsId, long handInId, double security)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        const long jita = 30000142;
        sde.Systems[jita] = sde.Systems[jita] with { Security = security };
        sde.Types[goodsId] = new("Demo commodity", 18, true, 1);
        sde.Types[handInId] = new("Demo hand-in", 18, true, 1);
        sde.Index();

        var (esi, handler) = TestEsiClientFactory.Create();
        var now = DateTime.UtcNow;
        handler.QueueJsonResponse(new[]
        {
            new PublicContract { ContractId = 1, Type = "item_exchange", StartLocationId = 60003760,
                DateIssued = now, DateExpired = now.AddDays(1) },
            new PublicContract { ContractId = 2, Type = "item_exchange", StartLocationId = 60003760,
                Price = 25_000_000, DateIssued = now.AddMinutes(-1), DateExpired = now.AddDays(1) }
        });
        var goods = new ContractItem { TypeId = goodsId, IsIncluded = true, Quantity = 1 };
        handler.QueueJsonResponse(new[] { goods, new ContractItem { TypeId = handInId, Quantity = 2 } });
        handler.QueueJsonResponse(new[] { goods });
        var market = new MockHttpMessageHandler().QueueJsonResponse(new Dictionary<long, object>
        {
            [goodsId] = new { sell = new { percentile = "50000000" }, buy = new { percentile = "40000000" } }
        });
        using var http = new HttpClient(market);
        var login = new SsoOptions { TokenFile = Path.Combine(data.Folder, "tokens") };
        var auth = new EveSsoService(login, new TokenStore(login, null), http, NullLogger<EveSsoService>.Instance);
        var universe = new UniverseService(esi, data.Tables, data.Service);
        var me = new CharacterDataService(esi, auth, universe, new SearchService(esi), new MarketService(esi));
        var service = ContractSourcesTests.EsiService(esi, data.Folder, out var cache);

        await cache.PrefetchAsync(10000002, _ => true, default);
        using var response = JsonDocument.Parse(await ContractTools.ContractDeals(service, data.Service, universe,
            me, new FuzzworkClient(new Factory(http)), want: want, hubs: "jita", limit: 1));

        var ranked = Assert.Single(response.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal(2, ranked.GetProperty("contract_id").GetInt64());
        Assert.Equal(50, ranked.GetProperty("discount_pct").GetDouble());
        Assert.Equal(0.5, ranked.GetProperty("security").GetDouble());
        Assert.False(ranked.TryGetProperty("warnings", out _));
        var unpriced = Assert.Single(response.RootElement.GetProperty("needs_items").EnumerateArray());
        Assert.Equal(1, unpriced.GetProperty("contract_id").GetInt64());
        Assert.Equal("required items unpriced", unpriced.GetProperty("verdict").GetString());
        Assert.Contains("2× Demo hand-in (market value unknown)", unpriced.GetProperty("warnings")[0].GetString());
        foreach (var field in new[] { "parts_value", "discount_pct", "saving", "instant_resale" })
            Assert.False(unpriced.TryGetProperty(field, out _), field);
    }

    [SdeFact]
    public async Task SecurityDisplay_UsesInGameRoundingInADecimalCommaLocale()
    {
        var service = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var sde = await service.GetAsync();
        var egbinger = sde.Systems[sde.ResolveSystem("Egbinger")].Security;
        Assert.InRange(egbinger, 0.001, 0.049);

        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
            Assert.Equal("0.1", Galaxy.DisplaySecurity(egbinger));
            Assert.Equal("0.5", Galaxy.DisplaySecurity(0.45));
            Assert.Equal("0.0", Galaxy.DisplaySecurity(0));
            Assert.Equal("-0.1", Galaxy.DisplaySecurity(-0.1));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    private sealed class Factory(HttpClient http) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => http;
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Forbidden)]
    [InlineData(false, HttpStatusCode.NotFound)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [InlineData(true, HttpStatusCode.NotFound)]
    public async Task ScansLookUpAnInaccessiblePickupOnce(bool tradingBoard, HttpStatusCode status)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        var (esi, handler) = TestEsiClientFactory.Create();
        const long pickup = 1000000000001, region = 10000002;
        var now = DateTimeOffset.UtcNow;
        handler.QueueJsonResponse(Enumerable.Range(1, 2).Select(id => new PublicContract { ContractId = id,
            StartLocationId = pickup, Type = "item_exchange", DateExpired = now.UtcDateTime.AddDays(1) }).ToArray());
        var items = new[] { new ContractItem { TypeId = 587, Quantity = 1, IsIncluded = true } };
        handler.QueueJsonResponse(items).QueueJsonResponse(items);
        var service = ContractSourcesTests.EsiService(esi, data.Folder, out var cache);
        await cache.PrefetchAsync(region, _ => true, default);

        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens") };
        var prices = new MockHttpMessageHandler().QueueJsonResponse(new { });
        using var http = new HttpClient(prices);
        var store = new TokenStore(options, null);
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        var pilot = new StoredCharacter(77, "Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), now);
        store.Upsert(pilot);
        sso.SeedAccessToken(pilot.CharacterId, "pilot", TimeSpan.FromMinutes(20));
        var universe = new UniverseService(esi, data.Tables, data.Service);
        var market = new MarketService(esi);
        var me = new CharacterDataService(esi, sso, universe, new SearchService(esi), market);
        if (tradingBoard) handler.QueueJsonResponse(Array.Empty<object>());
        else handler.QueueJsonResponse(new { solar_system_id = 30000142L });
        handler.QueueResponse(status).QueueResponse(status);

        if (tradingBoard)
        {
            var result = await ContractFinder.OpportunitiesAsync(service, sde, me, market, TradeHubs.Resolve("jita"), region,
                "", null, null, null, pilot, null, default);
            Assert.Equal(2, result.Rows.Count);
            Assert.All(result.Rows, row => Assert.Equal("Access unverified", row.PickupFlag));
        }
        else
        {
            var result = await ContractFinder.FindAsync(service, sde, universe, me, new FuzzworkClient(new Factory(http)),
                new("Rifter", 0, "jita", 0, 0, null, false, "jita", 5), pilot.Name, default);
            Assert.Equal(2, result.Known);
            Assert.Empty(result.Deals);
        }

        var request = Assert.Single(handler.Requests, r => r.RequestUri!.AbsolutePath.TrimEnd('/') == $"/universe/structures/{pickup}");
        Assert.Equal("pilot", request.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task StructureLookups_IsolatePilotsAndRetryFailures()
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(_folder.FullName, "tokens.bin") };
        using var http = new HttpClient();
        var store = new TokenStore(options, null);
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        var alice = new StoredCharacter(1, "Alice", "refresh-alice", [EsiReadScopes.Structure], DateTimeOffset.UtcNow);
        var bob = new StoredCharacter(2, "Bob", "refresh-bob", [EsiReadScopes.Structure], DateTimeOffset.UtcNow);
        store.Upsert(alice);
        store.Upsert(bob);
        sso.SeedAccessToken(alice.CharacterId, "alice", TimeSpan.FromMinutes(20));
        sso.SeedAccessToken(bob.CharacterId, "bob", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, sso, new UniverseService(esi), new SearchService(esi), new MarketService(esi));
        const long id = 1000000000001;
        var structure = new { solar_system_id = 30000142L, name = "Restricted" };

        handler.QueueJsonResponse(structure, expiresIn: TimeSpan.FromMinutes(20))
            .QueueResponse(HttpStatusCode.Forbidden).Queue500().QueueJsonResponse(structure);
        Assert.Equal("Restricted", (await ContractFinder.StructureAsync(me, alice, id, default))?.Name);
        Assert.Null(await ContractFinder.StructureAsync(me, bob, id, default));
        Assert.Null(await ContractFinder.StructureAsync(me, bob, id, default));
        Assert.Equal("Restricted", (await ContractFinder.StructureAsync(me, bob, id, default))?.Name);
        Assert.Equal(new[] { "alice", "bob", "bob", "bob" }, handler.Requests.Select(r => r.Headers.Authorization!.Parameter));
    }
}
