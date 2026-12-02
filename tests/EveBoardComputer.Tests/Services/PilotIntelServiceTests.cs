using System.Net;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class PilotIntelServiceTests
{
    [Fact]
    public async Task PilotIntelKeepsResultsAfterContactsTimeoutsAndMalformedEnrichment()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        using var client = esi;
        var names = QueuePilots(handler, 3);
        handler.QueueResponse(HttpStatusCode.Forbidden).QueueJsonResponse(Array.Empty<object>());
        handler.Queue500().QueueJsonResponse(Array.Empty<object>());
        QueuePublicData(handler, 2);

        var stats = new MockHttpMessageHandler
        {
            BeforeResponse = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/1/", StringComparison.Ordinal)
                ? Task.FromException(new TaskCanceledException("zKillboard timed out")) : Task.CompletedTask
        };
        stats.QueueJsonResponse(new { })
            .QueueJsonResponse(new { activepvp = new { kills = new { count = (int?)null } } })
            .QueueJsonResponse(new { activepvp = new { kills = new { count = 7 } } });
        using var zkill = new HttpClient(stats);
        var intel = new MockHttpMessageHandler().QueueJsonResponse(new { fc = (object?)null })
            .QueueJsonResponse(new { }).QueueJsonResponse(new { capital_pilot = true });
        using var authHttp = new HttpClient();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens") };
        var tokens = new TokenStore(options);
        var pilot = new StoredCharacter(99, "My Pilot", "refresh", [.. SsoOptions.DefaultScopes, "esi-characters.read_contacts.v1"],
            DateTimeOffset.UtcNow);
        tokens.Upsert(pilot);
        var sso = new EveSsoService(options, tokens, authHttp, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(pilot.CharacterId, "test", TimeSpan.FromMinutes(20));
        var service = Service(data, esi, sso, zkill, intel);

        var result = await service.AssessAsync(names, pilot.Name, [], default);

        Assert.Equal(3, result.Pilots);
        Assert.Equal(1, result.ZkillChecked);
        Assert.Equal(7, result.Ranked.Single(r => r.Id == 3).Kills7d);
        Assert.Contains("capital pilot", result.Ranked.Single(r => r.Id == 3).Behaviour);
        Assert.Equal(0, result.Ranked.Single(r => r.Id == 1).CorpsTotal);
        Assert.Contains(handler.Requests, r => r.RequestUri!.AbsolutePath.Contains("/99/contacts"));
    }

    [Fact]
    public async Task BusyZkillStillCapsEveKillAttemptsAtFifteen()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        using var client = esi;
        var names = QueuePilots(handler, 40);
        QueuePublicData(handler, 40);
        var stats = new MockHttpMessageHandler().Queue429(TimeSpan.FromMinutes(1));
        using var zkill = new HttpClient(stats);
        var intel = new MockHttpMessageHandler();
        for (var i = 0; i < 40; i++) intel.QueueResponse(HttpStatusCode.ServiceUnavailable);
        using var authHttp = new HttpClient();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens") };
        var sso = new EveSsoService(options, new TokenStore(options), authHttp, NullLogger<EveSsoService>.Instance);
        var service = Service(data, esi, sso, zkill, intel);

        var result = await service.AssessAsync(names, null, [], default);

        Assert.Equal(40, result.Pilots);
        Assert.Equal(0, result.ZkillChecked);
        Assert.Single(stats.Requests);
        Assert.Equal(15, intel.Requests.Count);
    }

    [Fact]
    public async Task EveKillEnrichmentPreservesCallerCancellation()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        using var client = esi;
        var names = QueuePilots(handler, 1);
        using var zkill = new HttpClient(new MockHttpMessageHandler().QueueJsonResponse(new { }));
        using var cancellation = new CancellationTokenSource();
        var intel = new MockHttpMessageHandler
        {
            BeforeResponse = (_, ct) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled(ct);
            }
        };
        intel.QueueJsonResponse(new { });
        using var authHttp = new HttpClient();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens") };
        var sso = new EveSsoService(options, new TokenStore(options), authHttp, NullLogger<EveSsoService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service(data, esi, sso, zkill, intel).AssessAsync(names, null, [], cancellation.Token));
        Assert.Equal(2, handler.Requests.Count);
    }

    private static PilotIntelService Service(FakeSde data, EsiClient esi, EveSsoService sso, HttpClient zkill, MockHttpMessageHandler intel)
    {
        var search = new SearchService(esi);
        var me = new CharacterDataService(esi, sso, new UniverseService(esi), search, new MarketService(esi));
        return new(search, new CharacterService(esi), me, new ZkillClient(zkill), data.Service, esi, new Factory(intel));
    }

    private static string QueuePilots(MockHttpMessageHandler handler, int count)
    {
        var characters = Enumerable.Range(1, count).Select(id => new { id, name = $"Pilot {id}" }).ToArray();
        handler.QueueJsonResponse(new { characters }).QueueJsonResponse(Array.Empty<object>());
        return string.Join(", ", characters.Select(p => p.name));
    }

    private static void QueuePublicData(MockHttpMessageHandler handler, int count)
    {
        for (var i = 0; i < count; i++)
            handler.QueueJsonResponse(new { birthday = DateTime.UtcNow.AddYears(-1) }).QueueJsonResponse(Array.Empty<object>());
    }

    private sealed class Factory(MockHttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
