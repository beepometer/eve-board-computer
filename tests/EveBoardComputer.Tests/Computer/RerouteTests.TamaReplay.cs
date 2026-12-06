using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests
{
    private const long Dodixie = 30002659, Nourvukaiken = 30001376, Tama = 30002813, TamaGate = 50014002;
    private static readonly DateTime TamaDeparture = new(2026, 12, 5, 21, 3, 20, DateTimeKind.Utc);
    private static readonly long[] TamaTrip =
        [Dodixie, 30002661, 30005203, 30005331, 30005334, 30002812, 30002811, 30002809, Tama, Nourvukaiken];

    // Gate sightings from the board's checkpoint, conditioned on their recorded receipt time.
    private static ThreatField.Kill[] TamaKills() => JsonSerializer.Deserialize<ThreatField.Kill[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Computer", "Replay", "tama-20261205.json")))!;

    [SdeFact]
    public async Task TamaDepartureChecksAndTakesTheHighSecBypass()
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var map = await sde.GetAsync();
        using var flight = new Flight(start: TamaDeparture.AddSeconds(-83), position: Dodixie, map: map, shortest: true, sde: sde);
        await flight.Cover(83);
        flight.Engine.Pilot.MoveTo(Dodixie, () => 5, docked: true);
        Assert.True(flight.Engine.Pilot.Now.ConfirmedDocked(TamaDeparture));
        var originalQueue = RouteService.PinWaypoints(map, [.. TamaTrip],
            [new(Nourvukaiken, Nourvukaiken, "Nourvukaiken")], null)!;
        flight.Accept(originalQueue.Count);
        await flight.Route.ApplyAsync(new RouteRequest(Nourvukaiken, Systems: [.. TamaTrip],
            WaypointId: Nourvukaiken, AllowInsecureRoute: true), PilotId, default);
        var engine = flight.Engine;
        var feed = engine.Killfeed;
        var route = Assert.IsType<RouteWatch.State>(flight.Route.Watch.Current);
        Assert.Equal(TamaTrip, route.Systems);

        foreach (var kill in TamaKills().Where(k => k.Received <= TamaDeparture))
            feed.Threats.Add(kill);
        var camp = Assert.Single(feed.Threats.Camps(TamaDeparture), c => c.GateId == TamaGate);
        Assert.Equal(6, camp.ObservedKills);
        Assert.Equal(TamaDeparture.AddSeconds(-30), camp.LastKill);
        Assert.Equal(3, RouteCamp.ConfidenceRank(camp));

        var candidate = Assert.IsType<RouteService.Diversion>(RouteService.Divert(map, route.Systems,
            [new(Nourvukaiken, Nourvukaiken, "Nourvukaiken")], new Dictionary<(long, long), int> { [(Tama, Nourvukaiken)] = 3 },
            9, allowNextGate: true));
        output.WriteLine($"Candidate +{candidate.ExtraJumps}: {string.Join(", ", candidate.Path.Select(id => map.Systems[id].Name))} ({candidate.Security})");
        Assert.True(candidate.WithinSecurityLimit);
        Assert.False(flight.Writes().SequenceEqual(candidate.Waypoints.Select(point => point.Id)));

        await feed.StepRouteHistoryAsync(default);
        await feed.StepFarRouteHistoryAsync(default);
        Assert.Equal(TamaTrip, engine.EveKill.RouteSearches.SelectMany(search => search.Systems));
        Assert.True(flight.Route.HasFeedCoverage(TamaTrip, Tama, camp.LastKill, camp.Received!.Value, TamaDeparture));
        Assert.False(flight.Route.HasFeedCoverage(TamaTrip.Concat(candidate.Path).Distinct(), Tama,
            camp.LastKill, camp.Received.Value, TamaDeparture));

        await flight.Check();
        var warning = Assert.IsType<RouteFeature.RouteNotice>(flight.View()?.Warning);
        Assert.Equal(RouteFeature.DetourCoverage, warning.Reason);
        Assert.Equal(originalQueue.Select(point => point.Id), flight.Writes());

        await feed.StepFarRouteHistoryAsync(default);
        var query = Assert.Single(engine.EveKill.RouteSearches.Skip(2));
        Assert.Equal(candidate.Path.Except(TamaTrip), query.Systems);
        Assert.Equal(TamaDeparture.AddMinutes(-45), query.From);
        Assert.Equal(TamaDeparture, query.Through);
        Assert.True(flight.Route.HasFeedCoverage(TamaTrip.Concat(candidate.Path).Distinct(), Tama,
            camp.LastKill, camp.Received.Value, TamaDeparture));
        flight.Accept(candidate.Waypoints.Count);
        await flight.Check();
        Assert.Equal("Rerouted", flight.View()?.Change?.Title);
        Assert.Equal(candidate.Path, flight.Route.Watch.Current!.Systems);
        Assert.Equal(6, candidate.ExtraJumps);
        Assert.Equal(default, candidate.Security);
    }

    [SdeTheory]
    [InlineData(0, "21:04:13", null)]
    [InlineData(1, "21:05:42", null)]
    [InlineData(2, "21:06:37", null)]
    [InlineData(3, "21:07:33", 11)]
    [InlineData(4, "21:08:25", null)]
    public async Task TamaCampIsConsideredAtEachHighSecPosition(int index, string sampledAt, int? overLimit)
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var map = await sde.GetAsync();
        using var flight = new Flight(start: TamaDeparture, position: Dodixie, map: map, shortest: true, sde: sde);
        var queue = RouteService.PinWaypoints(map, [.. TamaTrip], [new(Nourvukaiken, Nourvukaiken, "Nourvukaiken")], null)!;
        flight.Accept(queue.Count);
        await flight.Route.ApplyAsync(new RouteRequest(Nourvukaiken, Systems: [.. TamaTrip],
            WaypointId: Nourvukaiken, AllowInsecureRoute: true), PilotId, default);
        var engine = flight.Engine;
        var now = TamaDeparture.Date + TimeSpan.Parse(sampledAt);
        engine.Time.SetUtcNow(now);
        flight.RefreshPosition();
        foreach (var system in TamaTrip.Skip(1).Take(index))
            engine.Pilot.MoveTo(system, () => 5, docked: false);
        await flight.Log("Autopilot engaged");
        foreach (var kill in TamaKills().Where(k => k.Received <= now))
            engine.Killfeed.Threats.Add(kill);
        await engine.Killfeed.StepRouteHistoryAsync(default);
        await engine.Killfeed.StepFarRouteHistoryAsync(default);
        await flight.Check();

        var warning = Assert.IsType<RouteFeature.RouteNotice>(flight.View()?.Warning);
        Assert.Equal(TamaTrip.Length - index - 1, warning.Crossing);
        if (overLimit is { } extraJumps)
        {
            Assert.Equal(RouteFeature.DetourLimit, warning.Reason);
            Assert.Equal(extraJumps, warning.ExtraJumps);
            Assert.Equal(queue.Select(point => point.Id), flight.Writes());
            return;
        }
        Assert.Equal(RouteFeature.DetourCoverage, warning.Reason);
        await engine.Killfeed.StepFarRouteHistoryAsync(default);
        flight.Accept(10);
        await flight.Check();

        var here = map.Systems[TamaTrip[index]].Name;
        var detour = flight.View()?.Change;
        var active = flight.Route.Watch.Current!;
        output.WriteLine($"{sampledAt} {here}: {detour?.Title ?? flight.View()?.Warning?.Reason}, " +
            $"{string.Join(", ", active.Systems.Skip(active.Index).Select(id => map.Systems[id].Name))}");
        if (index == 4)
        {
            Assert.Equal("Rerouted", detour?.Title);
            Assert.Equal(default, Galaxy.CountSecurity(map, active.Systems.Skip(1)));
            Assert.Equal(map.SystemByName["Chantrousse"], active.Systems[1]);
        }
        else if (detour is null)
            Assert.Equal(RouteFeature.AwaitingFork, flight.View()?.Warning?.Reason);
        else
        {
            Assert.Equal("Rerouted", detour.Title);
            Assert.Equal(default, Galaxy.CountSecurity(map, active.Systems.Skip(1)));
        }
    }

    [SdeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TamaWarningSurvivesTheReceiptGapUntilItAgesOutOrCampersMove(bool movement)
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var map = await sde.GetAsync();
        using var flight = new Flight(auto: false, start: TamaDeparture, position: Dodixie, map: map, shortest: true, sde: sde);
        var engine = flight.Engine;
        engine.Pilot.MoveTo(Dodixie, () => 5, docked: true);
        var queue = RouteService.PinWaypoints(map, [.. TamaTrip], [new(Nourvukaiken, Nourvukaiken, "Nourvukaiken")], null)!;
        flight.Accept(queue.Count);
        await flight.Route.ApplyAsync(new RouteRequest(Nourvukaiken, Systems: [.. TamaTrip],
            WaypointId: Nourvukaiken, AllowInsecureRoute: true), PilotId, default);

        Checkpoint("21:03:20");
        await flight.Check();
        Assert.Equal(9, flight.View()?.Warning?.Crossing);
        // Keep the departure snapshot until the next burst to test its original 21:07:50 expiry.
        Checkpoint("21:07:55", "21:03:20");
        await flight.Check();
        Assert.Equal(9, flight.View()?.Warning?.Crossing);

        Checkpoint("21:48:00", "21:18:23");
        await flight.Check();
        Assert.Equal(9, flight.View()?.Warning?.Crossing);
        if (movement)
        {
            var latest = TamaKills().Where(k => k.Received <= TamaDeparture.Date.AddHours(21).AddMinutes(18).AddSeconds(23))
                .MaxBy(k => k.Time)!;
            var now = engine.Time.GetUtcNow().UtcDateTime;
            engine.Killfeed.Threats.Add(latest with
            {
                SystemId = map.SystemByName["Sujarento"], GateId = null, Time = now.AddSeconds(-10),
                Received = now, KillmailId = latest.KillmailId + 1000
            });
        }
        else Checkpoint("21:52:35", "21:18:23");
        await flight.Check();
        Assert.Null(flight.View()?.Warning);

        void Checkpoint(string at, string? receivedThrough = null)
        {
            var now = TamaDeparture.Date + TimeSpan.Parse(at);
            var through = TamaDeparture.Date + TimeSpan.Parse(receivedThrough ?? at);
            engine.Time.SetUtcNow(now);
            flight.RefreshPosition();
            engine.Pilot.MoveTo(Dodixie, () => 5, docked: true);
            foreach (var kill in TamaKills().Where(k => k.Received <= through))
                engine.Killfeed.Threats.Add(kill);
        }
    }

    [SdeFact]
    public async Task TamaWatchExplainsTheRelocationToAmarr()
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var map = await sde.GetAsync();
        var lossAt = TamaDeparture.Date.AddHours(21).AddMinutes(23).AddSeconds(37);
        using var flight = new Flight(start: lossAt, position: Tama, map: map, sde: sde);
        await flight.Set(Nourvukaiken, Nourvukaiken);
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        board.UseDemoData();
        engine.Time.Advance(TimeSpan.FromSeconds(13));
        engine.Pilot.MoveTo(map.SystemByName["Amarr"], () => 5, docked: true);
        flight.Route.Step();
        flight.Route.Step();

        Assert.Null(flight.Route.Watch.Current);
        Assert.Contains("Docked in Amarr", Assert.Single(engine.Alerts.All, a => a.RuleId == "route.watch_ended").Text);
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Not watching", phone.Cue?.Title);
        Assert.Equal("Docked in Amarr, off route.", phone.Cue?.Text);
    }
}
