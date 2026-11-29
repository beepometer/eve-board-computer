using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using EveBoardComputer.Models;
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

    [Fact]
    public async Task FirstThrottleStopsTheRouteAndCoolsDownAllRestEndpoints()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var handler = new Handler(time, (path, n) => n == 1 ? Throttled() : Json("{}"));
        using var http = new HttpClient(handler);
        var zkill = new ZkillClient(http, time);

        var results = await StrategyTools.CheckRouteKillsAsync(zkill, [1L, 2, 3], _ => true, 3, default);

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

        var results = await StrategyTools.CheckRouteKillsAsync(new ZkillClient(http, time), [1L, 2, 3], _ => true, 3, default);

        Assert.Equal(2, handler.Requests);
        Assert.Equal("complete", results[1].Coverage);
        Assert.Equal(0, results[1].KillCount);
        Assert.Equal("throttled", results[2].Coverage);
        Assert.Equal("throttled", results[3].Coverage);
    }

    [Fact]
    public async Task AFullFirstPageMakesBothTotalsLowerBounds()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var page = Enumerable.Range(1, 250).Select(i => new ZkillKill
        {
            KillmailId = i,
            KillmailTime = Now.AddMinutes(-i / 2.0),
            Zkb = new() { TotalValue = 2_000 }
        }).ToList();
        var handler = new Handler(time, (path, n) => Json(JsonSerializer.Serialize(n == 1 ? page.Take(200) : page.Skip(200))));
        using var http = new HttpClient(handler);

        var results = await StrategyTools.CheckRouteKillsAsync(new ZkillClient(http, time), [1L], _ => true, 3, default);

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
        var handler = new Handler(time, (path, n) => path.Contains("/systemID/2/") ? new(HttpStatusCode.NotFound) : Json("[]"));
        using var http = new HttpClient(handler);

        var route = Enumerable.Range(1, 22).Select(id => (long)id);
        var results = await StrategyTools.CheckRouteKillsAsync(new ZkillClient(http, time), route, id => id != 1, 24, default);
        Assert.Equal("skipped", results[1].Coverage);
        Assert.Equal("failed", results[2].Coverage);
        Assert.Equal("complete", results[3].Coverage);
        Assert.Equal("capped", results[22].Coverage);

        var zeroLastHour = new SystemKills();
        foreach (var id in new[] { 1, 2, 22 })
        {
            Assert.Null(results[id].KillCount);
            Assert.Equal("unknown", StrategyTools.RouteRisk(0, [], results[id].Coverage == "complete", zeroLastHour, Now));
        }
        Assert.Equal(0, results[3].KillCount);
        Assert.Equal("quiet", StrategyTools.RouteRisk(0, [], results[3].Coverage == "complete", zeroLastHour, Now));
    }

    [Fact]
    public void OnlyFreshKillsOnTheSameGateCanMakeACurrentCamp()
    {
        ZkillKill Kill(int minutesAgo, long? gate) => new() { KillmailTime = Now.AddMinutes(-minutesAgo), Zkb = new() { LocationId = gate } };
        var pvp = new List<ZkillKill> { Kill(120, 50_000_001), Kill(100, 50_000_001), Kill(5, null) };
        string Risk() => StrategyTools.RouteRisk(pvp.Count, pvp.Where(k => k.Zkb?.LocationId is not null).ToList(), true, null, Now);

        Assert.Equal("some activity", Risk());
        pvp.Add(Kill(4, 50_000_002));
        Assert.Equal("some activity", Risk());
        pvp.Add(Kill(3, 50_000_001));
        Assert.Equal("likely gate camp", Risk());
    }
}
