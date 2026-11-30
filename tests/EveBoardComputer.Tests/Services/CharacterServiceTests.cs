using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using Microsoft.Extensions.Logging.Abstractions;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tests.Services;

public class CharacterServiceTests
{
    private readonly CharacterService _svc;
    private readonly MockHttpMessageHandler _handler;

    public CharacterServiceTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new CharacterService(client);
    }

    [Fact]
    public async Task CurrentShipResolvesHullWithoutANameInTheTrackingMapOrFreshCacheWindow()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(data.Folder, "tokens.bin") };
        var pilot = new StoredCharacter(90000001, "Demo Pilot", "refresh", SsoOptions.DefaultScopes.ToList(), DateTimeOffset.UtcNow);
        var tokens = new TokenStore(options);
        tokens.Upsert(pilot);
        using var http = new HttpClient();
        var sso = new EveSsoService(options, tokens, http, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(pilot.CharacterId, "test", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, sso, new UniverseService(esi, data.Tables, data.Service),
            new SearchService(esi), new MarketService(esi));

        handler.QueueJsonResponse(new { ship_type_id = 34317, ship_item_id = 1, ship_name = "" }, expiresIn: TimeSpan.FromMinutes(-1));
        handler.QueueJsonResponse(new[] { new { id = 34317, name = "Confessor", category = "inventory_type" } });
        Assert.Equal("Confessor", await me.CurrentShipAsync(pilot, null, default));
        Assert.Contains(handler.Requests, request => request.RequestUri!.AbsolutePath.Contains($"/characters/{pilot.CharacterId}/ship"));
        Assert.Contains(handler.Requests, request => request.RequestUri!.AbsolutePath.Contains("/universe/names"));
    }

    [Fact]
    public async Task GetCharacterAsync_ReturnsCharacterInfo()
    {
        var character = new
        {
            name = "Demo Pilot",
            birthday = "2010-03-15T00:00:00Z",
            corporation_id = 98000001,
            description = "Demo character"
        };
        _handler.QueueJsonResponse(character);

        var result = await _svc.GetCharacterAsync(12345);

        Assert.NotNull(result);
        Assert.Equal("Demo Pilot", result.Name);
    }

    [Fact]
    public async Task GetCorporationAsync_ReturnsCorporationInfo()
    {
        var corp = new
        {
            name = "C C P",
            ticker = "CCP",
            member_count = 50,
            ceo_id = 12345L
        };
        _handler.QueueJsonResponse(corp);

        var result = await _svc.GetCorporationAsync(98000001);

        Assert.NotNull(result);
        Assert.Equal("C C P", result.Name);
        Assert.Equal("CCP", result.Ticker);
    }

    [Fact]
    public async Task GetAlliancesAsync_ReturnsAllianceIds()
    {
        _handler.QueueJsonResponse(new[] { 99000001L, 99000002L });

        var result = await _svc.GetAlliancesAsync();

        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task GetAllianceAsync_ReturnsAllianceInfo()
    {
        var alliance = new
        {
            name = "Goonswarm Federation",
            ticker = "CONDI",
            date_founded = "2010-06-01T00:00:00Z",
            executor_corporation_id = 98000001
        };
        _handler.QueueJsonResponse(alliance);

        var result = await _svc.GetAllianceAsync(99000001);

        Assert.NotNull(result);
        Assert.Equal("Goonswarm Federation", result.Name);
    }

    [Fact]
    public async Task GetAffiliationsAsync_PostsCharacterIdsAndReturnsResult()
    {
        var affiliations = new[]
        {
            new { character_id = 123L, corporation_id = 456L, alliance_id = 789L }
        };
        _handler.QueueJsonResponse(affiliations);

        var result = await _svc.GetAffiliationsAsync(new List<long> { 123 });

        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal(HttpMethod.Post, _handler.LastRequest.Method);
    }

    [Fact]
    public async Task GetAllianceCorporationsAsync_ReturnsCorporationIds()
    {
        _handler.QueueJsonResponse(new[] { 98000001L, 98000002L, 98000003L });

        var result = await _svc.GetAllianceCorporationsAsync(99000001);

        Assert.NotNull(result);
        Assert.Equal(3, result.Count);
    }
}
