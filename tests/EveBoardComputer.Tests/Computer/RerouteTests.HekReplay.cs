using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests
{
    private const long Deltole = 30002681, Colelie = 30002682, Hek = 30002053;
    private static readonly long[] HekTrip =
        [Dodixie, 30002655, 30002634, 30002641, Deltole, Colelie, 30002048, 30002049, Hek];
    private static readonly DateTime HekDeparture = new(2026, 12, 6, 19, 15, 5, DateTimeKind.Utc);

    [SdeTheory]
    [InlineData(2, true, 19)]
    [InlineData(2, false, 26)]
    [InlineData(3, true, 20)]
    [InlineData(3, false, 25)]
    [InlineData(4, true, 21)]
    public async Task HekHighSecDetoursRespectTheCommittedGate(int index, bool allowNextGate, int jumps)
    {
        var (_, map) = await HekMap();
        var route = HekTrip[index..];
        var detour = Assert.IsType<RouteService.Diversion>(RouteService.Divert(map, route, [new(Hek, Hek, "Hek")],
            new Dictionary<(long System, long Other), int> { [(Deltole, Colelie)] = 3 },
            5 - index, allowNextGate: allowNextGate));
        Assert.Equal(jumps, detour.Path.Count - 1);
        Assert.Equal(default, detour.Security);
        Assert.DoesNotContain(detour.Path.Zip(detour.Path.Skip(1)), edge => edge is (Deltole, Colelie) or (Colelie, Deltole));
    }

    [SdeFact]
    public async Task HekShowsMissingCoverageFiveJumpsOutAndWritesTheCoveredHighSecDetourAtTheFork()
    {
        var (sde, map) = await HekMap();
        using var flight = new Flight(start: HekDeparture, position: Dodixie, map: map, shortest: true, sde: sde);
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        board.UseDemoData();
        await SetHekRoute(flight, map, HekTrip);
        await flight.Log("Autopilot engaged");
        AddDeltoleKills(flight);
        var feed = engine.Killfeed;
        var original = flight.Writes();
        await feed.StepRouteHistoryAsync(default);
        await feed.StepFarRouteHistoryAsync(default);
        await flight.Check();

        Assert.Equal(RouteFeature.DetourCoverage, flight.View()?.Warning?.Reason);
        Assert.Equal("Detour coverage missing.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);
        Assert.Equal(original, flight.Writes());

        await feed.StepFarRouteHistoryAsync(default);
        await feed.StepFarRouteHistoryAsync(default);
        await flight.Check();
        Assert.Equal(RouteFeature.AwaitingFork, flight.View()?.Warning?.Reason);
        Assert.Equal(original, flight.Writes());

        engine.Time.SetUtcNow(HekDeparture.Date.AddHours(19).AddMinutes(17).AddSeconds(22));
        flight.RefreshPosition();
        engine.Pilot.MoveTo(HekTrip[1], () => 5, docked: false);
        await flight.Check();
        Assert.Equal(RouteFeature.DetourCoverage, flight.View()?.Warning?.Reason);
        await feed.StepRouteHistoryAsync(default);
        for (var i = 0; i < 3; i++) await feed.StepFarRouteHistoryAsync(default);
        flight.Accept(10);
        await flight.Check();

        Assert.Equal("Rerouted", flight.View()?.Change?.Title);
        var detour = flight.Route.Watch.Current!.Systems;
        Assert.Equal(20, detour.Count - 1);
        Assert.All(detour, system => Assert.True(Galaxy.IsHighSec(map, system)));
        Assert.DoesNotContain(detour.Zip(detour.Skip(1)), edge => edge is (Deltole, Colelie) or (Colelie, Deltole));
        Assert.Equal(13, WebUiEndpoints.StatusForPage(board).RouteControl?.ExtraJumps);
    }

    [SdeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HekRepeatedTravellerCampSurvivesTheArrivalAndBrakesOnlyWithKnownAutopilot(bool engaged)
    {
        var (sde, map) = await HekMap();
        var arrival = HekDeparture.Date.AddHours(19).AddMinutes(21).AddSeconds(53);
        var logger = new BrakeLogger();
        using var flight = new Flight(start: arrival, position: Deltole, map: map, shortest: true, sde: sde, routeLogger: logger);
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        board.UseDemoData();
        await SetHekRoute(flight, map, HekTrip[4..]);
        AddDeltoleKills(flight);
        var writes = flight.Writes().Length;
        if (engaged)
        {
            await flight.Log("Autopilot engaged");
            flight.Accept(writes);
        }
        await flight.Check();

        Assert.Equal(engaged ? 1 : 0, engine.Alerts.All.Count(alert => alert.RuleId == RouteFeature.CampBrakeStopped));
        Assert.Equal(engaged ? writes * 2 : writes, flight.Writes().Length);
        if (engaged)
            Assert.Contains(logger.Messages, message => message.Contains($"EVE acknowledged {writes} of {writes} waypoint writes."));
        else
            Assert.Contains(logger.Messages, message => message.Contains("Camp brake skipped") && message.Contains("Autopilot unknown"));
        engine.Time.SetUtcNow(arrival.AddSeconds(37));
        flight.RefreshPosition();
        await flight.Check();
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(RouteFeature.CampAhead, phone.Cue?.Title);
        Assert.Equal("likely_camp", phone.Route!.Gates[0].Evidence?.Kind);
        Assert.Equal(3, phone.Route.Gates[0].Evidence?.Kills);
        Assert.Equal(20, phone.Route.Gates[0].Evidence?.SpanMinutes);
        Assert.Equal(engaged ? writes * 2 : writes, flight.Writes().Length);
        Assert.Single(logger.Messages, message => message.Contains(engaged ? "Camp brake confirmed" : "Camp brake skipped"));

        engine.Time.SetUtcNow(HekDeparture.Date.AddHours(19).AddMinutes(46).AddSeconds(52));
        flight.RefreshPosition();
        await flight.Check();
        Assert.Equal("kill", WebUiEndpoints.StatusForPage(board).Route!.Gates[0].State);
    }

    private static async Task<(SdeService Service, SdeLite Map)> HekMap()
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        return (sde, await sde.GetAsync());
    }

    private static async Task SetHekRoute(Flight flight, SdeLite map, long[] path)
    {
        var queue = RouteService.PinWaypoints(map, [.. path], [new(Hek, Hek, "Hek")], null)!;
        flight.Accept(queue.Count);
        await flight.Route.ApplyAsync(new RouteRequest(Hek, Systems: [.. path], WaypointId: Hek,
            AllowInsecureRoute: true), PilotId, default);
        Assert.Equal(path, flight.Route.Watch.Current!.Systems);
    }

    private static void AddDeltoleKills(Flight flight)
    {
        var kills = JsonSerializer.Deserialize<ThreatField.Kill[]>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Computer", "Replay", "hek-20261206.json")))!;
        foreach (var kill in kills.Where(kill => kill.Received <= flight.Engine.Time.GetUtcNow().UtcDateTime))
            flight.Engine.Killfeed.Threats.Add(kill);
    }

    private sealed class BrakeLogger : ILogger<RouteFeature>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
