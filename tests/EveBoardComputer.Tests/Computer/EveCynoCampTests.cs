using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Computer;

public sealed class EveCynoCampTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 15, 30, 0, DateTimeKind.Utc);

    [Fact]
    public async Task RequestsAndCachesRegionsWithPacingAndRetryAfter()
    {
        var time = new FakeTimeProvider(Start);
        var handler = new MockHttpMessageHandler()
            .QueueJsonResponse(Reports("current", (ReplayEngine.Tama, ReplayEngine.Nourvukaiken)))
            .QueueJsonResponse(Reports("current"))
            .Queue429(TimeSpan.FromMinutes(10))
            .QueueJsonResponse(Reports("out_of_date", (ReplayEngine.Tama, ReplayEngine.Nourvukaiken)));
        using var http = new HttpClient(handler);
        var client = new EveCynoCamps(http, time);

        await client.RefreshAsync(["The Citadel", "The Forge"], default);
        await client.RefreshAsync(["The Citadel", "The Forge"], default);
        Assert.Single(handler.Requests);
        var request = handler.LastRequest;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://data.eve-cyno.dev/v1/tool/get_gate_camps", request.RequestUri!.AbsoluteUri);
        Assert.Null(request.Headers.Authorization);
        AssertRegionRequest(handler.RequestBodies[0]!, "The Citadel");

        time.Advance(TimeSpan.FromSeconds(1));
        await client.RefreshAsync(["The Citadel", "The Forge"], default);
        Assert.Equal(2, handler.Requests.Count);
        AssertRegionRequest(handler.RequestBodies[1]!, "The Forge");

        var camp = Assert.Single(client.Current);
        Assert.Equal(ReplayEngine.Tama, camp.System);
        Assert.Equal(ReplayEngine.Nourvukaiken, camp.Other);
        Assert.Equal(Start, camp.LastKill);
        Assert.Equal(3, camp.Kills);
        Assert.Equal("zKillboard", Assert.Single(camp.Attribution.Sources).Name);
        Assert.Contains("Fenris Creations", camp.Attribution.Notice);

        time.Advance(TimeSpan.FromSeconds(58));
        await client.RefreshAsync(["the forge", "the citadel"], default);
        Assert.Equal(2, handler.Requests.Count);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(camp, Assert.Single(client.Current));

        var error = await Assert.ThrowsAsync<UpstreamUnavailableException>(() => client.RefreshAsync(["The Forge", "The Citadel"], default));
        Assert.Equal(TimeSpan.FromMinutes(10), error.RetryAfter);
        AssertRegionRequest(handler.RequestBodies[2]!, "The Citadel");
        time.Advance(TimeSpan.FromMinutes(9));
        await client.RefreshAsync(["The Forge", "The Citadel"], default);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Empty(client.Current);
        time.Advance(TimeSpan.FromMinutes(1));
        await client.RefreshAsync(["The Forge", "The Citadel"], default);
        Assert.Equal(4, handler.Requests.Count);
        AssertRegionRequest(handler.RequestBodies[3]!, "The Forge");
        Assert.Empty(client.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRefreshesRotateRegionsAndOldCampsExpire(bool transportFailure)
    {
        string[] regions = ["The Citadel", "The Forge", "Lonetrek"];
        var time = new FakeTimeProvider(Start);
        var handler = new MockHttpMessageHandler()
            .QueueJsonResponse(Reports("current", (ReplayEngine.Tama, ReplayEngine.Nourvukaiken)));
        using var http = new HttpClient(handler);
        var client = new EveCynoCamps(http, time);
        await client.RefreshAsync(regions, default);
        Assert.Single(client.Current);

        if (transportFailure) handler.BeforeResponse = (_, _) => throw new HttpRequestException("Simulated transport failure");
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            handler.Queue500();
            if (transportFailure) await Assert.ThrowsAsync<HttpRequestException>(() => client.RefreshAsync(regions, default));
            else await Assert.ThrowsAsync<UpstreamUnavailableException>(() => client.RefreshAsync(regions, default));
            AssertRegionRequest(handler.RequestBodies[^1]!, regions[attempt % regions.Length]);
            if (attempt == 1) Assert.Single(client.Current);
        }
        Assert.Empty(client.Current);
    }

    [Fact]
    public async Task LastWatchedRegionKeepsItsCampUntilTheNextRefresh()
    {
        var regions = Enumerable.Range(1, 13).Select(i => $"Region {i}").ToArray();
        var interval = TimeSpan.FromSeconds(5);
        var time = new FakeTimeProvider(Start);
        var handler = new MockHttpMessageHandler();
        using var http = new HttpClient(handler);
        var client = new EveCynoCamps(http, time);

        foreach (var region in regions)
        {
            handler.QueueJsonResponse(region == regions[^1]
                ? Reports("current", (ReplayEngine.Tama, ReplayEngine.Nourvukaiken))
                : Reports("current"));
            await client.RefreshAsync(regions, default);
            AssertRegionRequest(handler.RequestBodies[^1]!, region);
            time.Advance(interval);
        }
        var camp = Assert.Single(client.Current);
        Assert.Equal(ReplayEngine.Tama, camp.System);

        foreach (var region in regions)
        {
            Assert.Equal(camp, Assert.Single(client.Current));
            handler.QueueJsonResponse(Reports("current"));
            await client.RefreshAsync(regions, default);
            AssertRegionRequest(handler.RequestBodies[^1]!, region);
            time.Advance(interval);
        }
        Assert.Empty(client.Current);
        Assert.Equal(2 * regions.Length, handler.Requests.Count);
    }

    [Fact]
    public async Task RequestsWatchedRegionsAndAppliesOnlyMatchingRouteGates()
    {
        var handler = new MockHttpMessageHandler().QueueJsonResponse(Reports("current",
            (ReplayEngine.Tama, ReplayEngine.Nourvukaiken), (ReplayEngine.Nourvukaiken, ReplayEngine.Tama)));
        using var http = new HttpClient(handler);
        using var replay = new ReplayEngine(Start, new ComputerConfig(), configure: b =>
            b.Services.AddSingleton<IEveCynoCamps>(services => new EveCynoCamps(http, services.GetRequiredService<TimeProvider>())));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feed = replay.Killfeed;
        var map = replay.Pilot.Now.Sde!;
        map.RegionNames[map.Systems[ReplayEngine.Tama].RegionId] = "Lonetrek";
        const long reverseGate = 1;
        map.GateDestinations[reverseGate] = ReplayEngine.Tama;
        map.GatePositions[ReplayEngine.Nourvukaiken] = [new(reverseGate, 0, 0, 0)];
        RouteWatch.Leg[] legs = [new(0, null, ReplayEngine.Tama, ReplayEngine.Nourvukaiken)];
        feed.WatchedRouteLegs = () => legs;

        await feed.StepAsync(default);
        await feed.StepEveCynoAsync(default);
        Assert.Empty(handler.Requests);

        replay.Feed.BackingOff = true;
        await feed.StepAsync(default);
        await feed.StepEveCynoAsync(default);
        Assert.Single(handler.Requests);
        AssertRegionRequest(handler.RequestBodies[0]!, "Lonetrek");
        var fallback = Assert.Single(feed.RouteCamps(legs, map, Start));
        Assert.True(fallback.Actionable);
        Assert.True(fallback.Evidence.CynoOnly);
        Assert.Equal("EVE-CYNO reports camp", fallback.Evidence.Reasons);
        Assert.Equal(ReplayEngine.TamaNourvukaikenGate, fallback.Evidence.GateId);
        Assert.Empty(feed.RouteCamps(legs, map, Start.AddMinutes(20)));
        Assert.Empty(feed.RouteCamps([new(0, null, ReplayEngine.Tama, ReplayEngine.Kedama)], map, Start));
        var reverse = Assert.Single(feed.RouteCamps([new(0, null, ReplayEngine.Nourvukaiken, ReplayEngine.Tama)], map, Start));
        Assert.Equal(reverseGate, reverse.Evidence.GateId);
        Assert.Single(handler.Requests);

        replay.Feed.BackingOff = false;
        await feed.StepAsync(default);
        Assert.Empty(feed.RouteCamps(legs, map, Start));

        // Two distinct victims make a local camp assessment with probability below the automatic threshold.
        for (var i = 1; i <= 2; i++)
            feed.Threats.Add(new(Start, ReplayEngine.Tama, ReplayEngine.TamaNourvukaikenGate, 25,
                "Frigate", false, [], Start) { KillmailId = i, VictimId = i });
        var local = Assert.Single(feed.Threats.Camps(Start));
        var corroborated = Assert.Single(feed.RouteCamps(legs, map, Start));
        Assert.False(corroborated.Actionable);
        Assert.Equal(local.Probability, corroborated.Evidence.Probability);
        Assert.Contains("EVE-CYNO reports camp", corroborated.Evidence.Reasons);
        var report = Assert.Single(feed.GateReports(legs, map, Start));
        Assert.Equal("possible_camp", report.Kind);
        Assert.Equal("Killmails + EVE-CYNO", report.Source);
        Assert.NotNull(report.Attribution);
        replay.Get<SettingsStore>().Update(config => config.EveCynoCamps = false);
        Assert.Null(Assert.Single(feed.GateReports(legs, map, Start)).Attribution);
    }

    private static void AssertRegionRequest(string body, string region)
    {
        using var arguments = JsonDocument.Parse(body);
        var payload = arguments.RootElement;
        Assert.Equal(2, payload.EnumerateObject().Count());
        Assert.Equal(region, payload.GetProperty("region_name").GetString());
        Assert.Equal(["likely_camp", "gank"], payload.GetProperty("states").EnumerateArray().Select(e => e.GetString()));
    }

    private static object Reports(string freshness, params (long From, long To)[] gates) => new
    {
        result = new
        {
            data = new
            {
                freshness,
                rows = gates.Select(gate => new
                {
                    from_system_id = gate.From,
                    to_system_id = gate.To,
                    state = "likely_camp",
                    last_kill = Start,
                    ship_kills_60m = 3,
                    pod_kills_60m = 1
                }).ToArray()
            }
        },
        attribution = new[] { new { name = "zKillboard", url = "https://zkillboard.com/", license = "R2Z2 API" } }
    };
}
