using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests
{
    private static readonly DateTime Trip4 = new(2026, 12, 5, 19, 27, 41, DateTimeKind.Utc);

    [Fact]
    public async Task PhoneShowsTheNextLegBeforeTheRouteWorkerTicks()
    {
        using var flight = await AtTierijev();
        flight.Engine.Time.Advance(TimeSpan.FromSeconds(53)); // 19:28:34
        await flight.Log("Jumping from Tierijev to Chantrousse");

        var status = WebUiEndpoints.StatusForPage(flight.Engine.Get<BoardComputer>());
        Assert.Equal("Chantrousse", status.System);
        Assert.Equal("watching", status.Route?.State);
        Assert.Equal(3, status.Route?.JumpsLeft);
        Assert.Equal("Ourapheh", status.Route?.Gates[0].System);
    }

    [Fact]
    public async Task PhoneKeepsTheLogPositionUntilTheNextUsableLocationPoll()
    {
        using var flight = await AtTierijev();
        var engine = flight.Engine;
        var board = engine.Get<BoardComputer>();
        var position = engine.Get<PositionFeature>();
        engine.Time.Advance(TimeSpan.FromSeconds(53)); // 19:28:34
        await flight.Log("Jumping from Tierijev to Chantrousse");
        flight.Route.Step();

        flight.Handler.QueueJsonResponse(new { online = true });
        flight.Handler.QueueJsonResponse(new { solar_system_id = Start }); // location behind the log
        await position.PollPositionsAsync(client: true, appeared: true, stop: default);
        engine.Time.Advance(TimeSpan.FromSeconds(32)); // within the 19:29:03–12 outage
        Assert.False(engine.Pilot.Now.HasPositionEvidence(board.UtcNow));
        var held = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(("Chantrousse", "space", "watching", 3), (held.System, held.Position, held.Route?.State, held.Route?.JumpsLeft));
        Assert.NotEqual("Position unknown", held.Cue?.Text);

        engine.Time.Advance(TimeSpan.FromSeconds(6)); // 19:29:12
        flight.Handler.QueueJsonResponse(new { solar_system_id = Next });
        await position.PollPositionsAsync(client: true, appeared: false, stop: default);
        Assert.True(engine.Pilot.Now.HasPositionEvidence(board.UtcNow));
        Assert.Equal("Chantrousse", WebUiEndpoints.StatusForPage(board).System);

        engine.Time.Advance(TimeSpan.FromSeconds(46));
        engine.Pilot.SetOnline(true);
        Assert.Equal("Position unknown", WebUiEndpoints.StatusForPage(board).Cue?.Text);
        engine.Pilot.SetOnline(false);
        Assert.Equal("Pilot offline", WebUiEndpoints.StatusForPage(board).Cue?.Text);
    }

    [Fact]
    public async Task AutopilotDisengagingOnTheDestinationStationApproachDoesNotAskToResume()
    {
        using var flight = await AtTierijev();
        await flight.Log("Autopilot engaged");
        foreach (var (seconds, jump) in new[]
        {
            (53, "Jumping from Tierijev to Chantrousse"), (54, "Jumping from Chantrousse to Ourapheh"),
            (51, "Jumping from Ourapheh to Botane"), (56, "Jumping from Botane to Dodixie")
        })
        {
            flight.Engine.Time.Advance(TimeSpan.FromSeconds(seconds));
            await flight.Log(jump);
        }
        flight.Route.Step();
        flight.Engine.Time.Advance(TimeSpan.FromSeconds(57)); // 19:32:12
        flight.RefreshPosition(); // ESI confirms in space during the station approach.
        await flight.Log("Autopilot disabled - Waypoint reached");
        flight.Route.Step();
        Assert.Empty(flight.Stops());
        var approach = WebUiEndpoints.StatusForPage(flight.Engine.Get<BoardComputer>()).Route;
        Assert.Equal("approaching", approach?.State);
        Assert.False(approach?.AutopilotOff);

        flight.Engine.Time.Advance(TimeSpan.FromSeconds(7));
        flight.Engine.Pilot.MoveTo(End, () => 5, docked: true, dockedLocation: Station);
        flight.Route.Step();
        Assert.Null(flight.Route.Watch.Current);
        Assert.Empty(flight.Stops());
    }

    [Fact]
    public async Task RestartResumesTheManagedWatchWithTheSameWaypointGrant()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-flight-");
        try
        {
            Guid grant, routeId, trip;
            using (var before = await AtTierijev(folder.FullName))
            {
                grant = before.Engine.Pilot.Now.Who!.GrantId;
                routeId = before.RouteId();
                trip = before.Route.Watch.Current!.TripId;
            }
            using var after = new Flight(folder: folder.FullName, start: Trip4.AddSeconds(53), position: Next, map: Trip4Map(), grant: grant);
            var status = JsonSerializer.SerializeToElement(after.Route.Status());
            Assert.Equal(trip, status.GetProperty("trip_id").GetGuid());
            Assert.Equal(routeId, status.GetProperty("auto_reroute").GetProperty("route_id").GetGuid());
            Assert.True(status.GetProperty("auto_reroute").GetProperty("enabled").GetBoolean());
            Assert.False(status.GetProperty("route").GetProperty("watch_only").GetBoolean());
            Assert.Empty(after.Writes());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task PendingWaypointReplacementDoesNotLeaveRestorableWriteAuthority()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-flight-");
        try
        {
            using var flight = await AtTierijev(folder.FullName);
            var snapshot = Assert.Single(folder.GetFiles("route-watch-*.json")).FullName;
            Assert.Equal(flight.Engine.Pilot.Now.Who!.GrantId, SavedGrant().GetGuid());
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            flight.Handler.BeforeResponse = (_, ct) =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(ct);
            };
            flight.Accept(1);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var update = flight.Route.ApplyAsync(new RouteRequest(End, WaypointId: End), PilotId, timeout.Token);
            try
            {
                await entered.Task.WaitAsync(timeout.Token);
                Assert.Equal(JsonValueKind.Null, SavedGrant().ValueKind);
            }
            finally
            {
                release.TrySetResult();
                await update;
            }
            Assert.Equal(flight.Engine.Pilot.Now.Who!.GrantId, SavedGrant().GetGuid());

            JsonElement SavedGrant()
            {
                using var saved = JsonDocument.Parse(File.ReadAllText(snapshot));
                return saved.RootElement.GetProperty("WaypointGrant").Clone();
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static SdeLite Trip4Map()
    {
        var map = Map();
        var systems = new[] { (Start, "Tierijev"), (Next, "Chantrousse"), (Camp, "Ourapheh"), (Rejoin, "Botane"), (End, "Dodixie") };
        for (var i = 0; i < systems.Length; i++)
        {
            var (id, name) = systems[i];
            map.Systems[id] = map.Systems[id] with { Name = name };
            map.Gates[id] = systems.Skip(Math.Max(0, i - 1)).Take(i == 0 || i == systems.Length - 1 ? 2 : 3)
                .Select(system => system.Item1).Where(other => other != id).ToList();
        }
        map.Index();
        return map;
    }

    private static async Task<Flight> AtTierijev(string? folder = null)
    {
        var flight = new Flight(folder: folder, start: Trip4, map: Trip4Map());
        flight.Engine.Get<BoardComputer>().UseDemoData();
        await flight.Set(Station, End);
        return flight;
    }
}
