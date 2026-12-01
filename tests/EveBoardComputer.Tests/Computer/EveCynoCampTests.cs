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
    public async Task ParsesAndCachesPositiveAndNegativeLookupsWithPacingAndRetryAfter()
    {
        var time = new FakeTimeProvider(Start);
        var handler = new MockHttpMessageHandler().QueueJsonResponse(Reports())
            .Queue429(TimeSpan.FromMinutes(10)).QueueJsonResponse(Reports("out_of_date"));
        using var http = new HttpClient(handler);
        var client = new EveCynoCamps(http, time);

        await client.RefreshAsync(["Tama", "Jita"], default);
        await client.RefreshAsync(["Jita", "tama"], default);
        await client.RefreshAsync(["Kedama"], default);
        Assert.Single(handler.Requests);
        var request = handler.LastRequest;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://data.eve-cyno.dev/v1/tool/get_gate_camps", request.RequestUri!.AbsoluteUri);
        Assert.Null(request.Headers.Authorization);
        using var arguments = JsonDocument.Parse(handler.RequestBodies[0]!);
        Assert.Equal(["Tama", "Jita"], arguments.RootElement.GetProperty("system_names").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["likely_camp", "gank"], arguments.RootElement.GetProperty("states").EnumerateArray().Select(e => e.GetString()));

        var camp = Assert.Single(client.Current);
        Assert.Equal(ReplayEngine.Tama, camp.System);
        Assert.Equal(ReplayEngine.Nourvukaiken, camp.Other);
        Assert.Equal(Start, camp.LastKill);
        Assert.Equal(3, camp.Kills);
        Assert.Equal("zKillboard", Assert.Single(camp.Attribution.Sources).Name);
        Assert.Contains("Fenris Creations", camp.Attribution.Notice);

        time.Advance(TimeSpan.FromSeconds(59));
        await client.RefreshAsync(["Jita", "Tama"], default);
        Assert.Single(handler.Requests);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(client.Current);

        var error = await Assert.ThrowsAsync<UpstreamUnavailableException>(() => client.RefreshAsync(["Tama"], default));
        Assert.Equal(TimeSpan.FromMinutes(10), error.RetryAfter);
        time.Advance(TimeSpan.FromMinutes(9));
        await client.RefreshAsync(["Tama", "Kedama"], default);
        Assert.Equal(2, handler.Requests.Count);
        time.Advance(TimeSpan.FromMinutes(1));
        await client.RefreshAsync(["Tama"], default);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Empty(client.Current);
    }

    [Fact]
    public async Task CorroboratesOnlyMatchingRouteGatesAndUsesStandaloneEvidenceOnlyDuringAnOutage()
    {
        var handler = new MockHttpMessageHandler().QueueJsonResponse(Reports());
        using var http = new HttpClient(handler);
        using var replay = new ReplayEngine(Start, new ComputerConfig(), configure: b =>
            b.Services.AddSingleton<IEveCynoCamps>(services => new EveCynoCamps(http, services.GetRequiredService<TimeProvider>())));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var feed = replay.Killfeed;
        var map = replay.Pilot.Now.Sde!;
        RouteWatch.Leg[] legs = [new(0, null, ReplayEngine.Tama, ReplayEngine.Nourvukaiken)];
        feed.WatchedRouteLegs = () => legs;

        await feed.StepAsync(default);
        await feed.StepEveCynoAsync(default);
        Assert.Empty(handler.Requests);

        replay.Feed.BackingOff = true;
        await feed.StepAsync(default);
        await feed.StepEveCynoAsync(default);
        Assert.Single(handler.Requests);
        var fallback = Assert.Single(feed.RouteCamps(legs, map, Start, forActions: true));
        Assert.True(fallback.CynoOnly);
        Assert.Equal("EVE-CYNO reports camp", fallback.Reasons);
        Assert.Equal(ReplayEngine.TamaNourvukaikenGate, fallback.GateId);
        Assert.Empty(feed.RouteCamps([new(0, null, ReplayEngine.Tama, ReplayEngine.Kedama)], map, Start));

        replay.Feed.BackingOff = false;
        await feed.StepAsync(default);
        Assert.Empty(feed.RouteCamps(legs, map, Start));

        // Two distinct victims make a local camp assessment with probability below the automatic threshold.
        for (var i = 1; i <= 2; i++)
            feed.Threats.Add(new(Start, ReplayEngine.Tama, ReplayEngine.TamaNourvukaikenGate, 25,
                "Frigate", false, [], Start) { KillmailId = i, VictimId = i });
        var local = Assert.Single(feed.Threats.Camps(Start));
        var corroborated = Assert.Single(feed.RouteCamps(legs, map, Start));
        Assert.True(corroborated.Probability > local.Probability);
        Assert.Contains("EVE-CYNO reports camp", corroborated.Reasons);
        Assert.Equal(local.Probability, Assert.Single(feed.RouteCamps(legs, map, Start, forActions: true)).Probability);
        var report = Assert.Single(feed.GateReports(legs, map, Start));
        Assert.Equal("Killmails + EVE-CYNO", report.Source);
        Assert.NotNull(report.Attribution);
        replay.Get<SettingsStore>().Update(config => config.EveCynoCamps = false);
        Assert.Null(Assert.Single(feed.GateReports(legs, map, Start)).Attribution);
    }

    private static object Reports(string freshness = "current") => new
    {
        result = new
        {
            data = new
            {
                freshness,
                rows = new[]
                {
                    new { from = "Tama", from_system_id = ReplayEngine.Tama, to_system_id = ReplayEngine.Nourvukaiken,
                        state = "likely_camp", last_kill = Start, ship_kills_60m = 3, pod_kills_60m = 1 }
                }
            }
        },
        attribution = new[] { new { name = "zKillboard", url = "https://zkillboard.com/", license = "R2Z2 API" } }
    };
}
