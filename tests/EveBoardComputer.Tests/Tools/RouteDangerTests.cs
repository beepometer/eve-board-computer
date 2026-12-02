using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Tools;

public sealed class RouteDangerTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 22, 0, 0, DateTimeKind.Utc);

    private sealed class Handler(FakeTimeProvider time, Func<string, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Simulate enough time on the wire to cover REST pacing between successive calls.
            time.Advance(TimeSpan.FromSeconds(1));
            return Task.FromResult(respond(request.RequestUri!.AbsolutePath, ++Requests));
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static HttpResponseMessage Throttled()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
        return response;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RiskReportsTheDelayedWindowOfTheCachedKillPage(bool hasUntimedKill)
    {
        const long jita = 30000142, tama = 30002813;
        using var data = new FakeSde(tamaSecurity: 0.0346);
        var (esi, esiHandler) = TestEsiClientFactory.Create();
        esiHandler.QueueJsonResponse(new { route = new[] { jita, tama } }).QueueJsonResponse(Array.Empty<object>());
        var universe = new UniverseService(esi, data.Tables, data.Service);
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var observed = Now.AddMinutes(-3);
        var kills = new[] { 69, 68, 8, 7 }.Select(minutesAgo => new ZkillKill
        {
            KillmailId = minutesAgo, SolarSystemId = tama, KillmailTime = Now.AddMinutes(-minutesAgo),
            Zkb = new() { TotalValue = 1000 }
        });
        if (hasUntimedKill) kills = kills.Append(new ZkillKill { KillmailId = 1, SolarSystemId = tama });
        var handler = new Handler(time, (path, _) =>
        {
            if (!path.Contains("/kills/")) return Json("{}");
            Assert.EndsWith("/pastSeconds/7200/", path);
            var response = Json(JsonSerializer.Serialize(kills));
            response.Headers.Date = observed;
            return response;
        });
        using var http = new HttpClient(handler);
        var zkill = new ZkillClient(http, time);
        var hazard = new HazardPriorService(new HazardPriorStore(data.Folder), new ZkillHazardSource(zkill), time);

        using var json = JsonDocument.Parse(await StrategyTools.RouteDanger(data.Service, new InfrastructureService(esi),
            universe, new SearchService(esi), zkill, hazard, null!, "Jita", "Tama", hours: 1));
        var summary = json.RootElement.GetProperty("summary");
        var row = Assert.Single(json.RootElement.GetProperty("data").EnumerateArray(), r => r.GetProperty("system_id").GetInt64() == tama);
        Assert.Equal(Now.AddMinutes(-8), summary.GetProperty("observed_at").GetDateTime());
        Assert.Equal(Now.AddMinutes(-8), row.GetProperty("observed_at").GetDateTime());
        Assert.Equal(hasUntimedKill ? "partial" : "complete", row.GetProperty("window_coverage").GetString());
        Assert.Equal(hasUntimedKill, row.GetProperty("totals_are_lower_bounds").GetBoolean());
        Assert.Equal(2, row.GetProperty("pvp_kills_window").GetInt32());
        Assert.Equal(2000, row.GetProperty("isk_lost").GetDouble());
        Assert.Equal(0.1, row.GetProperty("security").GetDouble());
    }

    [Fact]
    public async Task FirstThrottleStopsTheRouteAndCoolsDownAllRestEndpoints()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var handler = new Handler(time, (path, n) => n == 1 ? Throttled() : Json("{}"));
        using var http = new HttpClient(handler);
        var zkill = new ZkillClient(http, time);

        var results = await StrategyTools.CheckRouteKillsAsync(zkill, Map(3), [1L, 2, 3], _ => true, 3, default);

        Assert.All(results.Values, r => Assert.Equal("throttled", r.Coverage));
        Assert.Equal(1, handler.Requests);
        var busy = await Assert.ThrowsAsync<ZkillBusyException>(() => zkill.CharacterStatsAsync(10, default));
        Assert.Equal(429, busy.Status);
        Assert.Equal(TimeSpan.FromSeconds(60), busy.RetryAfter);
        time.Advance(TimeSpan.FromSeconds(59));
        busy = await Assert.ThrowsAsync<ZkillBusyException>(() => zkill.SystemActivityAsync(1, default));
        Assert.Equal(TimeSpan.FromSeconds(1), busy.RetryAfter);
        await Assert.ThrowsAsync<ZkillBusyException>(() => zkill.KillsAsync("corporationID/10", default));
        Assert.Equal(1, handler.Requests);

        time.Advance(TimeSpan.FromSeconds(1));
        await zkill.CharacterStatsAsync(10, default);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task RouteRetainsCompletedLookupsWhenTheNextOneIsThrottled()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var handler = new Handler(time, (path, n) => n == 1 ? Json("[]") : Throttled());
        using var http = new HttpClient(handler);

        var results = await StrategyTools.CheckRouteKillsAsync(new ZkillClient(http, time), Map(3), [1L, 2, 3], _ => true, 3, default);

        Assert.Equal(2, handler.Requests);
        Assert.Equal(0, Assert.Single(results.Values, row => row.Coverage == "complete").KillCount);
        Assert.Equal(2, results.Values.Count(row => row.Coverage == "throttled"));
    }

    [Fact]
    public async Task AFullFirstPageMakesBothTotalsLowerBounds()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var page = Enumerable.Range(1, 250).Select(i => new ZkillKill
        {
            KillmailId = i,
            SolarSystemId = 1,
            KillmailTime = Now.AddMinutes(-5 - i / 2.0),
            Zkb = new() { TotalValue = 2_000 }
        }).ToList();
        var handler = new Handler(time, (path, n) => Json(JsonSerializer.Serialize(n == 1 ? page.Take(200) : page.Skip(200))));
        using var http = new HttpClient(handler);

        var results = await StrategyTools.CheckRouteKillsAsync(new ZkillClient(http, time), Map(1), [1L], _ => true, 3, default);

        var result = results[1];
        Assert.Equal("partial", result.Coverage);
        Assert.True(result.TotalsAreLowerBounds);
        Assert.Equal(200, result.KillCount);
        Assert.Equal(400_000d, result.IskLost);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task ALongWindowOnlyReportsQuietWithCompleteCoverage()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var handler = new Handler(time, (path, n) => path.Contains("/constellationID/2/") ? new(HttpStatusCode.NotFound) : Json("[]"));
        using var http = new HttpClient(handler);

        var route = Enumerable.Range(1, 22).Select(id => (long)id);
        var results = await StrategyTools.CheckRouteKillsAsync(new ZkillClient(http, time), Map(22), route, id => id != 1, 24, default);
        Assert.Equal("skipped", results[1].Coverage);
        Assert.Equal("failed", results[2].Coverage);
        Assert.Equal("complete", results[3].Coverage);
        Assert.Equal("capped", results[22].Coverage);

        var zeroLastHour = new SystemKills();
        foreach (var id in new[] { 1, 2, 22 })
        {
            Assert.Null(results[id].KillCount);
            Assert.Equal("unknown", StrategyTools.RouteRisk(0, [], results[id].Coverage == "complete", zeroLastHour));
        }
        Assert.Equal(0, results[3].KillCount);
        Assert.Equal("quiet", StrategyTools.RouteRisk(0, [], results[3].Coverage == "complete", zeroLastHour));
    }

    private static SdeLite Map(int count) => new()
    {
        Systems = Enumerable.Range(1, count).ToDictionary(id => (long)id, id => new SdeSystem(id.ToString(), .5, 1, id))
    };

    [Fact]
    public void OnlyFreshEvidenceOnThePlannedCrossingCanMakeARouteCamp()
    {
        const long arrival = 50_000_001, departure = 50_000_002, offRoute = 50_000_003, unknown = 50_000_004;
        var sde = new SdeLite
        {
            Systems = { [1] = new("Alpha", .5, 1, 1), [2] = new("Bravo", .5, 1, 1),
                [3] = new("Charlie", .5, 1, 1), [4] = new("Delta", .5, 1, 1) },
            GateDestinations = { [arrival] = 1, [departure] = 3, [offRoute] = 4 }
        };
        var leg = Assert.Single(RouteWatch.TravelLegs([1, 2, 3], 0, 2), leg => leg.System == 2);

        var pvp = new List<ZkillKill> { Kill(120, arrival), Kill(100, arrival), Kill(36, offRoute), Kill(35, offRoute) };
        var first = Gates();
        Assert.Equal("some activity", StrategyTools.RouteRisk(pvp.Count, first, true, null));
        Assert.Equal(new(offRoute, "the Delta gate", null, 2, Now.AddMinutes(-35), 35, "likely_camp"),
            Assert.Single(first, gate => !gate.OnCrossing));
        Assert.Equal("gate_kill", Assert.Single(first, gate => gate.OnCrossing).Kind);

        pvp.AddRange([Kill(9, departure), Kill(8, departure), Kill(1, unknown)]);
        var next = Gates();
        Assert.Equal("likely gate camp", StrategyTools.RouteRisk(pvp.Count, next, true, null));
        Assert.Equal(new(departure, "the Charlie gate", "departure", 2, Now.AddMinutes(-8), 8, "likely_camp"),
            Assert.Single(next, gate => gate.Side == "departure"));
        Assert.DoesNotContain(next, gate => gate.Id == unknown);

        StrategyTools.RouteGate[] Gates()
        {
            var coverage = new Dictionary<long, StrategyTools.RouteKills> { [2] = new("complete", new(pvp, false, Now.AddMinutes(-3))) };
            var camps = StrategyTools.RouteGateCamps(sde, coverage);
            Assert.All(camps.Values, camp => Assert.Equal(Now.AddMinutes(-8), camp.Received));
            return StrategyTools.RouteGates(sde, leg, pvp, camps, Now);
        }

        static ZkillKill Kill(int minutesAgo, long gate) => new()
        {
            KillmailId = minutesAgo, Victim = new() { CharacterId = minutesAgo + 100 }, KillmailTime = Now.AddMinutes(-minutesAgo), Zkb = new() { LocationId = gate },
            Attackers = [new() { CharacterId = 42 }]
        };
    }
}
