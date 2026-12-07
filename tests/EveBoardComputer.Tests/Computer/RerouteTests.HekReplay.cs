using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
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

    [SdeFact]
    public async Task TorrinosDetourCueLastsUntilRejoiningAtPerimeter()
    {
        var (sde, map) = await HekMap();
        var date = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        var reroutedAt = date.Add(TimeSpan.Parse("19:32:50"));
        (string At, string System)[] jumps =
        [
            ("19:35:10", "Ibura"), ("19:36:17", "Yoma"), ("19:37:47", "Isinokka"), ("19:39:19", "Oipo"),
            ("19:41:32", "Haajinen"), ("19:43:09", "Piak"), ("19:44:50", "Elonaya"), ("19:57:45", "Litiura"),
            ("19:59:13", "Uemisaisen"), ("20:00:50", "Isanamo"), ("20:02:18", "Alikara"), ("20:03:58", "New Caldari"),
            ("20:05:28", "Niyabainen"), ("20:06:56", "Perimeter"), ("20:08:33", "Iyen-Oursta")
        ];
        string[] rest = ["Faurent", "Ambeke", "Crielere", "Rancer", "Miroitem", "Otou", "Hek"];
        long SystemId(string name) => map.SystemByName[name];
        string[] originalSystems = ["Torrinos", .. jumps.Take(10).Select(jump => jump.System), "Sobaseki", "Jita",
            .. jumps.Skip(13).Select(jump => jump.System), .. rest];
        var original = originalSystems.Select(SystemId).ToArray();
        var detour = jumps.Select(jump => jump.System).Prepend("Torrinos").Concat(rest).Select(SystemId).ToArray();
        using var flight = new Flight(start: reroutedAt, position: original[0], map: map, shortest: true, sde: sde);
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        board.UseDemoData();
        await SetHekRoute(flight, map, original);
        await flight.Log("Autopilot disabled");

        // The phone recording contains the route and camp cue. Supply camp kills and coverage through fake feeds.
        var jita = SystemId("Jita");
        var perimeter = SystemId("Perimeter");
        var campGate = map.GatePositions[perimeter].Single(gate => map.GateDestinations[gate.Id] == jita).Id;
        await flight.CampAt(perimeter, campGate);
        engine.Killfeed.DetourCoverageSystems = () => detour;
        await engine.Killfeed.StepRouteHistoryAsync(default);
        for (var i = 0; i < 3; i++) await engine.Killfeed.StepFarRouteHistoryAsync(default);
        flight.Accept(RouteService.PinWaypoints(map, [.. detour], [new(Hek, Hek, "Hek")], null)!.Count);
        await flight.Check();

        Assert.Equal(detour, flight.Route.Watch.Current!.Systems);
        var writes = flight.Writes();
        var routeId = flight.RouteId();
        AssertActiveDetour();
        foreach (var (at, system) in jumps)
        {
            engine.Time.SetUtcNow(date.Add(TimeSpan.Parse(at)));
            flight.RefreshPosition();
            engine.Pilot.MoveTo(SystemId(system), () => 5, docked: false);
            flight.Route.Step();
            if (system is "Perimeter" or "Iyen-Oursta")
            {
                Assert.Null(flight.View()?.Change);
                var status = WebUiEndpoints.StatusForPage(board);
                Assert.NotEqual(RouteFeature.DetourSet, status.Cue?.Title);
                Assert.Null(status.RouteControl);
                Assert.Equal("watching", status.Route?.State);
            }
            else AssertActiveDetour();
        }
        Assert.Equal(writes, flight.Writes());

        void AssertActiveDetour()
        {
            Assert.Equal(routeId, flight.View()?.Change?.StopRouteId);
            var status = WebUiEndpoints.StatusForPage(board);
            Assert.Equal((RouteFeature.DetourSet, "Around Perimeter, +1 jump."), (status.Cue?.Title, status.Cue?.Text));
            Assert.Equal(routeId, status.RouteControl?.StopRouteId);
        }
    }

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
    public async Task HekWithCapFifteenShowsMissingCoverageAndWritesTheCoveredHighSecDetourAtTheFork()
    {
        var (sde, map) = await HekMap();
        using var flight = new Flight(start: HekDeparture, position: Dodixie, map: map, shortest: true, sde: sde);
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        board.UseDemoData();
        var configured = await ComputerTools.ComputerWrite(engine.Get<IBoardComputerView>(), sde, "configure", maxDetourExtraJumps: 15);
        Assert.Contains("MaxDetourExtraJumps", configured);
        Assert.Equal(15, board.Config.MaxDetourExtraJumps);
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

    [SdeFact]
    public async Task HekDefaultDetourCapKeepsTheRouteAndBrakesAtDeltole()
    {
        var (sde, map) = await HekMap();
        var logger = new BrakeLogger();
        using var flight = new Flight(start: HekDeparture, position: Dodixie, map: map, shortest: true, sde: sde, routeLogger: logger);
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        board.UseDemoData();
        await SetHekRoute(flight, map, HekTrip);
        var original = flight.Writes();
        await flight.Log("Autopilot engaged");
        AddDeltoleKills(flight);

        engine.Time.SetUtcNow(HekDeparture.Date.AddHours(19).AddMinutes(17).AddSeconds(22));
        flight.RefreshPosition();
        engine.Pilot.MoveTo(HekTrip[1], () => 5, docked: false);
        await flight.Check();
        var remaining = HekTrip[1..];
        var candidate = Assert.IsType<RouteService.Diversion>(RouteService.Divert(map, remaining, [new(Hek, Hek, "Hek")],
            new Dictionary<(long, long), int> { [(Deltole, Colelie)] = 3 }, 4));
        Assert.Equal(13, candidate.ExtraJumps);
        var feed = engine.Killfeed;
        var coverageSystems = feed.DetourCoverageSystems;
        feed.DetourCoverageSystems = () => candidate.Path;
        await feed.StepRouteHistoryAsync(default);
        for (var i = 0; i < 3; i++) await feed.StepFarRouteHistoryAsync(default);
        feed.DetourCoverageSystems = coverageSystems;
        var camp = Assert.Single(feed.Threats.Camps(engine.Time.GetUtcNow().UtcDateTime),
            c => c.SystemId == Deltole && map.GateDestinations.GetValueOrDefault(c.GateId) == Colelie);
        Assert.True(flight.Route.HasFeedCoverage(remaining.Concat(candidate.Path).Distinct(), Deltole,
            camp.LastKill, camp.Received!.Value, engine.Time.GetUtcNow().UtcDateTime));

        flight.Accept(candidate.Waypoints.Count);
        await flight.Check();
        Assert.Equal(original, flight.Writes());
        Assert.Equal("Detour +13 jumps, over limit.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);

        engine.Time.SetUtcNow(HekDeparture.Date.AddHours(19).AddMinutes(21).AddSeconds(53));
        flight.RefreshPosition();
        foreach (var system in HekTrip[2..5]) engine.Pilot.MoveTo(system, () => 5, docked: false);
        flight.Accept(original.Length);
        await flight.Check();
        Assert.Equal(Deltole, flight.Route.Watch.Current!.Here);
        Assert.Equal(HekTrip[4..], flight.Route.Watch.Current.Systems.Skip(flight.Route.Watch.Current.Index));
        // The first pin was visited in Vylade, so the brake writes just the remaining queue.
        Assert.Equal(original.Concat(original.Skip(1)), flight.Writes());
        Assert.Single(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);
        Assert.Contains(logger.Messages, message => message.Contains("Camp brake confirmed"));
        Assert.True(flight.View()?.Warning?.Braked);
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
