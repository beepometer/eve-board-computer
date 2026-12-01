using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Services;

public sealed class KillboardTransportTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private const long Tama = 30002813;

    [Fact]
    public async Task EveKillUsesThePublicCursorAndReadsEsiEvidence()
    {
        const string json = """
            {"latest":44,"data":[{"seq":44,"killmail_id":123,"killmail_hash":"hash","data":{
                "killmail_id":123,"killmail_time":"2026-11-30T11:59:00Z","solar_system_id":30002813,
                "victim":{"ship_type_id":587,"position":{"x":1,"y":2,"z":3}},
                "attackers":[{"character_id":90000001,"corporation_id":98000001}]
            }}]}
            """;
        using var client = new HttpClient(new Handler(uri =>
        {
            Assert.Equal("https://api.eve-kill.com/api/feed/poll?after=43&limit=100", uri.AbsoluteUri);
            return Json(json);
        }));
        var feed = new EveKillFeed(client, new FakeTimeProvider(Now));
        var page = await feed.PollAsync(43, default);

        Assert.Equal(44, page.Head);
        var entry = Assert.Single(page.Entries);
        Assert.Equal(44, entry.Sequence);
        var kill = Assert.IsType<LiveKill>(entry.Kill);
        Assert.Equal(123, kill.KillmailId);
        Assert.Equal(Tama, kill.Esi!.SolarSystemId);
        Assert.Equal(new KillPosition(1, 2, 3), kill.Esi.Victim?.Position);
        Assert.False(kill.Zkb!.Npc);
    }

    [Fact]
    public async Task HistoryRejectsStaleCacheAndFiltersTheVerifiedWindow()
    {
        const long constellation = 20000180, neighbour = 30002806;
        var systems = new HashSet<long> { Tama, neighbour };
        var time = new FakeTimeProvider(Now);
        var calls = 0;
        using var client = new HttpClient(new Handler(uri =>
        {
            Assert.Equal($"https://zkillboard.com/api/constellationID/{constellation}/pastSeconds/7200/page/1/", uri.AbsoluteUri);
            var response = Json(JsonSerializer.Serialize(new[]
            {
                Mail(1, -5, Tama), Mail(2, -9, neighbour), Mail(3, -14, Tama)
            }));
            response.Headers.Date = time.GetUtcNow();
            response.Headers.CacheControl = new() { MaxAge = TimeSpan.FromHours(1) };
            response.Content.Headers.Expires = time.GetUtcNow().AddMinutes(calls++ == 0 ? 55 : 60);
            return response;
        }));
        var zkill = new ZkillClient(client, time);
        var from = Now.AddMinutes(-12);
        var through = Now.AddMinutes(-6);
        Assert.Null(await zkill.FetchAsync(constellation, systems, from, through, default));
        time.Advance(TimeSpan.FromSeconds(1));
        var window = await zkill.FetchAsync(constellation, systems, from, through, default);

        var kill = Assert.Single(window!);
        Assert.Equal(2, kill.KillmailId);
        Assert.Equal(587, kill.Esi!.Victim!.ShipTypeId);
        Assert.Equal(neighbour, kill.Esi.SolarSystemId);

        static ZkillKill Mail(long id, int minutes, long system) => new()
        {
            KillmailId = id, SolarSystemId = system, KillmailTime = Now.AddMinutes(minutes),
            Victim = new() { ShipTypeId = 587 }
        };
    }

    [Fact]
    public async Task EveKillReportsRetryAfterForThrottling()
    {
        var time = new FakeTimeProvider(Now);
        using var client = new HttpClient(new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(Now.AddSeconds(90));
            return response;
        }));
        var feed = new EveKillFeed(client, time);

        var failure = await Assert.ThrowsAsync<UpstreamUnavailableException>(() => feed.PollAsync(43, default));
        Assert.Equal(TimeSpan.FromSeconds(90), failure.RetryAfter);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request.RequestUri!));
    }
}
