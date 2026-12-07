using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests
{
    [Fact]
    public async Task EqualLengthDetourShowsSameLengthOnPhoneAndDesktop()
    {
        var map = Map();
        map.Systems[Camp] = map.Systems[Camp] with { Name = "Tama" };
        map.Gates[Bypass].Add(End);
        map.Gates[End].Add(Bypass);
        using var flight = new Flight(map: map, shortest: true);
        await flight.Cover();
        flight.Accept(2);
        await flight.Route.ApplyAsync(new RouteRequest(End, Systems: [Start, Next, Camp, End], WaypointId: Station),
            PilotId, default);
        await flight.CampAt(Camp, ArrivalGate);
        flight.Accept(2);
        await flight.Check();

        var board = flight.Engine.Get<BoardComputer>();
        board.UseDemoData();
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(0, phone.RouteControl?.ExtraJumps);
        Assert.Equal("Around Tama, same length.", phone.Cue?.Text);
        var state = flight.View();
        var change = Assert.IsType<RouteFeature.RouteNotice>(state?.Change);
        Assert.Equal("same length", change.Detail);
        Assert.Equal("same length", Assert.Single(RerouteCard.Build(state)).Detail);
        Assert.Contains("same length", BoardNotice.From(change).NativeBody);
        Assert.Contains("same length", Assert.Single(flight.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.RerouteResult).Text);
    }

    [Fact]
    public async Task DetourCueOutlastsCampEvidenceAndEndsAtTheLastPinWithoutACommonLeg()
    {
        using var flight = new Flight();
        await flight.Cover();
        await flight.Set(Station, End);
        await flight.CampAt(Camp, ArrivalGate);
        flight.Accept(2);
        await flight.Check();

        var board = flight.Engine.Get<BoardComputer>();
        board.UseDemoData();
        var routeId = flight.RouteId();
        Assert.Equal([Station, Bypass, Station], flight.Writes());
        flight.Engine.Time.Advance(ThreatField.Memory.Add(TimeSpan.FromSeconds(1)));
        flight.RefreshPosition();
        flight.Engine.Pilot.MoveTo(Next, () => 5, docked: false);
        await flight.Check();
        Assert.Empty(flight.Engine.Killfeed.Threats.CampsForRoute(board.UtcNow));
        var before = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(RouteFeature.DetourSet, before.Cue?.Title);
        Assert.Equal(routeId, before.RouteControl?.StopRouteId);

        flight.Engine.Pilot.MoveTo(Bypass, () => 5, docked: false);
        var after = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(2, after.Route?.JumpsLeft);
        Assert.NotEqual(RouteFeature.DetourSet, after.Cue?.Title);
        Assert.Null(after.RouteControl);
    }

    private static readonly DateTime AmarrCampSeen = new(2026, 12, 6, 20, 38, 32, DateTimeKind.Utc);

    [SdeFact]
    public async Task CuePolishFarCampStaysOnThePhoneThroughUndock()
    {
        var (flight, path) = await AmarrToJita();
        using var trip = flight;
        var board = flight.Engine.Get<BoardComputer>();
        Assert.Equal("Hykkota, 8 jumps", WebUiEndpoints.StatusForPage(board).Cue?.Text);
        flight.Engine.Time.SetUtcNow(AmarrCampSeen.AddMinutes(2).AddSeconds(30));
        flight.RefreshPosition();
        await flight.Log("Undocking from Amarr VIII (Oris) to Amarr solar system.");

        var status = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("space", status.Position);
        Assert.Equal("camp", status.Route!.Gates[7].State);
        Assert.Equal("possible_camp", status.Route.Gates[7].Evidence?.Kind);
        Assert.Equal("Hykkota, 8 jumps", status.Cue?.Text);

        await flight.Log("Jumping from Amarr to Bhizheba");
        Assert.Equal("Hykkota, 7 jumps", WebUiEndpoints.StatusForPage(board).Cue?.Text);
        Assert.Equal(path[1], flight.Engine.Pilot.Now.SystemId);
    }

    [SdeFact]
    public async Task CuePolishFarCampAppearsOnDesktop()
    {
        var (flight, _) = await AmarrToJita();
        using var trip = flight;
        var watch = flight.Route.View(flight.Engine.Pilot.Now, wholeRoute: true);
        var card = RouteWatchCard.Build("Test Pilot", watch, null, true, AmarrCampSeen);
        Assert.Contains(card!.Evidence, evidence => evidence.Title == "Ahbazon / Hykkota gate" && evidence.Badge == "Possible camp");
    }

    [SdeTheory]
    [InlineData(false, "Possible camp")]
    [InlineData(true, "Camp ahead")]
    public async Task CuePolishFarCampIsSpokenOnceAsDistanceChanges(bool likely, string wording)
    {
        var (flight, _) = await AmarrToJita(likely);
        using var trip = flight;
        flight.Engine.Get<SettingsStore>().Update(config => config.Voice = true);
        flight.Route.Step();
        await flight.Log("Undocking from Amarr VIII (Oris) to Amarr solar system.");
        flight.Route.Step();
        await flight.Log("Jumping from Amarr to Bhizheba");
        flight.Route.Step();
        await flight.Log("Jumping from Bhizheba to Romi");
        flight.Route.Step();

        var speech = Assert.Single(flight.Engine.Speech.All, line => line.Text.StartsWith(wording));
        Assert.Contains("8 jumps ahead", speech.Text);
    }

    [SdeFact]
    public async Task CuePolishExplainsAmarrDetourCapAfterTheActionWindowWithoutWriting()
    {
        var (flight, path) = await AmarrToJita();
        using var trip = flight;
        var map = flight.Engine.Pilot.Now.Sde!;
        var detour = Assert.IsType<RouteService.Diversion>(RouteService.Divert(map, path,
            [new(path[^1], path[^1], "Jita")], new Dictionary<(long, long), int> { [(path[7], path[8])] = 2 },
            crossing: 8, maxExtraJumps: 10));
        Assert.True(detour.ExtraJumps > 10);
        var writes = flight.Writes();
        await flight.Check();

        var status = WebUiEndpoints.StatusForPage(flight.Engine.Get<BoardComputer>());
        Assert.Equal("possible_camp", status.Route!.Gates[7].Evidence?.Kind);
        Assert.Equal($"Detour +{detour.ExtraJumps} jumps, over limit.", status.Cue?.Instruction);
        Assert.Equal(writes, flight.Writes());
    }

    [Theory]
    [InlineData("log", "dock")]
    [InlineData("position", "leave")]
    [InlineData("position", "expire")]
    public async Task CuePolishArrivalInSpaceIsSpokenOnceAndClears(string source, string clear)
    {
        using var flight = await AtTierijev();
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        engine.Get<SettingsStore>().Update(config => config.Voice = true);
        await flight.Set(End, End);
        await flight.Log("Autopilot engaged");
        await flight.Log("Jumping from Tierijev to Chantrousse");
        await flight.Log("Jumping from Chantrousse to Ourapheh");
        await flight.Log("Jumping from Ourapheh to Botane");
        if (source == "log")
        {
            await flight.Log("Jumping from Botane to Dodixie");
            engine.Time.Advance(TimeSpan.FromSeconds(12));
            await flight.Log("Autopilot disabled - No waypoints set");
        }
        else
            engine.Pilot.MoveTo(End, () => 5, docked: false);

        Assert.Equal(new("Arrived", "In space."), WebUiEndpoints.StatusForPage(board).Cue);
        flight.Route.Step();
        flight.Route.Step();
        Assert.Single(engine.Speech.All, item => item.Text == "Arrived. In space.");
        Assert.Empty(flight.Stops());

        engine.Time.Advance(clear == "expire" ? TimeSpan.FromMinutes(3) : TimeSpan.FromSeconds(1));
        switch (clear)
        {
            case "dock": await flight.Log("Docked at Dodixie Station"); break;
            case "leave": await flight.Log("Jumping from Dodixie to Botane"); break;
            case "expire": flight.RefreshPosition(); break;
        }
        Assert.Null(WebUiEndpoints.StatusForPage(board).Cue);
        flight.Route.Step();
        Assert.Single(engine.Speech.All, item => item.Text == "Arrived. In space.");
    }

    [Fact]
    public async Task CuePolishDockingAtTheDestinationDoesNotProduceAnArrivalInSpace()
    {
        using var flight = await AtTierijev();
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        engine.Get<SettingsStore>().Update(config => config.Voice = true);
        await flight.Log("Autopilot engaged");
        await flight.Log("Jumping from Tierijev to Chantrousse");
        await flight.Log("Jumping from Chantrousse to Ourapheh");
        await flight.Log("Jumping from Ourapheh to Botane");
        await flight.Log("Jumping from Botane to Dodixie");
        await flight.Log("Autopilot disabled - Waypoint reached");
        flight.Route.Step();
        Assert.Equal("approaching", WebUiEndpoints.StatusForPage(board).Route?.State);

        engine.Pilot.MoveTo(End, () => 5, docked: true, dockedLocation: Station);
        flight.Route.Step();
        Assert.Null(WebUiEndpoints.StatusForPage(board).Cue);
        Assert.DoesNotContain(engine.Speech.All, item => item.Text == "Arrived. In space.");
    }

    private static async Task<(Flight Flight, long[] Path)> AmarrToJita(bool likely = false)
    {
        var (sde, map) = await HekMap();
        var path = new[] { "Amarr", "Bhizheba", "Romi", "Aphend", "Dresi", "Gensela", "Shera", "Ahbazon", "Hykkota", "Ansila", "Ikuchi", "Jita" }
            .Select(name => map.SystemByName[name]).ToArray();
        var flight = new Flight(start: AmarrCampSeen, position: path[0], map: map, sde: sde, shortest: true);
        try
        {
            flight.Engine.Get<BoardComputer>().UseDemoData();
            flight.Engine.Pilot.MoveTo(path[0], () => 5, docked: true);
            var destination = path[^1];
            flight.Accept(path.Length);
            await flight.Route.ApplyAsync(new RouteRequest(destination, Systems: [.. path], WaypointId: destination,
                AllowInsecureRoute: true), PilotId, default);
            Assert.Equal(path, flight.Route.Watch.Current!.Systems);

            // Reproduce the observed last kill, span and possible-camp classification.
            // The same hunter in the likely variant raises the score without extending freshness.
            var gate = map.GatePositions[path[7]].Single(g => map.GateDestinations[g.Id] == path[8]).Id;
            var last = AmarrCampSeen.Date.AddHours(20).AddMinutes(29).AddSeconds(52);
            foreach (var (minutes, victim) in new[] { (29, 101), (6, 102), (0, 103) })
                flight.Engine.Killfeed.Threats.Add(new(last.AddMinutes(-minutes), path[7], gate, 25, "Frigate", false,
                    [new(likely ? 9 : victim * 10, 8, null, 26, "Cruiser", false)], AmarrCampSeen) { VictimId = victim });
            return (flight, path);
        }
        catch
        {
            flight.Dispose();
            throw;
        }
    }
}
