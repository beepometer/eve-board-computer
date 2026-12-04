using System.Net;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.Tools;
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
        var tokens = new TokenStore(options, null);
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
        Assert.Equal(0, result.Ranked.Single(r => r.Id == 1).CorpsLast90d);
        Assert.Contains(handler.Requests, r => r.RequestUri!.AbsolutePath.Contains("/99/contacts"));
    }

    [Theory]
    [InlineData(null, -5d, 0d)]
    [InlineData("contacts", null, null)]
    [InlineData("target affiliations", -5d, null)]
    [InlineData("own affiliation", -5d, 0d)]
    public async Task PilotIntelDistinguishesUnavailableStandingsFromNeutral(string? failedRead, double? hostileStanding, double? neutralStanding)
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        using var client = esi;
        using var replay = new ReplayEngine(DateTime.UtcNow, new ComputerConfig());
        handler.QueueJsonResponse(new { characters = new[] { new { id = 1, name = "Hostile" }, new { id = 2, name = "Neutral" } } });
        if (failedRead == "target affiliations")
            handler.QueueResponse(HttpStatusCode.ServiceUnavailable);
        else
            handler.QueueJsonResponse(new[] { new { character_id = 1, corporation_id = 10 }, new { character_id = 2, corporation_id = 10 } })
                .QueueJsonResponse(new[] { new { id = 10, name = "Other Corp", category = "corporation" } });
        if (failedRead == "contacts")
            handler.QueueResponse(HttpStatusCode.ServiceUnavailable);
        else
            handler.QueueJsonResponse(new[] { new { contact_id = 1, standing = -5 } });
        if (failedRead == "own affiliation")
            handler.QueueResponse(HttpStatusCode.ServiceUnavailable);
        else
            handler.QueueJsonResponse(new[] { new { character_id = 99, corporation_id = 20 } });
        QueuePublicData(handler, 2);

        var stats = new MockHttpMessageHandler().QueueJsonResponse(new { }).QueueJsonResponse(new { });
        using var zkill = new HttpClient(stats);
        var intel = new MockHttpMessageHandler().QueueJsonResponse(new { }).QueueJsonResponse(new { });
        using var authHttp = new HttpClient();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens") };
        var tokens = new TokenStore(options, null);
        tokens.Upsert(new(99, "My Pilot", "refresh", [.. SsoOptions.DefaultScopes, "esi-characters.read_contacts.v1"], DateTimeOffset.UtcNow));
        var sso = new EveSsoService(options, tokens, authHttp, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(99, "test", TimeSpan.FromMinutes(20));
        var search = new SearchService(esi);
        var me = new CharacterDataService(esi, sso, new UniverseService(esi), search, new MarketService(esi));

        var response = await IntelTools.Pilots(search, new CharacterService(esi), me, new ZkillClient(zkill), data.Service,
            esi, replay.Get<IBoardComputerView>(), new Factory(intel), "Hostile, Neutral", detail: "pilots");

        using var json = JsonDocument.Parse(response);
        var summary = json.RootElement.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("zkill_checked").GetInt32());
        Assert.Equal(hostileStanding < 0 ? 1 : 0, summary.GetProperty("hostile_by_standing").GetInt32());
        Assert.Equal(new[] { hostileStanding, neutralStanding }.Count(s => s is null), summary.GetProperty("standings_unavailable").GetInt32());
        var rows = json.RootElement.GetProperty("data").EnumerateArray();
        AssertStanding(rows.Single(r => r.GetProperty("pilot_id").GetInt32() == 1), hostileStanding);
        AssertStanding(rows.Single(r => r.GetProperty("pilot_id").GetInt32() == 2), neutralStanding);

        static void AssertStanding(JsonElement row, double? expected)
        {
            var standing = row.GetProperty("your_standing");
            if (expected is null)
                Assert.Equal(JsonValueKind.Null, standing.ValueKind);
            else
                Assert.Equal(expected.Value, standing.GetDouble());

            var flags = row.TryGetProperty("flags", out var values)
                ? values.EnumerateArray().Select(f => f.GetString()).ToArray() : [];
            Assert.Equal(expected is null, flags.Contains("standings_unavailable"));
            if (expected < 0)
                Assert.Contains("negative standing -5", flags);
            Assert.Equal(expected < 0 ? 3 : 1, row.GetProperty("score").GetInt32());
        }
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
        var sso = new EveSsoService(options, new TokenStore(options, null), authHttp, NullLogger<EveSsoService>.Instance);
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
        var sso = new EveSsoService(options, new TokenStore(options, null), authHttp, NullLogger<EveSsoService>.Instance);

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
