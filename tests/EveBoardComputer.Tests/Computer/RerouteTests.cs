using System.Net;
using Xunit.Abstractions;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using LiveKill = EveBoardComputer.Models.LiveKill;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SystemKills = EveBoardComputer.Models.SystemKills;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests(ITestOutputHelper output)
{
    private const long Start = 11, Next = 12, Camp = 13, End = 14, Bypass = 15, Rejoin = 16, Spare = 17;
    private const long ArrivalGate = 50_000_001, DepartureGate = 50_000_002, CommittedGate = 50_000_003, BypassGate = 50_000_004, ReverseCommittedGate = 50_000_005;
    private const long Station = 60_000_001, PilotId = 90_000_091;
    private static readonly DateTime Now = new(2026, 11, 29, 19, 0, 0, DateTimeKind.Utc);

    private static SdeLite Map()
    {
        var map = new SdeLite
        {
            Systems = new[] { Start, Next, Camp, End, Bypass, Rejoin, Spare }.ToDictionary(id => id, id => new SdeSystem(id.ToString(), 0.5, 1, 1)),
            Gates =
            {
                [Start] = [Next], [Next] = [Start, Camp, Bypass, Spare], [Camp] = [Next, End],
                [End] = [Camp, Rejoin], [Bypass] = [Next, Rejoin, Spare], [Rejoin] = [Bypass, End], [Spare] = [Next, Bypass]
            },
            GateDestinations = { [ArrivalGate] = Next, [DepartureGate] = Camp, [CommittedGate] = Next, [BypassGate] = Next, [ReverseCommittedGate] = Start },
            StationSystem = { [Station] = End }
        };
        map.Index();
        return map;
    }

    [Fact]
    public async Task HealthyLiveDayKeepsWatchedGatesCheckedAndReroutesAroundAPublishedCamp()
    {
        var begin = Now.AddHours(-1);
        var end = Now.AddDays(1);
        using var flight = new Flight(start: begin);
        var engine = flight.Engine;
        var feature = engine.Killfeed;
        engine.Feed.HasWatermark = engine.EveKill.HasWatermark = false;
        engine.Feed.HeadBatchSize = 51;
        engine.EveKill.PageLimit = 100;
        engine.History.Kills = _ => [];
        await flight.Set(Station, End);
        var systems = flight.Route.Watch.Current!.Systems.Concat([Bypass, Rejoin]).Distinct().ToArray();

        var random = new Random(253);
        var r2z2 = new PriorityQueue<LiveKill, DateTime>();
        var eveKill = new PriorityQueue<LiveKill, DateTime>();
        long id = 0;
        for (var at = begin; at < end;)
        {
            // Regional traffic affects the global cadence. Publication is independent of kill time and source order.
            var meanSeconds = at.Hour is >= 6 and < 12 ? 9 : 5;
            at = at.AddSeconds(Math.Max(1, (int)Math.Ceiling(-Math.Log(1 - random.NextDouble()) * meanSeconds)));
            var kill = new LiveKill
            {
                KillmailId = ++id,
                Esi = new() { KillmailTime = at, SolarSystemId = 1000 },
                Zkb = new() { Npc = true }
            };
            var late = id % 53 == 0 ? TimeSpan.FromMinutes(8) : TimeSpan.Zero;
            r2z2.Enqueue(kill, at.AddSeconds(random.Next(12, 110)) + late);
            eveKill.Enqueue(kill, at.AddSeconds(random.Next(5, 75)) + late);
        }

        var nextR2z2 = begin;
        var nextEveKill = begin;
        var nextHistory = begin;
        var nextSample = Now;
        var nextWatch = begin.AddHours(2);
        var eligible = 0;
        var samples = 0;
        var checkedSamples = 0;
        var ages = new List<double>();
        while (true)
        {
            var at = new[] { nextR2z2, nextEveKill, nextHistory, nextSample }.Min();
            if (at >= end) break;
            engine.Time.SetUtcNow(at);
            Drain(r2z2, engine.Feed.Publish, at);
            Drain(eveKill, engine.EveKill.Publish, at);
            if (nextR2z2 == at)
            {
                var wait = await feature.StepAsync(default);
                nextR2z2 = at + (wait == TimeSpan.Zero ? TimeSpan.FromMilliseconds(100) : wait);
            }
            if (nextEveKill == at) nextEveKill = at + await feature.StepEveKillAsync(default);
            if (nextHistory == at) nextHistory = at + await feature.StepBackfillAsync(default);
            if (nextSample != at) continue;
            flight.RefreshPosition();
            // Repeated trips keep the watch active across the engine's idle timeout.
            if (at >= nextWatch)
            {
                await flight.Set(Station, End);
                nextWatch = nextWatch.AddHours(2);
            }
            flight.Route.Step();

            // Evaluate the production coverage prerequisite with a camp received 15 seconds before each route tick.
            var observed = at.AddSeconds(-15);
            if (flight.Route.HasFeedCoverage(systems, Camp, observed.AddMinutes(-1), observed, at)) eligible++;
            if (RouteBoundary(at) is { } through) ages.Add((at - through).TotalSeconds);
            if (flight.Route.PhoneRoute(engine.Pilot.Now).View?.Checked is [true, true, true]) checkedSamples++;
            samples++;
            nextSample = at.AddSeconds(2);
        }

        ages.Sort();
        output.WriteLine($"Replay metrics: eligibility {eligible}/{samples}, checked {checkedSamples}/{samples}, "
            + $"boundary samples {ages.Count}/{samples}, age p50={ages[ages.Count / 2]:0.0}s p95={ages[ages.Count * 95 / 100]:0.0}s, "
            + $"distinct processed kills={feature.KillsSeen}");

        Assert.Equal(samples, ages.Count);
        Assert.True(eligible >= samples * 0.99);
        Assert.Equal(samples, checkedSamples);
        Assert.True(ages[ages.Count * 95 / 100] <= 15);

        // Both kills are published after their event times. The actual reroute uses mock waypoint responses.
        engine.Time.SetUtcNow(end);
        flight.RefreshPosition();
        using var routeStatus = JsonDocument.Parse(await ComputerTools.Computer(
            engine.Get<IBoardComputerView>(), action: "route"));
        Assert.All(routeStatus.RootElement.GetProperty("route").GetProperty("ahead").EnumerateArray(),
            gate => Assert.Equal("no_kills", gate.GetProperty("state").GetString()));
        engine.EveKill.Publish(CampKill(++id, end.AddSeconds(-100)));
        engine.EveKill.Publish(CampKill(++id, end.AddSeconds(-60)));
        await feature.StepEveKillAsync(default);
        Assert.Equal(2, feature.Threats.Camps(end).Single(camp => camp.GateId == ArrivalGate).ObservedKills);
        Assert.Contains(flight.Route.View(engine.Pilot.Now)!.Reports, report => report.Kind == "likely_camp");
        var writesBeforeDiversion = flight.Writes().Length;
        flight.Accept(2);
        await flight.Check();
        Assert.Equal([Bypass, Station], flight.Writes().Skip(writesBeforeDiversion));
        Assert.Equal("Rerouted", flight.View()?.Change?.Title);

        static LiveKill CampKill(long id, DateTime at) => new()
        {
            KillmailId = id,
            Esi = new() { KillmailTime = at, SolarSystemId = Camp, Victim = new() { CharacterId = id + 90000 }, Attackers = [new() { CharacterId = 99 }] },
            Zkb = new() { LocationId = ArrivalGate }
        };

        DateTime? RouteBoundary(DateTime at)
        {
            var boundaries = systems.Select(system => feature.RouteCoveredThrough(system, at.AddMinutes(-45))).ToArray();
            return boundaries.All(boundary => boundary is not null) ? boundaries.Min() : null;
        }

        static void Drain(PriorityQueue<LiveKill, DateTime> feed, Action<LiveKill> publish, DateTime at)
        {
            while (feed.TryPeek(out _, out var published) && published <= at) publish(feed.Dequeue());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimultaneousRoutesRerouteWithTheirOwnTokensReceiptsAndStop(bool shortFeedGap)
    {
        const long scoutId = PilotId + 1;
        using var test = new Flight();
        var engine = test.Engine;
        var primary = engine.Pilot.Now.Who!;
        var scout = new StoredCharacter(scoutId, "Demo Scout", "refresh-scout", [CharacterDataService.WaypointScope], Now);
        engine.Get<TokenStore>().Upsert(scout);
        engine.Get<EveSsoService>().SeedAccessToken(scoutId, "scout", TimeSpan.FromHours(2));
        engine.Pilot.SetRoster([primary, scout], primary);
        engine.Pilot.SetOnline(true, scoutId);
        engine.Pilot.MoveTo(Start, () => 5, characterId: scoutId);
        var board = engine.Get<BoardComputer>();
        var view = engine.Get<IBoardComputerView>();

        await test.Cover();
        await test.Set(Station, End);
        test.Accept(1);
        await view.RouteAsync(new RouteRequest(End, WaypointId: Station), default, scoutId);
        var scoutWatch = test.Route.WatchFor(engine.Pilot.FixFor(scoutId));
        Assert.Equal([Start, Next, Camp, End], scoutWatch.Current!.Systems);
        var watches = engine.Get<AssistantWatches>();
        var draft = watches.Propose(new(scoutId, scoutWatch.Current.TripId, AssistantWatches.FreshCamp, 3, "desktop", null), "Assistant");
        watches.SetState(scoutId, draft.Id, "proposed", "armed");
        await test.CampAt(Camp, ArrivalGate);
        watches.Step();
        Assert.NotNull(watches.CurrentAlert(scoutId, phone: false));

        if (shortFeedGap)
        {
            test.ReportIntel($"{Next} gate in {Camp} +3 reds");
            engine.Pilot.SetRoster([primary, scout], scout);
            test.ReportIntel($"{Next} gate in {Camp} +3 reds");
            engine.Pilot.SetRoster([primary, scout], primary);
            await test.PauseFeed(TimeSpan.FromMinutes(1));
            test.HourlyKills(new() { SystemId = Camp, ShipKills = 2 });
        }

        test.Accept(4);
        await test.Check();

        Assert.Equal([Bypass, Station], test.Handler.Requests.Where(r => r.Headers.Authorization?.Parameter == "scout")
            .Skip(1).Select(Waypoint));
        Assert.Equal([Bypass, Station], test.Handler.Requests.Where(r => r.Headers.Authorization?.Parameter == "test")
            .Skip(1).Select(Waypoint));
        var followed = test.View()?.Change;
        var alt = test.Route.RerouteView(engine.Pilot.FixFor(scoutId))?.Change;
        Assert.NotNull(followed?.StopRouteId);
        Assert.NotNull(alt?.StopRouteId);
        Assert.NotEqual(followed!.StopRouteId, alt!.StopRouteId);
        board.UseDemoData();
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(followed.StopRouteId, phone.RouteControl?.StopRouteId);
        Assert.Equal(alt.StopRouteId, Assert.Single(phone.OtherRouteControls!).StopRouteId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Stop(followed.StopRouteId!.Value, scoutId));
        await test.Stop(alt.StopRouteId!.Value, scoutId);
        Assert.True(test.Route.View(engine.Pilot.FixFor(scoutId))?.AutoRerouteStopped);
        Assert.False(test.Route.View(engine.Pilot.Now)?.AutoRerouteStopped);
        Assert.True(Assert.Single(WebUiEndpoints.StatusForPage(board).OtherRouteControls!).Stopped);
        Assert.Equal(6, test.Handler.Requests.Count(r => r.Method == HttpMethod.Post));
        Assert.Equal(shortFeedGap ? 1 : 0, test.Handler.Requests.Count(r => r.Method == HttpMethod.Get));
        var receipts = engine.Get<WriteReceipts>();
        Assert.Single(receipts.For(PilotId, "destination"), r => r.Outcome == "Rerouted");
        Assert.Single(receipts.For(scoutId, "destination"), r => r.Outcome == "Rerouted");
        Assert.Contains(receipts.For(scoutId, "route_watch"), r => r.Outcome == "Auto reroute stopped");
        Assert.DoesNotContain(receipts.For(PilotId, "route_watch"), r => r.Outcome == "Auto reroute stopped");

        engine.Pilot.MoveTo(Next, () => 5, characterId: scoutId);
        test.Route.Step();
        Assert.Equal(Next, scoutWatch.Current!.Here);
        Assert.Equal(Start, test.Route.Watch.Current!.Here);

        static long Waypoint(HttpRequestMessage r) => long.Parse(r.RequestUri!.Query.Split("destination_id=")[1].Split('&')[0]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task CrossingTheCampDuringTheBatchPreventsAvoidanceAndRestoresOnlyTheRemainingQueue(int held)
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Next, Next);
        await test.Set(Station, End, append: true, responses: 2);
        await test.CampAt(Camp, ArrivalGate);
        var before = test.Writes().Length;
        test.Accept(held + 1);
        var post = 0;
        var (entered, release) = test.HoldResponse(request => request.Method == HttpMethod.Post && ++post == held);
        var reroute = test.Check();
        await entered.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            test.Engine.Pilot.MoveTo(Next, 5);
            test.Engine.Pilot.MoveTo(Camp, 5);
            test.Route.Step();
        }
        finally { release(); }
        await reroute;

        Assert.Equal(before + held + 1, test.Writes().Length);
        Assert.Equal(Station, test.Writes()[^1]);
        Assert.True(test.Clears()[^1]);
        Assert.Equal(Camp, test.Route.Watch.Current!.Here);
        Assert.Equal([Station], test.Route.Watch.Current.WaypointLocations);
        Assert.Equal("Waypoints restored", test.View()?.Change?.Detail);
        Assert.DoesNotContain(test.Engine.Get<WriteReceipts>().For(PilotId, "destination"), r => r.Outcome == "Rerouted");
        Assert.Null(test.View()?.AvoidedCamp);
    }

    [Fact]
    public async Task RelinkingInTheSameSystemDoesNotRearmTheQueue()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        var prior = test.Engine.Pilot.Now.Who!;
        var next = prior with { GrantId = Guid.NewGuid(), RefreshToken = "relinked" };
        var tokens = test.Engine.Get<TokenStore>();
        tokens.Remove(PilotId);
        tokens.Upsert(next);
        test.Engine.Get<EveSsoService>().SeedAccessToken(PilotId, "new-access", TimeSpan.FromHours(1));

        await test.CampAt(Camp, ArrivalGate);
        await test.Check(); // The token store has changed before the position poll sees the new grant.
        Assert.Single(test.Writes());

        test.Engine.Pilot.SetRoster([next], next);
        test.Engine.Pilot.SetOnline(true);
        test.Engine.Pilot.MoveTo(Start, 5);
        test.Route.Step();
        test.Engine.Time.Advance(TimeSpan.FromSeconds(10));
        await test.Check();

        Assert.Single(test.Writes());
        Assert.Equal("WATCH ONLY", test.View()?.Warning?.Reason);
        Assert.NotNull(test.Route.Watch.Current);
        using var status = JsonDocument.Parse(JsonSerializer.Serialize(test.Route.Status()));
        Assert.False(status.RootElement.GetProperty("auto_reroute").GetProperty("enabled").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPositionPollsLeaveThePhoneUnknownAndBlockRerouting(bool onlineFails)
    {
        using var test = new Flight();
        await test.Cover();
        var position = test.Engine.Get<PositionFeature>();
        var board = test.Engine.Get<BoardComputer>();
        test.Handler.QueueJsonResponse(new { online = true }).QueueJsonResponse(new { solar_system_id = Start });
        await position.PollPositionsAsync(true, true, default);
        Assert.Equal("space", WebUiEndpoints.StatusForPage(board).Position);
        await test.Set(Station, End);

        test.Engine.Time.Advance(TimeSpan.FromSeconds(onlineFails ? 61 : 31));
        if (onlineFails)
            position.MovedByLog(PilotId, Start, null, test.Engine.Time.GetUtcNow().UtcDateTime, undocked: true);
        test.Handler.QueueResponse(HttpStatusCode.BadGateway);
        await position.PollPositionsAsync(true, false, default);
        await test.CampAt(Camp, ArrivalGate);
        await test.Check();

        var outage = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("unknown", outage.Position);
        Assert.Equal(onlineFails ? Start.ToString() : null, outage.System);
        Assert.Equal("POSITION UNKNOWN", test.View()?.Warning?.Reason);
        Assert.Single(test.Writes());

        test.Handler.QueueJsonResponse(new { online = true }).QueueJsonResponse(new { solar_system_id = Start });
        await position.PollPositionsAsync(true, true, default);
        Assert.Equal("space", WebUiEndpoints.StatusForPage(board).Position);
    }

    [Fact]
    public async Task StationWaypointWaitsForItsDockingLocationAndPreservesTheNextLeg()
    {
        const long intermediateStation = Station + 1;
        var map = Map();
        map.StationSystem[intermediateStation] = Next;
        using var test = new Flight(map: map);
        await test.Cover();
        await test.Set(intermediateStation, Next);
        await test.Set(Station, End, append: true, responses: 2);
        test.Engine.Pilot.MoveTo(Next, () => 5, docked: false);
        test.Route.Step();
        Assert.Equal([intermediateStation, Station], test.Route.Watch.Current!.WaypointLocations);

        test.Engine.Pilot.MoveTo(Next, () => 5, docked: true, dockedLocation: intermediateStation + 1);
        test.Route.Step();
        Assert.Equal([intermediateStation, Station], test.Route.Watch.Current!.WaypointLocations);

        test.Handler.QueueJsonResponse(new { online = true })
            .QueueJsonResponse(new { solar_system_id = Next, station_id = intermediateStation });
        await test.Engine.Get<PositionFeature>().PollPositionsAsync(true, true, default);
        test.Route.Step();
        Assert.Equal([Station], test.Route.Watch.Current!.WaypointLocations);

        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        await test.Check();
        Assert.Equal([Bypass, Station], test.Writes()[^2..]);
        Assert.Equal("Rerouted", test.View()?.Change?.Title);
    }

    [Fact]
    public async Task StopSaveFailureIsVisibleAndTheSameStopCanBeRetried()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-stop-");
        try
        {
            using var test = await ReroutedFlight(folder.FullName);
            var routeId = test.RouteId();
            var file = Assert.Single(folder.GetFiles("route-watch-*.json"));
            var before = await File.ReadAllTextAsync(file.FullName);
            var blocked = Directory.CreateDirectory(file.FullName + ".tmp");

            var error = await Assert.ThrowsAsync<RouteFeature.StopSaveException>(() => test.Stop(routeId));
            Assert.Contains("Stop not saved", error.Message);
            Assert.Equal(before, await File.ReadAllTextAsync(file.FullName));
            Assert.True(test.Route.View(test.Engine.Pilot.Now)!.AutoRerouteStopped);
            Assert.Equal(routeId, test.View()?.Change?.StopRouteId);
            var retry = Assert.IsType<RouteFeature.RouteControl>(test.Route.PhoneRouteControl(test.Engine.Pilot.Now));
            Assert.Equal(routeId, retry.StopRouteId);
            Assert.False(retry.Stopped);
            Assert.DoesNotContain(test.Engine.Get<WriteReceipts>().For(PilotId, "route_watch"), r => r.Outcome == "Auto reroute stopped");

            blocked.Delete();
            await test.Stop(routeId);
            await test.Stop(routeId);
            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(file.FullName));
            Assert.True(saved.RootElement.GetProperty("Stopped").GetBoolean());
            var stopped = Assert.IsType<RouteFeature.RouteControl>(test.Route.PhoneRouteControl(test.Engine.Pilot.Now));
            Assert.Null(stopped.StopRouteId);
            Assert.True(stopped.Stopped);
            Assert.Single(test.Engine.Get<WriteReceipts>().For(PilotId, "route_watch"), r => r.Outcome == "Auto reroute stopped");
            Assert.Equal(3, test.Writes().Length);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task StopDuringTheHourlyLookupPreventsTheQualifiedWrite()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.ReportIntel($"{Next} gate in {Camp} +3 reds");
        await test.PauseFeed(TimeSpan.FromMinutes(1));
        test.HourlyKills(new() { SystemId = Camp, ShipKills = 2 });
        var (entered, release) = test.HoldResponse(request => request.Method == HttpMethod.Get);
        var check = test.Check();
        await entered.WaitAsync(TimeSpan.FromSeconds(5));
        try { await test.Stop(test.RouteId()); }
        finally { release(); }
        await check;

        Assert.True(test.Route.View(test.Engine.Pilot.Now)!.AutoRerouteStopped);
        Assert.Equal("STOPPED", test.View()?.Warning?.Reason);
        Assert.Single(test.Writes());
    }

    [Fact]
    public async Task AStalledPilotWriteDoesNotHoldOtherReroutesOrTheNextMovementTick()
    {
        const long scoutId = PilotId + 1;
        using var test = new Flight();
        await test.Cover();
        var engine = test.Engine;
        var primary = engine.Pilot.Now.Who!;
        var scout = new StoredCharacter(scoutId, "Demo Scout", "refresh-scout", [CharacterDataService.WaypointScope], Now);
        engine.Get<TokenStore>().Upsert(scout);
        engine.Get<EveSsoService>().SeedAccessToken(scoutId, "scout", TimeSpan.FromHours(1));
        engine.Pilot.SetRoster([primary, scout], primary);
        engine.Pilot.SetOnline(true, scoutId);
        engine.Pilot.MoveTo(Start, () => 5, characterId: scoutId);
        await test.Set(Station, End);
        test.Accept(1);
        await test.Route.ApplyAsync(new RouteRequest(End, WaypointId: Station), scoutId, default);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(4);
        var (entered, release) = test.HoldResponse(request => request.Method == HttpMethod.Post
            && request.Headers.Authorization?.Parameter == "test");
        using var stop = new CancellationTokenSource();
        var loop = test.Route.RunAsync(stop.Token);
        try
        {
            engine.Time.Advance(TimeSpan.FromSeconds(2));
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            var scoutWatch = test.Route.WatchFor(engine.Pilot.FixFor(scoutId));
            await WaitFor(() => scoutWatch.Current?.Systems.Contains(Bypass) == true);
            engine.Pilot.MoveTo(Next, () => 5, characterId: scoutId);
            engine.Time.Advance(TimeSpan.FromSeconds(2));
            await WaitFor(() => scoutWatch.Current?.Here == Next);
            Assert.Equal(Start, test.Route.Watch.Current!.Here);
        }
        finally
        {
            stop.Cancel();
            release();
            await loop;
        }

        static async Task WaitFor(Func<bool> ready)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!ready()) await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task AStalledWriteUsesTheBatchBudgetBeforeRecoveringThePreviousQueue()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        var (entered, release) = test.HoldResponse(request => request.Method == HttpMethod.Post);
        var check = test.Check();
        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            test.Engine.Time.Advance(TimeSpan.FromSeconds(20));
            await check.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release(); }

        Assert.Equal([Station, Bypass, Station], test.Writes());
        Assert.All(test.Clears(), value => Assert.True(value));
        Assert.Equal("Waypoints restored", test.View()?.Change?.Detail);
    }

    [Fact]
    public async Task LoweringTheDetourLimitDuringAWriteRestoresThePreviousQueue()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        var (entered, release) = test.HoldResponse(request => request.Method == HttpMethod.Post);
        var check = test.Check();
        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            test.Engine.Get<SettingsStore>().Update(config => config.MaxDetourExtraJumps = 0);
        }
        finally { release(); }
        await check.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([Station, Bypass, Station], test.Writes());
        Assert.All(test.Clears(), clear => Assert.True(clear));
        Assert.Equal([Start, Next, Camp, End], test.Route.Watch.Current!.Systems);
        Assert.Equal("Waypoints restored", test.View()?.Change?.Detail);
    }

    private const string CampFileVariable = "EVEBC_ROUTE_CAMP_FILE";

#if DEBUG
    [Theory]
    [InlineData(1, true, false, RouteFeature.DetourCoverage)]
    [InlineData(1, false, true, RouteFeature.NextGate)]
    [InlineData(1, true, true, null)]
    [InlineData(2, false, false, RouteFeature.DetourCoverage)]
    [InlineData(2, false, true, null)]
    [InlineData(3, false, false, RouteFeature.DetourCoverage)]
    public Task DebugCampFileUsesNormalCoverageAndSafetyChecks(int crossing, bool docked, bool covered, string? blocked)
        => WithCampFile(crossing, async path =>
        {
            var map = Map();
            map.Gates[Start].Add(Spare);
            map.Gates[Spare].Add(Start);
            using var test = new Flight(map: map);
            if (covered) await test.Cover();
            if (docked) await test.Dock();
            await test.Set(Station, End);
            test.Accept(3);
            await test.Check();

            Assert.False(File.Exists(path));
            if (blocked is not null)
            {
                var warning = Assert.IsType<RouteFeature.RouteNotice>(test.View()?.Warning);
                Assert.Equal(crossing, warning.Crossing);
                Assert.Equal(blocked, warning.Reason);
                Assert.Contains("Simulated", warning.Place);
                Assert.Null(test.View()?.Change);
                Assert.Single(test.Writes());
            }
            else
            {
                var change = Assert.IsType<RouteFeature.RouteNotice>(test.View()?.Change);
                Assert.Equal("Rerouted", change.Title);
                Assert.Equal(crossing, change.Crossing);
                Assert.Contains("Simulated", change.Place);
                Assert.True(test.Writes().Length > 1);
                Assert.Equal(Station, test.Writes()[^1]);
            }
        });
#else
    [Fact]
    public Task ReleaseBuildHasNoCampFileHook()
    {
        var assembly = File.ReadAllBytes(typeof(RouteFeature).Assembly.Location);
        Assert.Equal(-1, assembly.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(CampFileVariable)));
        return WithCampFile(1, async path =>
        {
            var map = Map();
            map.Gates[Start].Add(Spare);
            map.Gates[Spare].Add(Start);
            using var test = new Flight(map: map);
            await test.Cover();
            await test.Dock();
            await test.Set(Station, End);
            test.Accept(3);
            await test.Check();

            Assert.True(File.Exists(path));
            Assert.Null(test.View());
            Assert.Single(test.Writes());
        });
    }
#endif

    private static async Task WithCampFile(int crossing, Func<string, Task> check)
    {
        var prior = Environment.GetEnvironmentVariable(CampFileVariable);
        var folder = Directory.CreateTempSubdirectory("evebc-camp-");
        try
        {
            var path = Path.Combine(folder.FullName, "camp.txt");
            await File.WriteAllTextAsync(path, $"{PilotId} {crossing}");
            Environment.SetEnvironmentVariable(CampFileVariable, path);
            await check(path);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CampFileVariable, prior);
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0, End, false)]
    [InlineData(Start, 0, false)]
    [InlineData(Start, End, true)]
    public async Task UnverifiedRouteDoesNotWriteEvenWithSecurityApproval(long position, long destinationSystem, bool append)
    {
        using var test = new Flight(position: position);
        test.Accept(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Route.ApplyAsync(
            new RouteRequest(destinationSystem, WaypointId: Station, AddWaypoint: append, AllowInsecureRoute: true), PilotId, default));
        Assert.Empty(test.Writes());
        Assert.Null(test.Route.Watch.Current);
    }

    [Fact]
    public async Task PhoneStopSurvivesSamePilotCombatAndThenShowsTheStoppedWatch()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        await test.Check();

        var board = test.Engine.Get<BoardComputer>();
        board.UseDemoData();
        await test.CampAt(Start, CommittedGate);
        await test.Check();
        var warning = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Camp ahead", warning.Cue?.Title);
        Assert.Equal(test.View()?.Change?.StopRouteId, warning.RouteControl?.StopRouteId);

        var now = board.UtcNow;
        var log = Path.Combine(test.Engine.GameLogs, $"{now:yyyyMMdd_HHmmss}_{PilotId}.txt");
        await File.WriteAllTextAsync(log, "Listener: Test Pilot\r\n");
        await test.Engine.GameLog.StepAsync(true, default);
        await File.AppendAllLinesAsync(log,
            [$"[ {now:yyyy.MM.dd HH:mm:ss} ] (combat) Warp scramble attempt from Demo Hostile[TEST](Demo Ship) to you!"]);
        await test.Engine.GameLog.StepAsync(true, default);

        var live = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Tackled", live.Cue?.Title);
        var stop = Assert.IsType<RouteFeature.RouteControl>(live.RouteControl);
        Assert.Equal(PilotId, stop.PilotId);
        Assert.Equal(1, stop.ExtraJumps);
        await test.Stop(stop.StopRouteId!.Value);
        var stopped = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Tackled", stopped.Cue?.Title);
        Assert.True(stopped.RouteControl?.Stopped);
        Assert.Null(stopped.RouteControl?.StopRouteId);
        Assert.Equal(live.Route?.Destination, stopped.Route?.Destination);
        Assert.Equal("watching", stopped.Route?.State);
        Assert.Equal([Station, Bypass, Station], test.Writes());
    }

    [Fact]
    public void PlannerKeepsNextHopAndStationAndPricesTheDetour()
    {
        var map = Map();
        var path = new[] { Start, Next, Camp, End };
        var divert = RouteService.Divert(map, path, [new(Station, End, "Station")],
            new Dictionary<(long, long), int> { [(Camp, Next)] = 3 }, 2);
        Assert.NotNull(divert);
        Assert.Equal([Start, Next, Bypass, Rejoin, End], divert.Path);
        Assert.Equal(1, divert.ExtraJumps);
        Assert.Equal([Bypass, Station], divert.Waypoints.Select(w => w.Id));
        Assert.Equal(divert.Path, ShortestThrough(map, Start, divert.Waypoints));
        Assert.Null(RouteService.Divert(map, path, [new(Station, End, "Station")],
            new Dictionary<(long, long), int> { [(Next, Camp)] = 3, [(Bypass, Rejoin)] = 3 }, 2));
        Assert.Null(RouteService.Divert(map, path, [new(Station, End, "Station")],
            new Dictionary<(long, long), int> { [(Start, Next)] = 3 }, 1));
    }

    [Fact]
    public async Task RerouteTakesTheShortestCoveredDetourOnlyWithinTheLimit()
    {
        const long Link = 18, Exit = 19;
        var map = Map();
        map.Systems[Link] = new("Link", 0.5, 1, 1);
        map.Systems[Exit] = new("Exit", 0.5, 1, 1);
        map.Gates[Spare].Add(Link);
        map.Gates[Link] = [Spare, Exit];
        map.Gates[Exit] = [Link, End];
        map.Gates[End].Add(Exit);
        using var flight = new Flight(map: map);
        var settings = flight.Engine.Get<SettingsStore>();
        settings.Update(config => config.MaxDetourExtraJumps = 1);
        await flight.Set(Station, End);
        await flight.CampAt(Camp, ArrivalGate, catchUp: false);
        var feed = flight.Engine.Killfeed;
        feed.DetourCoverageSystems = () => [Spare, Link, Exit];
        await feed.StepRouteHistoryAsync(default);
        await feed.StepFarRouteHistoryAsync(default);
        flight.Accept(2);
        await flight.Check();
        Assert.Equal([Station], flight.Writes());
        Assert.Equal(RouteFeature.DetourLimit, flight.View()?.Warning?.Reason);
        Assert.Equal(2, flight.View()?.Warning?.ExtraJumps);

        settings.Update(config => config.MaxDetourExtraJumps = 2);
        await flight.Check();

        Assert.Equal([Start, Next, Spare, Link, Exit, End], flight.Route.Watch.Current!.Systems);
        Assert.Equal(2, flight.View()?.Change?.ExtraJumps);
        Assert.Equal([Station, Link, Station], flight.Writes());
    }

    [Fact]
    public async Task SettingTheSelectedDetourPinsAndWatchesItsExactCrossings()
    {
        var map = Map();
        using var test = new Flight(map: map);
        var target = new RouteService.Destination(Station, End, "Demo Station");
        var detour = Assert.IsType<RouteService.Diversion>(RouteService.Divert(map, [Start, Next, Camp, End], [target],
            new Dictionary<(long, long), int> { [(Camp, Next)] = 3 }, 2));
        test.Accept(2);

        await RouteService.SetAndWatchAsync(test.Engine.Get<CharacterDataService>(), test.Engine.Get<IBoardComputerView>(),
            PilotId, target, default, path: detour.Path);

        Assert.Equal([Bypass, Station], test.Writes());
        var watch = Assert.IsType<RouteWatch.State>(test.Route.Watch.Current);
        Assert.True(watch.Pinned);
        Assert.Equal([Start, Next, Bypass, Rejoin, End], watch.Systems);
    }

    [Fact]
    public void EqualLengthPathsKeepTheWaypointThatForcesTheFirstHop()
    {
        var map = Map();
        map.Gates[Start].Add(Spare);
        map.Gates[Spare].Add(Start);
        var divert = Assert.IsType<RouteService.Diversion>(RouteService.Divert(map, [Start, Next, Camp, End],
            [new(Station, End, "Station")], new Dictionary<(long, long), int> { [(Camp, Next)] = 3 }, 2));

        Assert.Equal([Next, Bypass, Station], divert.Waypoints.Select(w => w.Id));
        Assert.Equal([Start, Next, Bypass, Rejoin, End], ShortestThrough(map, Start, divert.Waypoints));
    }

    [Theory]
    [InlineData(0.4)]
    [InlineData(0.0)]
    public async Task HighSecRouteUsesTheLongerHighSecDetour(double bypassSecurity)
    {
        const long Link = 18, Exit = 19;
        var map = Map();
        map.Systems[Bypass] = map.Systems[Bypass] with { Security = bypassSecurity };
        map.Systems[Link] = new("Link", 0.5, 1, 1);
        map.Systems[Exit] = new("Exit", 0.45, 1, 1);
        map.Gates[Spare].Add(Link);
        map.Gates[Link] = [Spare, Exit];
        map.Gates[Exit] = [Link, End];
        map.Gates[End].Add(Exit);

        using var test = new Flight(map: map);
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        await test.Check();

        Assert.Equal([Start, Next, Spare, Link, Exit, End], test.Route.Watch.Current!.Systems);
        Assert.Equal([Station, Link, Station], test.Writes());
        Assert.Equal("+2 jumps", test.View()?.Change?.Detail);
    }

    [Theory]
    [InlineData(0.5, 0.4, 0.5, "1 low-sec")]
    [InlineData(0.4, 0.4, 0.4, "2 low-sec")]
    [InlineData(0.4, 0.0, 0.5, "1 null-sec")]
    [InlineData(0.0, 0.4, 0.5, "1 low-sec")]
    public async Task ADetourThatAddsLowOrNullSecIsReportedWithoutWriting(double campSecurity,
        double bypassSecurity, double rejoinSecurity, string securityLabel)
    {
        var map = Map();
        map.Systems[Camp] = map.Systems[Camp] with { Security = campSecurity };
        map.Systems[Bypass] = map.Systems[Bypass] with { Security = bypassSecurity };
        map.Systems[Rejoin] = map.Systems[Rejoin] with { Security = rejoinSecurity };
        using var test = new Flight(map: map, shortest: true);
        await test.Cover();
        await test.Set(Station, End, responses: campSecurity == 0 && bypassSecurity > 0 ? 2 : 1,
            allowInsecureRoute: campSecurity < .45);
        var previous = test.Writes();
        await test.CampAt(Camp, ArrivalGate);
        await test.Check();
        await test.Check();

        var warning = Assert.IsType<RouteFeature.RouteNotice>(test.View()?.Warning);
        Assert.Equal($"2 jumps ahead · Detour +1 · {securityLabel}", warning.Detail);
        Assert.Equal("ADDS LOW-SEC", warning.Reason);
        Assert.Null(warning.StopRouteId);
        Assert.Null(test.View()?.Change);
        Assert.Equal([Start, Next, Camp, End], test.Route.Watch.Current!.Systems);
        Assert.Equal(previous, test.Writes());
        var alert = Assert.Single(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.RerouteWarning);
        Assert.Contains($"Detour +1 · {securityLabel}", alert.Text);
    }

    [Theory]
    [InlineData(0.4, 0.4, "+1 jump")]
    [InlineData(0.4, 0.5, "+1 jump · -1 low-sec")]
    [InlineData(0.0, 0.0, "+1 jump")]
    [InlineData(0.0, 0.5, "+1 jump · -1 null-sec")]
    public async Task EqualOrLowerExposureAllowsReroutingAndReportsReductions(double campSecurity,
        double bypassSecurity, string detail)
    {
        var map = Map();
        map.Systems[Camp] = map.Systems[Camp] with { Security = campSecurity };
        map.Systems[Bypass] = map.Systems[Bypass] with { Security = bypassSecurity };
        using var test = new Flight(map: map, shortest: true);
        await test.Cover();
        await test.Set(Station, End, responses: campSecurity != bypassSecurity ? 2 : 1, allowInsecureRoute: true);
        var previous = test.Writes().Length;
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        await test.Check();

        Assert.Equal([Bypass, Station], test.Writes().Skip(previous));
        Assert.Equal(detail, test.View()?.Change?.Detail);
    }

    [Fact]
    public async Task AnArchiveChangeBlocksRerouteUntilTheEnginePublishesItsMap()
    {
        using var test = new Flight();
        var sde = test.Engine.Get<SdeService>();
        Directory.CreateDirectory(Path.GetDirectoryName(sde.ZipPath)!);
        File.WriteAllText(sde.ZipPath, "old archive");
        test.Engine.Pilot.Now.Sde!.Source = sde.ZipStamp;
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);

        File.WriteAllText(sde.ZipPath, "replacement archive");
        await test.Check();
        Assert.Equal([Station], test.Writes());

        var current = Map();
        current.Source = sde.ZipStamp;
        test.Engine.Pilot.SetSde(current);
        test.Accept(2);
        await test.Check();
        Assert.Equal([Station, Bypass, Station], test.Writes());
        Assert.Equal("Rerouted", test.View()?.Change?.Title);
    }

    [Fact]
    public async Task AnArchiveChangeDuringReroutePreventsRemainingWritesAndStaleRecovery()
    {
        using var test = new Flight();
        var sde = test.Engine.Get<SdeService>();
        Directory.CreateDirectory(Path.GetDirectoryName(sde.ZipPath)!);
        File.WriteAllText(sde.ZipPath, "old archive");
        test.Engine.Pilot.Now.Sde!.Source = sde.ZipStamp;
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(1);

        var (entered, release) = test.HoldResponse(request => request.Method == HttpMethod.Post);
        var check = test.Check();
        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            File.WriteAllText(sde.ZipPath, "replacement archive");
        }
        finally { release(); }
        await check;

        Assert.Equal([Station, Bypass], test.Writes());
        Assert.Equal("Waypoints unconfirmed", test.View()?.Change?.Detail);
        Assert.Null(test.Route.Watch.Current);
    }

    [Fact]
    public async Task LostFeedCoverageDuringReroutePreventsRemainingDetourWrites()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);

        var (entered, release) = test.HoldResponse(request => request.Method == HttpMethod.Post);
        var check = test.Check();
        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            await test.PauseFeed(TimeSpan.FromSeconds(2));
        }
        finally { release(); }
        await check;

        Assert.Equal([Station, Bypass, Station], test.Writes());
        Assert.Equal([true, true, true], test.Clears());
        Assert.Equal("Waypoints restored", test.View()?.Change?.Detail);
    }

    [Fact]
    public async Task AppSetRouteReroutesByDefaultWhileDockedAndPreservesWaypointOrder()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Dock();
        Assert.Equal(PilotSession.Where.Docked, test.Engine.GameLog.Session!.State);
        await test.Set(Next, Next);
        await test.Set(Station, End, append: true, responses: 2, actor: "Codex", source: WriteSource.Assistant);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(3);
        await test.Check();

        var change = Assert.IsType<RouteFeature.RouteNotice>(test.View()?.Change);
        Assert.Equal("Rerouted", change.Title);
        Assert.Equal("Avoided 13 / 12 gate", change.Place);
        Assert.Equal("+1 jump", change.Detail);
        Assert.Equal(1, change.ExtraJumps);
        Assert.Equal("Codex", test.Route.PhoneRoute(test.Engine.Pilot.Now).View?.SetBy);
        Assert.Equal(test.RouteId(), change.StopRouteId);
        Assert.Equal([Start, Next, Bypass, Rejoin, End], test.Route.Watch.Current!.Systems);
        Assert.Equal([Next, Next, Station, Next, Bypass, Station], test.Writes());
        Assert.Equal([true, true, false, true, false, false], test.Clears());
        Assert.All(test.Handler.Requests, request => Assert.Equal("test", request.Headers.Authorization?.Parameter));
        var receipts = test.Engine.Get<WriteReceipts>().For(PilotId, "destination", Station.ToString());
        Assert.Collection(receipts,
            receipt => Assert.Equal(("Board Computer", WriteSource.Computer), (receipt.Actor, receipt.Source)),
            receipt => Assert.Equal(("Added", WriteSource.Assistant), (receipt.Outcome, receipt.Source)));
    }

    [Fact]
    public async Task StopKeepsWaypointsAndWatchAndOnlyAffectsTheAddressedRoute()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        await test.Check();
        var id = test.RouteId();
        var detour = test.Route.Watch.Current;
        Assert.Equal(id, test.View()?.Change?.StopRouteId);
        await Assert.ThrowsAsync<EngineCharacterMismatchException>(() => test.Stop(id, PilotId + 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Stop(Guid.NewGuid()));

        var mcp = await ComputerTools.ComputerWrite(test.Engine.Get<IBoardComputerView>(), test.Engine.Get<SdeService>(),
            "reroute_stop", id.ToString(), characterId: PilotId);
        using var stopped = JsonDocument.Parse(mcp);
        Assert.True(stopped.RootElement.GetProperty("stopped").GetBoolean());
        Assert.Same(detour, test.Route.Watch.Current);
        Assert.Null(test.View()?.Change);
        Assert.Null(Assert.IsType<RouteFeature.RouteNotice>(test.View()?.Warning).StopRouteId);
        Assert.Equal(3, test.Writes().Length);
        using var status = JsonDocument.Parse(JsonSerializer.Serialize(test.Route.Status()));
        Assert.True(status.RootElement.GetProperty("auto_reroute").GetProperty("stopped").GetBoolean());

        await test.CampAt(Bypass, BypassGate);
        await test.Check();
        var warning = Assert.IsType<RouteFeature.RouteNotice>(test.View()?.Warning);
        Assert.Equal("15 / 12 gate", warning.Place);
        Assert.Equal("STOPPED", warning.Reason);
        Assert.Equal("13 / 12 gate", test.View()?.AvoidedCamp?.Place);
        Assert.Null(warning.StopRouteId);
        Assert.Null(test.View()?.Change);
        Assert.Same(detour, test.Route.Watch.Current);
        Assert.Equal(3, test.Writes().Length);

        await test.Set(Station, End);
        Assert.NotEqual(id, test.RouteId());
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Stop(id));
        using var nextStatus = JsonDocument.Parse(JsonSerializer.Serialize(test.Route.Status()));
        Assert.True(nextStatus.RootElement.GetProperty("auto_reroute").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task ANewTripCanRerouteAroundTheSameCampAfterAStop()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        await test.Check();
        var trip = test.Route.Watch.Current!.TripId;
        await test.Stop(test.RouteId());

        await test.Set(Station, End);
        Assert.NotEqual(trip, test.Route.Watch.Current!.TripId);
        test.Accept(2);
        await test.Check();

        Assert.Equal([Station, Bypass, Station, Station, Bypass, Station], test.Writes());
        Assert.Equal(2, test.Engine.Alerts.All.Count(alert => alert.RuleId == RouteFeature.RerouteResult));
    }

    [Fact]
    public async Task ItReroutesOnlyOncePerCampOnTheSameTrip()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        await test.Check();
        var trip = test.Route.Watch.Current!.TripId;

        test.Accept(3);
        await test.Route.ApplyAsync(new RouteRequest(Camp, WaypointId: Camp, AddWaypoint: true, First: true), PilotId, default);
        Assert.Equal(trip, test.Route.Watch.Current!.TripId);
        var writes = test.Writes();
        await test.Check();

        Assert.Equal(RouteFeature.AlreadyRerouted, test.View()?.Warning?.Reason);
        Assert.Equal(writes, test.Writes());
        Assert.Single(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.RerouteResult);
    }

    [Fact]
    public async Task ItCanAvoidTheDepartureGateInTheNextSystem()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Next, DepartureGate);
        test.Accept(2);
        await test.Check();
        Assert.Equal([Station, Bypass, Station], test.Writes());
        Assert.Equal("Avoided 12 / 13 gate", test.View()?.Change?.Place);
    }

    [Theory]
    [InlineData(Start, CommittedGate)]
    [InlineData(Next, ReverseCommittedGate)]
    public async Task TheNextCrossingIsFixedWhenPhaseIsUnknown(long system, long gate)
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(system, gate);
        await test.Check();
        Assert.Equal("NEXT GATE", test.View()?.Warning?.Reason);
        Assert.Null(test.View()?.Change);
        Assert.Single(test.Writes());
    }

    [Fact]
    public async Task AnUnavoidableNextCrossingHoldsEvenWhenALaterCampHasADetour()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Next, ReverseCommittedGate);
        await test.CampAt(Next, DepartureGate);
        test.Accept(2);
        await test.Check();

        await test.Check();
        Assert.Equal([Station], test.Writes());
        Assert.Null(test.View()?.Change);
        var alert = Assert.Single(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.HoldBeforeJump);
        Assert.Equal($"Camp ahead in {Next}. Hold before jumping.", alert.Speech);
        Assert.Equal(AwayAlerts.Gate, alert.Delivery?.Away);
        await test.Log("Autopilot disabled");
        var stop = Assert.Single(test.Stops());
        Assert.Contains($"Camp ahead in {Next}. Autopilot stopped. Hold.", stop.Text);
        Assert.DoesNotContain("Re-engage", stop.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CampBrakeReplaysTheQueueOnceAndRequiresContinuousCoverage(bool outage)
    {
        using var test = new Flight();
        var engine = test.Engine;
        var feed = engine.Killfeed;
        engine.Feed.HasWatermark = engine.EveKill.HasWatermark = false;
        engine.History.Kills = _ => [];
        var board = engine.Get<BoardComputer>();
        board.UseDemoData();
        engine.Get<SettingsStore>().Update(config => config.Voice = true);
        await test.Cover();
        await feed.StepEveKillAsync(default);
        PublishContact(201);
        await feed.StepEveKillAsync(default);
        await test.Set(Camp, Camp);
        await test.Set(Station, End, append: true, responses: 2);
        var route = test.Route.Watch.Current;
        await test.Log("Autopilot engaged");
        await test.CampAt(Next, ReverseCommittedGate);
        var campAt = engine.Time.GetUtcNow();
        test.Accept(2);
        Assert.Equal("Checking camp response. Checking detour.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);

        var (entered, release) = test.HoldResponse(r => r.RequestUri!.Query.Contains("clear_other_waypoints=true"));
        var check = test.Check();
        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Applying camp brake. No safer detour.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);
            await test.Log("Autopilot disabled");
            test.Route.Step();
            Assert.Empty(test.Stops());
        }
        finally { release(); }
        await check;

        Assert.Same(route, test.Route.Watch.Current);
        Assert.Equal([Camp, Camp, Station, Camp, Station], test.Writes());
        Assert.Equal([true, true, false, true, false], test.Clears());
        var brake = Assert.Single(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);
        Assert.Equal($"Camp ahead in {Next}. Autopilot stopped. Hold.", brake.Text);
        Assert.True(brake.Spoken);
        Assert.True(board.CanInterrupt(brake));
        var stoppedPhone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Camp ahead", stoppedPhone.Cue?.Title);
        Assert.Equal("Autopilot stopped. Hold. No safer detour.", stoppedPhone.Cue?.Instruction);
        Assert.False(stoppedPhone.Route?.AutopilotOff);
        Assert.DoesNotContain(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.HoldBeforeJump);

        await test.Log("Autopilot engaged");
        await test.Check();
        Assert.Equal(5, test.Writes().Length);
        Assert.Equal("Autopilot on. Hold.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);
        await test.Log("Autopilot engaged");
        await test.Check();
        var resumed = Assert.Single(engine.Alerts.All, a => a.RuleId == "route.camp_brake_resumed");
        Assert.Equal($"Camp ahead in {Next}. Autopilot on. Hold.", resumed.Speech ?? resumed.Text);
        Assert.True(resumed.Spoken);
        Assert.True(board.CanInterrupt(resumed));
        await test.Log("Autopilot disabled");
        await PollQuietFeedFor(TimeSpan.FromMinutes(1));
        test.Route.Step();
        await test.Check();
        Assert.Empty(test.Stops());
        var stillBrakedPhone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Camp ahead", stillBrakedPhone.Cue?.Title);
        Assert.Equal("Autopilot stopped. Hold. No safer detour.", stillBrakedPhone.Cue?.Instruction);
        Assert.False(stillBrakedPhone.Route?.AutopilotOff);

        if (outage)
        {
            await test.PauseFeed(TimeSpan.FromMinutes(6));
            Assert.True(feed.FeedsDown());
            test.Route.Step();
            await test.Check();
            Assert.True(test.View()?.Warning?.Braked);
            Assert.DoesNotContain(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeClear);

            engine.EveKill.BackingOff = false;
            var reconnected = engine.Time.GetUtcNow().UtcDateTime;
            PublishContact(202);
            await feed.StepEveKillAsync(default);
            Assert.False(feed.FeedsDown());
            Assert.Equal(reconnected, feed.RouteCoveredThrough(Next, reconnected));
            await feed.StepBackfillAsync(default);
            await test.Check();
            Assert.DoesNotContain(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeClear);
        }

        await PollQuietFeedFor(TimeSpan.FromMinutes(7));
        await test.Check();
        var watched = test.Route.View(engine.Pilot.Now)!;
        Assert.Equal("camp", WebUiEndpoints.NextGates(watched)[0].State);
        Assert.DoesNotContain(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeClear);

        await PollQuietFeedFor(campAt.AddMinutes(41) - engine.Time.GetUtcNow());
        engine.Time.Advance(TimeSpan.FromSeconds(30));
        engine.EveKill.ObservationLag = TimeSpan.FromMinutes(1);
        await feed.StepEveKillAsync(default);
        test.RefreshPosition();
        test.Route.Step();
        await test.Check();
        await test.Check();
        var clear = Assert.Single(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeClear);
        Assert.Equal($"{Next} clear. Re-engage autopilot.", clear.Text);
        Assert.True(clear.Spoken);
        Assert.True(board.CanInterrupt(clear));
        Assert.False(board.CanInterrupt(brake));
        var clearPhone = WebUiEndpoints.StatusForPage(board);
        Assert.Null(clearPhone.Cue);
        Assert.True(clearPhone.Route?.AutopilotOff);
        Assert.Empty(test.Stops());
        engine.Time.Advance(TimeSpan.FromSeconds(16));
        Assert.False(feed.FeedsDown());
        Assert.False(board.CanInterrupt(clear));
        Assert.False(WebUiEndpoints.StatusForPage(board).Route?.AutopilotOff);
        engine.EveKill.ObservationLag = TimeSpan.Zero;
        await feed.StepEveKillAsync(default);
        Assert.True(board.CanInterrupt(clear));
        await test.Log("Autopilot engaged");
        Assert.False(board.CanInterrupt(clear));

        void PublishContact(long id) => engine.EveKill.Publish(new LiveKill
        {
            KillmailId = id, Esi = new() { SolarSystemId = Spare, KillmailTime = engine.Time.GetUtcNow().UtcDateTime }
        });

        async Task PollQuietFeedFor(TimeSpan duration)
        {
            var until = engine.Time.GetUtcNow() + duration;
            while (engine.Time.GetUtcNow() < until)
            {
                engine.Time.Advance(TimeSpan.FromSeconds(30));
                await feed.StepEveKillAsync(default);
                await feed.StepBackfillAsync(default);
            }
            test.RefreshPosition();
        }
    }

    [Theory]
    [InlineData("11 gate in 12 +3 reds", 0, false)]
    [InlineData("12 gate in 11 +3 reds", 6, false)]
    [InlineData("11 gate in 12 +3 reds", 0, true)]
    public async Task HostileGateIntelBlocksTheCampBrakeClearCue(string report, int reportAgeMinutes, bool alreadyQueued)
    {
        using var test = new Flight();
        var engine = test.Engine;
        var board = engine.Get<BoardComputer>();
        var settings = engine.Get<SettingsStore>();
        settings.Update(config => config.Voice = true);
        await test.Cover();
        await test.Set(Station, End);
        await test.Log("Autopilot engaged");
        await test.CampAt(Next, ReverseCommittedGate);
        test.Accept(1);
        await test.Check();
        var brake = Assert.Single(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);
        Assert.True(board.CanInterrupt(brake));
        await test.Log("Autopilot disabled");

        await PollUntil(engine.Time.GetUtcNow().AddMinutes(41));

        var clearText = $"{Next} clear. Re-engage autopilot.";
        if (alreadyQueued)
        {
            await test.Check();
            var clear = Assert.Single(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeClear);
            var speech = Assert.Single(engine.Speech.All, item => item.Text == clearText);
            var line = Assert.Single(SpeechArbiter.Compose([speech]));
            Assert.True(board.CanInterrupt(clear));
            Assert.True(line.IsCurrent?.Invoke());

            test.ReportIntel(report, reportAgeMinutes);

            Assert.False(board.CanInterrupt(clear));
            Assert.False(line.IsCurrent?.Invoke());
        }
        else
        {
            test.ReportIntel(report, reportAgeMinutes);
            await test.Check();

            Assert.Null(test.View()?.Warning);
            Assert.DoesNotContain(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeClear);
            Assert.DoesNotContain(engine.Speech.All, item => item.Text == clearText);
        }
        var intel = Assert.Single(engine.Chat.Gates(PilotId, engine.Time.GetUtcNow().UtcDateTime));
        Assert.True(intel.Hostile);
        Assert.DoesNotContain(WebUiEndpoints.PilotCues(board, engine.Pilot.Now, null, null, null, []), cue => cue.Title == clearText);

        if (alreadyQueued) await test.Check();
        await PollUntil(intel.At.AddMinutes(settings.Current.IntelExpiryMinutes));
        Assert.Empty(engine.Chat.Gates(PilotId, engine.Time.GetUtcNow().UtcDateTime));
        await test.Check();

        var clears = engine.Alerts.All.Where(alert => alert.RuleId == RouteFeature.CampBrakeClear).ToArray();
        Assert.Equal(alreadyQueued ? 2 : 1, clears.Length);
        var refreshed = Assert.Single(clears, board.CanInterrupt);
        Assert.Equal(clearText, refreshed.Text);

        async Task PollUntil(DateTimeOffset until)
        {
            while (engine.Time.GetUtcNow() < until)
            {
                engine.Time.Advance(TimeSpan.FromSeconds(30));
                await engine.Killfeed.StepAsync(default);
            }
            test.RefreshPosition();
        }
    }

    [Theory]
    [InlineData(Start, CommittedGate)]
    [InlineData(Next, ReverseCommittedGate)]
    public async Task ReportedCampInvalidatesAQueuedBrakeClearCue(long system, long gate)
    {
        using var test = new Flight();
        var engine = test.Engine;
        var board = engine.Get<BoardComputer>();
        await test.Cover();
        await test.Set(Station, End);
        await test.Log("Autopilot engaged");
        await test.CampAt(Next, ReverseCommittedGate);
        test.Accept(1);
        await test.Check();
        await test.Log("Autopilot disabled");
        await test.Cover();
        await test.Check();
        var clear = Assert.Single(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeClear);
        Assert.True(board.CanInterrupt(clear));

        var at = engine.Time.GetUtcNow().UtcDateTime.AddMinutes(-6);
        engine.Killfeed.Threats.Add(new(at, system, gate, 25, "Frigate", false, []) { VictimId = 103 });
        engine.Killfeed.Threats.Add(new(at, system, gate, 25, "Frigate", false, []) { VictimId = 104 });
        var watched = test.Route.View(engine.Pilot.Now)!;
        var next = WebUiEndpoints.NextGates(watched)[0];
        Assert.Equal("camp", next.State);
        Assert.Equal("possible_camp", next.Evidence?.Kind);
        Assert.False(board.CanInterrupt(clear));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("off")]
    [InlineData("docked")]
    [InlineData("setting")]
    [InlineData("scope")]
    [InlineData("watch only")]
    public async Task IneligibleCampBrakeStillAlertsThePilotToHold(string condition)
    {
        using var test = new Flight();
        if (condition == "watch only") await test.Route.ApplyAsync(new RouteRequest(End, WatchOnly: true), PilotId, default);
        else await test.Set(Station, End);
        if (condition != "unknown") await test.Log(condition == "off" ? "Autopilot disabled" : "Autopilot engaged");
        if (condition == "docked") test.Engine.Pilot.MoveTo(Start, () => 5, docked: true);
        if (condition == "setting") test.Engine.Get<SettingsStore>().Update(config => config.CampBrake = false);
        if (condition == "scope") test.Engine.Pilot.SetWho(test.Engine.Pilot.Now.Who! with { Scopes = [] });

        await test.CampAt(Start, CommittedGate);
        await test.Check();

        Assert.Equal(condition == "watch only" ? [] : [Station], test.Writes());
        Assert.DoesNotContain(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);
        var hold = Assert.Single(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.HoldBeforeJump);
        Assert.Equal($"Camp ahead in {Start}. Hold before jumping.", hold.Speech);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUsableNextGateDetourWritesOnlyTheDetour(bool retry)
    {
        var map = Map();
        map.Gates[Start].Add(Spare);
        map.Gates[Spare].Add(Start);
        using var test = new Flight(map: map);
        await test.Cover();
        await test.Set(Station, End);
        await test.Log("Autopilot warping to gate");
        await test.CampAt(Start, CommittedGate);
        if (retry)
        {
            test.Handler.QueueResponse(HttpStatusCode.Forbidden);
            await test.Check();
            await test.Check();
            Assert.Equal("Reroute failed", test.View()?.Change?.Title);
            Assert.Equal(2, test.Writes().Length);
            test.Engine.Time.Advance(TimeSpan.FromSeconds(10));
        }
        test.Accept(4);
        await test.Check();
        await test.Check();

        Assert.Equal(Spare, test.Route.Watch.Current!.Systems[1]);
        Assert.Equal("Rerouted", test.View()?.Change?.Title);
        Assert.Equal(retry ? 3 : 2, test.Clears().Count(clear => clear));
        Assert.DoesNotContain(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);
    }

    [Fact]
    public async Task CampBrakeDefaultsOnAndCanBeConfiguredThroughMcp()
    {
        using var test = new Flight();
        var settings = test.Engine.Get<SettingsStore>();
        Assert.True(settings.Current.CampBrake);

        await ComputerTools.ComputerWrite(test.Engine.Get<IBoardComputerView>(), test.Engine.Get<SdeService>(),
            "configure", campBrake: false);

        Assert.False(settings.Current.CampBrake);
    }

    [Theory]
    [InlineData(Start, CommittedGate)]
    [InlineData(Next, ReverseCommittedGate)]
    public async Task AConfirmedDockAllowsChangingTheFirstCrossing(long system, long gate)
    {
        var map = Map();
        map.Gates[Start].Add(Spare);
        map.Gates[Spare].Add(Start);
        using var test = new Flight(map: map);
        await test.Cover();
        await test.Set(Station, End);
        await test.Dock();
        await test.CampAt(system, gate);
        test.Accept(4);
        await test.Check();

        Assert.Equal(1, test.View()?.Change?.Crossing);
        Assert.Equal(Spare, test.Route.Watch.Current!.Systems[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUndockOrStaleDockFixKeepsTheFirstCrossing(bool stale)
    {
        var map = Map();
        map.Gates[Start].Add(Spare);
        map.Gates[Spare].Add(Start);
        using var test = new Flight(map: map);
        await test.Cover();
        await test.Set(Station, End);
        await test.Dock();
        if (stale)
        {
            test.Engine.Time.Advance(TimeSpan.FromSeconds(46));
            test.RefreshPosition();
        }
        else test.Engine.Pilot.MoveTo(Start, () => 5, docked: false);
        await test.CampAt(Start, CommittedGate);
        await test.Check();

        Assert.Equal("NEXT GATE", test.View()?.Warning?.Reason);
        Assert.Single(test.Writes());
    }

    [Fact]
    public async Task TheWholeRouteIsAssessedInFlightAndDocked()
    {
        const long far = 18, final = 19, farGate = 50_000_006;
        var map = Map();
        map.Systems[far] = new("Far", 0.5, 1, 1);
        map.Systems[final] = new("Final", 0.5, 1, 1);
        map.Gates[End].Add(far);
        map.Gates[far] = [End, final];
        map.Gates[final] = [far];
        map.GateDestinations[farGate] = far;
        using var test = new Flight(map: map);
        await test.Cover();
        await test.Set(final, final);
        await test.CampAt(final, farGate);
        await test.Check();
        Assert.Equal(5, test.View()?.Warning?.Crossing);
        Assert.Equal(RouteFeature.NoSaferRoute, test.View()?.Warning?.Reason);
        var board = test.Engine.Get<BoardComputer>();
        board.UseDemoData();
        var inFlight = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(["no_kills", "no_kills", "no_kills", "no_kills", "camp"], inFlight.Route!.Gates.Select(gate => gate.State));
        Assert.Equal(RouteFeature.CampAhead, inFlight.Cue?.Title);
        Assert.Equal("No safer detour.", inFlight.Cue?.Instruction);

        await test.Dock();
        await test.Check();
        var docked = test.Route.PhoneRoute(test.Engine.Pilot.Now).View!;
        Assert.Equal([true, true, true, true, true], docked.Checked);
        Assert.Contains(docked.Reports, report => report is { System: "Final", Kind: "likely_camp" });
        Assert.Equal(5, test.View()?.Warning?.Crossing);
        Assert.Equal(RouteFeature.NoSaferRoute, test.View()?.Warning?.Reason);
    }

    [Fact]
    public async Task MissingScopeReportsWaypointAccess()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        test.Engine.Pilot.SetWho(test.Engine.Pilot.Now.Who! with { Scopes = [] });
        await test.CampAt(Camp, ArrivalGate);
        await test.Check();

        Assert.Equal("WAYPOINT ACCESS", test.View()?.Warning?.Reason);
        Assert.Single(test.Writes());
    }

    [Fact]
    public async Task WatchOnlyRoutesWarnAndLeaveWaypointsAlone()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Route.ApplyAsync(new RouteRequest(End, WatchOnly: true), PilotId, default);
        await test.CampAt(Camp, ArrivalGate);
        await test.Check();
        var warning = Assert.IsType<RouteFeature.RouteNotice>(test.View()?.Warning);
        Assert.Null(warning.StopRouteId);
        Assert.Equal("WATCH ONLY", warning.Reason);
        Assert.Null(test.View()?.Change);
        Assert.Empty(test.Writes());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleOrPartialCoveragePreventsRerouting(bool warmed)
    {
        using var test = new Flight();
        if (warmed)
        {
            await test.Cover();
            test.Engine.Time.Advance(TimeSpan.FromMinutes(1));
            test.RefreshPosition();
        }
        else await test.Engine.Killfeed.StepAsync(default);
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate, catchUp: false);
        await test.Check();
        var warning = Assert.IsType<RouteFeature.RouteNotice>(test.View()?.Warning);
        Assert.Equal("Not rerouted", warning.Title);
        Assert.Equal(RouteFeature.DetourCoverage, warning.Reason);
        Assert.Null(warning.StopRouteId);
        Assert.Null(test.View()?.Change);
        Assert.Single(test.Writes());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReroutingRequiresGlobalSwitchAndOnlinePilot(bool enabled, bool online)
    {
        using var test = new Flight(auto: enabled);
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Engine.Pilot.SetOnline(online);
        await test.Check();
        Assert.Equal(enabled ? "PILOT OFFLINE" : "AUTO OFF", test.View()?.Warning?.Reason);
        Assert.Null(test.View()?.Change);
        Assert.Single(test.Writes());
    }

    [Fact]
    public async Task AShortPauseBlocksReroutingUntilCaughtUpThenKeepsTheWarmWindow()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Engine.Feed.BackingOff = true;
        await test.Engine.Killfeed.StepAsync(default);
        await test.Check();
        Assert.Single(test.Writes());

        test.Engine.Feed.BackingOff = false;
        test.Engine.Time.Advance(TimeSpan.FromMinutes(1));
        test.RefreshPosition();
        await test.Engine.Killfeed.StepAsync(default);
        test.Accept(2);
        await test.Check();
        Assert.Equal([Station, Bypass, Station], test.Writes());
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(0, 2)]
    public async Task MatchingIntelAndHourlyActivityPermitReroutingDuringAShortOutage(int ships, int pods)
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.ReportIntel($"{Next} gate in {Camp} +3 reds");
        await test.PauseFeed(TimeSpan.FromMinutes(1));
        test.HourlyKills(new() { SystemId = Camp, ShipKills = ships, PodKills = pods });
        test.Accept(2);

        await test.Check();

        Assert.Equal([Station, Bypass, Station], test.Writes());
        Assert.Equal([Start, Next, Bypass, Rejoin, End], test.Route.Watch.Current!.Systems);
        Assert.Equal("Rerouted", test.View()?.Change?.Title);
        Assert.False(test.Engine.Killfeed.Covers([Next, Bypass], Now.AddMinutes(1), test.Engine.Time.GetUtcNow().UtcDateTime));
        Assert.Equal("/universe/system_kills/", Assert.Single(test.Handler.Requests, r => r.Method == HttpMethod.Get).RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task ColdWatchUsesHistoryBeforeTheProcessStartedAndJoinsItToTheHealthyFeed()
    {
        using var test = new Flight();
        var engine = test.Engine;
        engine.Feed.BackingOff = true;
        await engine.Killfeed.StepEveKillAsync(default);
        await test.Set(Station, End);
        for (var i = 0; i < 13; i++)
        {
            engine.Time.Advance(TimeSpan.FromSeconds(30));
            await engine.Killfeed.StepEveKillAsync(default);
        }
        test.RefreshPosition();
        var now = engine.Time.GetUtcNow().UtcDateTime;
        Assert.All(WebUiEndpoints.NextGates(test.Route.View(engine.Pilot.Now)!), gate => Assert.Equal("unreported", gate.State));

        engine.History.Kills = _ => [];
        await engine.Killfeed.StepBackfillAsync(default);

        Assert.Contains(engine.History.Requests, request => request.From <= now.AddMinutes(-45) && request.Through >= Now);
        var watched = test.Route.View(engine.Pilot.Now)!;
        Assert.Equal("no_kills", WebUiEndpoints.NextGates(watched)[0].State);
        Assert.False(engine.Killfeed.FeedsDown());
    }

    [Fact]
    public async Task WatchImportsAnOverlappingRouteDangerSnapshotFromAnotherClientDuringRestBackoff()
    {
        using var tools = new ReplayEngine(Now, new ComputerConfig());
        var paths = new DataPathOptions(Path.Combine(tools.GameLogs, "shared"));
        var rows = new[] { new EveBoardComputer.Models.ZkillKill
        {
            KillmailId = 181, SolarSystemId = Next, KillmailTime = Now.AddMinutes(-12),
            Zkb = new() { LocationId = ReverseCommittedGate },
            Attackers = [new() { CharacterId = 88 }],
            Victim = new() { ShipTypeId = 25, CharacterId = 44 }
        } };
        using var toolHttp = new HttpClient(new MockHttpMessageHandler().QueueJsonResponse(rows));
        var watchTime = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now.AddMinutes(2));
        var handler = new MockHttpMessageHandler().Queue429(TimeSpan.FromMinutes(15));
        using var watchHttp = new HttpClient(handler);
        using var flight = new Flight(start: Now.AddMinutes(2), history: new ZkillClient(watchHttp, watchTime, paths));
        await flight.Set(Station, End);
        await flight.Engine.Killfeed.StepEveKillAsync(default);
        await flight.Engine.Killfeed.StepBackfillAsync(default);
        Assert.Equal("Retrying", flight.Engine.Killfeed.Diagnostics().Backfill);
        await new ZkillClient(toolHttp, tools.Time, paths).RecentSystemKillWindowAsync(Map(), Next, TimeSpan.FromHours(3), default);
        await flight.Engine.Killfeed.StepBackfillAsync(default);

        var watched = flight.Route.View(flight.Engine.Pilot.Now)!;
        Assert.Equal("kill", WebUiEndpoints.NextGates(watched)[0].State);
        Assert.False(watched.Checked[0]);
        Assert.Equal(Now.AddMinutes(-5), flight.Engine.Killfeed.RouteCoveredThrough(Next, Now.AddMinutes(-40)));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task BriefFeedGapDoesNotSpeakAndASustainedGapWarnsUntilCoverageReturns()
    {
        using var test = new Flight();
        var engine = test.Engine;
        engine.Get<BoardComputer>().UseDemoData();
        engine.Get<SettingsStore>().Update(config => config.Voice = true);
        await test.Cover();
        await test.Set(End, End);

        // A single late poll can take the last head past the 45-second freshness threshold.
        engine.Time.Advance(KillfeedFeature.Freshness);
        test.RefreshPosition();
        test.Route.Step();
        Assert.False(test.Route.View(engine.Pilot.Now)!.CoverageMissing);
        engine.Time.Advance(TimeSpan.FromSeconds(1));
        test.Route.Step();
        Assert.True(test.Route.View(engine.Pilot.Now)!.CoverageMissing);
        Assert.Empty(CoverageSpeech());

        engine.Time.Advance(TimeSpan.FromSeconds(3));
        await engine.Killfeed.StepAsync(default);
        test.Route.Step();
        Assert.False(test.Route.View(engine.Pilot.Now)!.CoverageMissing);
        Assert.Empty(CoverageSpeech());

        engine.Time.Advance(KillfeedFeature.Freshness + TimeSpan.FromSeconds(1));
        test.RefreshPosition();
        test.Route.Step();
        Assert.True(test.Route.View(engine.Pilot.Now)!.CoverageMissing);
        engine.Time.Advance(TimeSpan.FromSeconds(9));
        test.Route.Step();
        Assert.Empty(CoverageSpeech());

        engine.Time.Advance(TimeSpan.FromSeconds(1));
        test.Route.Step();
        test.Route.Step();
        var warning = Assert.Single(CoverageSpeech());
        Assert.True(warning.IsCurrent?.Invoke());

        await engine.Killfeed.StepAsync(default);
        Assert.False(warning.IsCurrent?.Invoke());

        IEnumerable<SpeechArbiter.Item> CoverageSpeech()
            => engine.Speech.All.Where(item => item.Text == "Route watch has no coverage.");
    }

    [Fact]
    public async Task CampBrakeStillAppliesDuringWholeRouteCoverageLoss()
    {
        var log = new BrakeLogger();
        using var flight = new Flight(routeLogger: log);
        var engine = flight.Engine;
        await flight.Cover();
        await flight.Set(Station, End);
        await flight.Log("Autopilot engaged");
        flight.Route.Step();

        engine.Time.Advance(KillfeedFeature.Freshness + TimeSpan.FromSeconds(1));
        flight.RefreshPosition();
        flight.Route.Step();
        flight.Route.Step();
        Assert.All(flight.Route.View(engine.Pilot.Now, wholeRoute: true)!.Checked, covered => Assert.False(covered));
        var lost = Assert.Single(log.Messages, line => line.Contains("Whole-route coverage lost"));
        Assert.Contains("4 stale system windows", lost);
        foreach (var source in new[] { "R2Z2", "EVE-KILL SSE", "EVE-KILL poll", "killmail.stream", "zKillboard backfill", "EVE-KILL history" })
            Assert.Contains(source, lost);

        await flight.CampAt(Next, ReverseCommittedGate, catchUp: false);
        Assert.Contains(flight.Route.View(engine.Pilot.Now)!.Reports, report => report.Kind == "likely_camp");
        flight.Accept(1);
        await flight.Check();
        Assert.Equal([Station, Station], flight.Writes());
        Assert.True(flight.View()?.Warning?.Braked);
        Assert.Single(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);
        Assert.DoesNotContain(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeClear);

        await engine.Killfeed.StepAsync(default);
        flight.Route.Step();
        flight.Route.Step();
        var returned = Assert.Single(log.Messages, line => line.Contains("Whole-route coverage returned"));
        Assert.Contains("R2Z2 Live (contact 0s, coverage 0s)", returned);
        Assert.Contains("4 stale system windows", returned);
    }

    [Fact]
    public async Task QuietR2z2FrontierAllowsCoveredDetour()
    {
        using var flight = new Flight();
        var engine = flight.Engine;
        engine.Feed.HasWatermark = false;
        engine.Feed.FreshFrontier = true;
        await engine.Killfeed.StepAsync(default);
        engine.Feed.Publish(new LiveKill
        {
            KillmailId = 100,
            Esi = new() { KillmailTime = Now, SolarSystemId = ReplayEngine.Jita }
        });
        await engine.Killfeed.StepAsync(default);
        await flight.Cover();
        await flight.Set(Station, End);
        await flight.CampAt(Camp, ArrivalGate);

        flight.Accept(2);
        await flight.Check();

        Assert.Equal([Station, Bypass, Station], flight.Writes());
        Assert.Equal("Rerouted", flight.View()?.Change?.Title);
        Assert.Null(engine.Killfeed.CoveredThrough(Camp, Now));
    }

    [Fact]
    public async Task BlindManagedWatchKeepsTheRouteAndWarnsOnPhoneDesktopAndVoice()
    {
        using var test = new Flight();
        var engine = test.Engine;
        engine.Feed.BackingOff = engine.EveKill.BackingOff = true;
        await engine.Killfeed.StepAsync(default);
        await engine.Killfeed.StepEveKillAsync(default);
        var board = engine.Get<BoardComputer>();
        board.UseDemoData();
        engine.Get<SettingsStore>().Update(config => config.Voice = true);
        await test.Set(Station, End);
        await test.Log("Autopilot engaged");
        test.Route.Step();
        Assert.DoesNotContain(engine.Alerts.All, alert => alert.RuleId == RouteFeature.CoverageLost);
        engine.Time.Advance(TimeSpan.FromSeconds(10));
        test.Route.Step();
        await test.Check();

        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(new("Not watching", "No coverage"), phone.Cue);
        Assert.All(phone.Route!.Gates, gate => Assert.Equal("unreported", gate.State));
        var watch = test.Route.View(engine.Pilot.Now)!;
        var desktop = EveBoardComputer.Desktop.RouteWatchCard.Build("Test Pilot", watch, null, true, Now)!;
        Assert.Contains("Not watching", desktop.State);
        Assert.False(desktop.Healthy);
        Assert.NotEmpty(desktop.Crossings);
        var speech = Assert.Single(engine.Speech.All, item => item.Text == "Route watch has no coverage.");
        Assert.True(speech.IsCurrent?.Invoke());
        Assert.Equal([Station], test.Writes());
        using var status = JsonDocument.Parse(await ComputerTools.Computer(engine.Get<IBoardComputerView>(), action: "route"));
        Assert.True(status.RootElement.GetProperty("watching").GetBoolean());
        Assert.Equal("unreported", status.RootElement.GetProperty("state").GetString());
        Assert.True(status.RootElement.GetProperty("route").GetProperty("following").GetBoolean());
    }

    [Theory]
    [InlineData(false, 25, "kill")]
    [InlineData(true, 1, "kill")]
    [InlineData(true, 45, "kill")]
    [InlineData(false, 46, "no_kills")]
    public async Task CoveredGateShowsSingleLossForTheDisplayWindow(bool pod, int ageMinutes, string state)
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        var engine = test.Engine;
        var at = engine.Time.GetUtcNow().UtcDateTime.AddMinutes(-ageMinutes);
        engine.Killfeed.Threats.Add(new(at, Next, ReverseCommittedGate, pod ? ThreatField.CapsuleGroup : 25,
            pod ? "Capsule" : "Frigate", pod, []) { VictimId = 101 });

        var watched = test.Route.View(engine.Pilot.Now)!;
        Assert.True(watched.Checked[0]);
        var gate = WebUiEndpoints.NextGates(watched)[0];
        Assert.Equal(state, gate.State);
        Assert.Equal(state == "kill" ? 1 : (int?)null, gate.Evidence?.Kills);
    }

    [Theory]
    [InlineData(false, "unreported")]
    [InlineData(true, "no_kills")]
    public async Task QuietIntelOnBothSidesDoesNotChangeGateCoverage(bool covered, string state)
    {
        using var test = new Flight();
        if (covered) await test.Cover();
        await test.Set(Station, End);
        var engine = test.Engine;
        test.ReportIntel($"{Camp} gate in {Next} clr");
        test.ReportIntel($"{Next} gate in {Camp} clr");
        var reports = engine.Chat.Gates(PilotId, engine.Time.GetUtcNow().UtcDateTime);
        Assert.Equal(2, reports.Count);
        Assert.All(reports, report => Assert.False(report.Hostile));

        var route = test.Route.View(engine.Pilot.Now)!;
        Assert.Empty(route.Reports);
        var gate = WebUiEndpoints.NextGates(route)[1];
        Assert.Equal(state, gate.State);
        Assert.Equal(covered, gate.Checked);

        using var status = JsonDocument.Parse(await ComputerTools.Computer(engine.Get<IBoardComputerView>(), action: "route"));
        Assert.Equal(state, status.RootElement.GetProperty("route").GetProperty("ahead")[1].GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("13 +3 reds", 0, true, 1)]
    [InlineData("14 gate in 13 +3 reds", 0, true, 1)]
    [InlineData("12 gate in 13 clear", 0, true, 1)]
    [InlineData("12 gate in 13 +3 reds", 6, true, 1)]
    [InlineData("12 gate in 13 +3 reds", 0, false, 1)]
    [InlineData("12 gate in 13 +3 reds", 0, true, 3)]
    public async Task UnmatchedIntelOrInsufficientHistoryLeavesTheOutageBlocked(string report, int intelAgeMinutes,
        bool warm, int outageMinutes)
    {
        using var test = new Flight();
        if (warm) await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.ReportIntel(report, intelAgeMinutes);
        await test.PauseFeed(TimeSpan.FromMinutes(outageMinutes));

        await test.Check();

        Assert.Equal(RouteFeature.DetourCoverage, test.View()?.Warning?.Reason);
        Assert.Single(test.Writes());
        Assert.DoesNotContain(test.Handler.Requests, request => request.Method == HttpMethod.Get);
    }

    [Theory]
    [InlineData(Camp, 0, 30, false)]
    [InlineData(Bypass, 2, 30, false)]
    [InlineData(Camp, 2, 61, false)]
    [InlineData(Camp, 2, 30, true)]
    public async Task UnconfirmedHourlyActivityLeavesTheOutageBlocked(long system, int ships, int snapshotAge, bool unavailable)
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.ReportIntel($"{Next} gate in {Camp} +3 reds");
        await test.PauseFeed(TimeSpan.FromMinutes(1));
        if (unavailable) test.Handler.Queue500();
        else test.HourlyKills(new() { SystemId = system, ShipKills = ships, NpcKills = 2 }, snapshotAge);

        await test.Check();
        await test.Check();

        Assert.Equal(RouteFeature.DetourCoverage, test.View()?.Warning?.Reason);
        Assert.Single(test.Writes());
        Assert.Single(test.Handler.Requests, r => r.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task APartialWriteRestoresThePreviousWaypoints()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Handler.QueueResponse(HttpStatusCode.NoContent).QueueResponse(HttpStatusCode.Forbidden).QueueResponse(HttpStatusCode.NoContent);
        await test.Check();
        Assert.Equal([Station, Bypass, Station, Station], test.Writes());
        Assert.Equal([true, true, false, true], test.Clears());
        Assert.Equal("Reroute failed", test.View()?.Change?.Title);
        Assert.Equal([Start, Next, Camp, End], test.Route.Watch.Current!.Systems);
        var board = test.Engine.Get<BoardComputer>();
        board.UseDemoData();
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Camp ahead", phone.Cue?.Title);
        Assert.Equal("Route change failed. Previous route kept.", phone.Cue?.Instruction);
        Assert.Equal("watching", phone.Route?.State);
        await test.Check();
        Assert.Equal(4, test.Writes().Length);
    }

    [Fact]
    public async Task AFailedRerouteCanSucceedOnRetry()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Handler.QueueResponse(HttpStatusCode.Forbidden);
        await test.Check();
        Assert.Equal("Reroute failed", test.View()?.Change?.Title);
        await test.Check();
        Assert.Equal(2, test.Writes().Length);

        test.Engine.Time.Advance(TimeSpan.FromSeconds(10));
        test.Accept(2);
        await test.Check();
        Assert.Equal("Rerouted", test.View()?.Change?.Title);
        Assert.Equal([Station, Bypass, Bypass, Station], test.Writes());
    }

    [Fact]
    public async Task RerouteRetriesAreBoundedPerTripAndResetForANewTrip()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            test.Handler.QueueResponse(HttpStatusCode.Forbidden);
            await test.Check();
            test.Engine.Time.Advance(TimeSpan.FromSeconds(10));
        }
        await test.Check();

        Assert.Equal([Station, Bypass, Bypass, Bypass], test.Writes());
        Assert.Equal("WAYPOINT ACCESS", test.View()?.Warning?.Reason);

        await test.Set(End, End);
        test.Accept(2);
        await test.Check();

        Assert.Equal([Station, Bypass, Bypass, Bypass, End, Bypass, End], test.Writes());
        Assert.Equal("Rerouted", test.View()?.Change?.Title);
    }

    [Fact]
    public async Task APartialWriteWithUnconfirmedRestorationClearsTheManagedRoute()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Handler.QueueResponse(HttpStatusCode.NoContent).QueueResponse(HttpStatusCode.Forbidden)
            .QueueResponse(HttpStatusCode.Forbidden);
        await test.Check();
        Assert.Equal("Waypoints unconfirmed", test.View()?.Change?.Detail);
        Assert.Null(test.Route.Watch.Current);
        var board = test.Engine.Get<BoardComputer>();
        board.UseDemoData();
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Camp ahead", phone.Cue?.Title);
        Assert.Equal("Route change failed. Check your route in EVE.", phone.Cue?.Instruction);
        Assert.Equal("unavailable", phone.Route?.State);

        test.Engine.Time.Advance(TimeSpan.FromSeconds(10));
        await test.Check();
        Assert.Equal([Station, Bypass, Station, Station], test.Writes());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APartialPinnedDestinationWriteReportsAcknowledgedWaypointsAndRecovery(bool restored)
    {
        var map = Map();
        map.Systems[Camp] = map.Systems[Camp] with { Security = 0.4 };
        using var test = new Flight(map: map, shortest: true);
        await test.Set(Next, Next);
        var before = test.Route.Watch.Current;
        test.Handler.QueueResponse(HttpStatusCode.NoContent).QueueResponse(HttpStatusCode.Forbidden)
            .QueueResponse(restored ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden);

        var view = test.Engine.Get<IBoardComputerView>();
        var (result, failed) = await ToolRunner.WithErrorTrackingAsync(() => new ValueTask<string>(ToolRunner.RunAsync<object>(async () =>
            await view.RouteAsync(new RouteRequest(End, WaypointId: Station, AllowInsecureRoute: true), default, PilotId))));

        Assert.True(failed);
        Assert.Contains("Partial waypoint write", result);
        Assert.Contains($"EVE acknowledged waypoint IDs {Camp} during the update", result);
        Assert.Contains(restored ? "Previous waypoints restored" : "Check the route in EVE before retrying", result);
        Assert.Same(restored ? before : null, test.Route.Watch.Current);
        Assert.Equal([Next, Camp, Station, Next], test.Writes());
        Assert.Equal([true, true, false, true], test.Clears());
    }

    [Fact]
    public async Task AJumpOffThePinnedPathEndsTheWatch()
    {
        var map = Map();
        map.Systems[Camp] = map.Systems[Camp] with { Security = 0.4 };
        using var test = new Flight(map: map, shortest: true);
        await test.Set(Station, End, responses: 2, allowInsecureRoute: true);
        test.Engine.Pilot.MoveTo(Next, 5);
        test.Route.Step();
        var first = Assert.IsType<RouteWatch.State>(test.Route.Watch.Current);
        Assert.True(first.Pinned);
        Assert.Equal(Next, first.Here);

        test.Engine.Pilot.MoveTo(Bypass, 5);
        test.Route.Step();
        Assert.Null(test.Route.Watch.Current);
        Assert.Equal([Camp, Station], test.Writes());
    }

    [Fact]
    public async Task StopKeepsTheOriginalCampVisibleThroughItsExpiry()
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        await test.Check();
        await test.Check(); // The detour no longer passes the camp.
        Assert.Null(test.View()?.Warning);

        var stopped = test.Route.StopReroute(PilotId, test.RouteId());
        var warning = Assert.IsType<RouteFeature.RouteNotice>(stopped.Warning);
        Assert.Equal("13 / 12 gate", warning.Place);
        Assert.Null(warning.StopRouteId);
        Assert.Null(warning.Detail);
        Assert.Null(stopped.Change);
        Assert.Single(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.RerouteStopped);
        test.Engine.Time.SetUtcNow(warning.Expires!.Value.AddTicks(-1));
        await test.Check();
        Assert.Equal(warning, test.View()?.Warning);
        test.Engine.Time.Advance(TimeSpan.FromTicks(1));
        Assert.Null(test.View());
    }

    [Theory]
    [InlineData(false, Start, false)]
    [InlineData(true, Bypass, false)]
    [InlineData(true, Bypass, true)]
    public async Task RestartRestoresTheWaypointOrderPathAndStopState(bool stopped, long position, bool clearBeforeStep)
    {
        var folder = Directory.CreateTempSubdirectory("evebc-route-");
        try
        {
            var map = Map();
            map.Systems[End] = map.Systems[End] with { Name = "End" };
            Guid routeId;
            DateTime restartAt;
            using (var before = new Flight(folder: folder.FullName, map: map))
            {
                await before.Cover();
                await before.Set(Station, End);
                await before.CampAt(Camp, ArrivalGate);
                before.Accept(2);
                await before.Check();
                routeId = before.RouteId();
                if (stopped) await before.Stop(routeId);
                restartAt = before.Engine.Time.GetUtcNow().UtcDateTime.AddSeconds(15);
            }

            var snapshot = Assert.Single(folder.GetFiles("route-watch-*.json"));
            var legacy = JsonNode.Parse(await File.ReadAllTextAsync(snapshot.FullName))!;
            legacy["Destination"] = Station.ToString();
            legacy["Waypoints"]!.AsArray()[^1]!["Name"] = Station.ToString();
            await File.WriteAllTextAsync(snapshot.FullName, legacy.ToJsonString());

            using var after = new Flight(folder: folder.FullName, start: restartAt, position: 0, map: map);
            using var pending = JsonDocument.Parse(JsonSerializer.Serialize(after.Route.Status()));
            Assert.False(pending.RootElement.GetProperty("watching").GetBoolean());
            after.Engine.Pilot.MoveTo(position, 5);
            Assert.Equal(routeId, after.RouteId());
            using var resumed = JsonDocument.Parse(JsonSerializer.Serialize(after.Route.Status()));
            Assert.True(resumed.RootElement.GetProperty("watching").GetBoolean());
            Assert.Equal(stopped, resumed.RootElement.GetProperty("auto_reroute").GetProperty("stopped").GetBoolean());
            Assert.False(resumed.RootElement.GetProperty("auto_reroute").GetProperty("enabled").GetBoolean());
            Assert.Equal("End station", resumed.RootElement.GetProperty("destination").GetString());
            Assert.Equal([Start, Next, Bypass, Rejoin, End], after.Route.Watch.Current!.Systems);
            Assert.Equal(position, after.Route.Watch.Current.Here);
            long[] expectedWaypoints = position == Start ? [Bypass, Station] : [Station];
            using var persisted = JsonDocument.Parse(await File.ReadAllTextAsync(snapshot.FullName));
            Assert.Equal(expectedWaypoints, persisted.RootElement.GetProperty("Waypoints").EnumerateArray()
                .Select(point => point.GetProperty("Id").GetInt64()));
            Assert.Equal("End station", persisted.RootElement.GetProperty("Waypoints")[expectedWaypoints.Length - 1].GetProperty("Name").GetString());
            Assert.Null(after.Route.PhoneRouteControl(after.Engine.Pilot.Now)?.StopRouteId);
            if (stopped)
                Assert.Equal("13 / 12 gate", after.View()?.Warning?.Place);
            else
                Assert.Null(after.View()?.Change);
            if (clearBeforeStep) after.Route.Apply(new RouteRequest(0, Clear: true));
            after.Route.Step();
            Assert.Equal(stopped && !clearBeforeStep, after.Engine.Alerts.All.Any(alert => alert.RuleId == RouteFeature.RerouteWarning));
            await after.Cover();
            await after.CampAt(Bypass, BypassGate);
            await after.Check();
            Assert.Empty(after.Writes());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task RestartLeavesAnotherPilotAloneAndDiscardsAnOffRouteWatch()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-route-");
        try
        {
            using (var before = new Flight(folder: folder.FullName))
                await before.Set(Station, End);
            using var after = new Flight(folder: folder.FullName, position: Spare, pilotId: PilotId + 1);
            after.Route.Step();
            Assert.Null(after.Route.Watch.Current);
            Assert.Single(folder.GetFiles("route-watch-*.json"));
            after.Engine.Pilot.SetWho(new(PilotId, "Test Pilot", "", [], Now));
            after.Engine.Pilot.MoveTo(Spare, 5);
            after.Route.Step();
            Assert.Null(after.Route.Watch.Current);
            Assert.Empty(folder.GetFiles("route-watch-*.json"));
            Assert.Empty(after.Writes());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task LowSecRequiresApprovalEvenWhenItIsTheOnlyPath()
    {
        var map = Map();
        map.Systems[Camp] = map.Systems[Camp] with { Security = .4 };
        map.Gates[Next].Remove(Bypass);
        map.Gates[Spare].Remove(Bypass);
        using var test = new Flight(map: map);
        var path = new List<long> { Start, Next, Camp, End };
        var request = new RouteRequest(End, WaypointId: Station, Systems: path, RequireFollowed: true);

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => test.Route.ApplyAsync(request, PilotId, default));
        Assert.Contains("1 low-sec", failure.Message);
        Assert.Empty(test.Writes());
        Assert.Null(test.Route.Watch.Current);

        test.Accept(1);
        await test.Route.ApplyAsync(request with { AllowInsecureRoute = true }, PilotId, default);
        Assert.Equal([Station], test.Writes());
        Assert.Equal(path, test.Route.Watch.Current!.Systems);
    }

    [SdeFact]
    public async Task AmarrToDodixiePinsSaferByDefault()
    {
        var sdeService = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var map = await sdeService.GetAsync();
        var origin = map.SystemByName["Amarr"];
        var destination = map.SystemByName["Dodixie"];
        var safer = Assert.IsType<List<long>>(Galaxy.Route(map, origin, destination, secure: true));
        Assert.Equal(default, Galaxy.CountSecurity(map, safer.Skip(1)));
        Assert.True(safer.Count > Galaxy.Route(map, origin, destination)!.Count);

        using var test = new Flight(position: origin, map: map);
        await test.Set(destination, destination, responses: safer.Count);
        var watch = Assert.IsType<RouteWatch.State>(test.Route.Watch.Current);
        Assert.Equal(safer, watch.Systems);
        Assert.True(watch.Pinned);
        AssertPinned(map, safer, test.Writes());
    }

    [SdeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmarrToDodixieAndItsDetourArePinnedInEveryPreference(bool fromRouteCheck)
    {
        var sdeService = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var map = await sdeService.GetAsync();
        var origin = map.SystemByName["Amarr"];
        var sarum = map.SystemByName["Sarum Prime"];
        var alkabsi = map.SystemByName["Alkabsi"];
        var destination = map.SystemByName["Dodixie"];
        var path = Assert.IsType<List<long>>(Galaxy.Route(map, origin, destination));
        Assert.Equal([origin, sarum, alkabsi], path.Take(3));
        Assert.Equal(14, path.Count - 1);

        using var test = new Flight(position: origin, map: map, sde: sdeService);
        test.Accept(path.Count);
        var view = test.Engine.Get<IBoardComputerView>();
        var characters = test.Engine.Get<CharacterDataService>();
        if (fromRouteCheck)
            await RouteService.SetAndWatchAsync(characters, view, PilotId, new(destination, destination, "Dodixie"),
                default, path: path, allowInsecureRoute: true);
        else
        {
            var result = await ActionTools.SetDestination(characters, characters.Search, sdeService, "Dodixie",
                character: PilotId.ToString(), computer: view, allowInsecureRoute: true,
                checkedRoute: new(PilotId, destination, path));
            Assert.Contains("\"watching\":true", result);
        }

        var initial = Assert.IsType<RouteWatch.State>(test.Route.Watch.Current);
        Assert.Equal(path, initial.Systems);
        Assert.True(initial.Pinned);
        var initialPins = test.Writes();
        AssertPinned(map, path, initialPins);

        await test.Cover();
        var arrivalGate = map.GateDestinations.First(gate => gate.Value == sarum).Key;
        await test.CampAt(alkabsi, arrivalGate);
        test.Accept(path.Count * 2);
        await test.Check();

        var detour = Assert.IsType<RouteWatch.State>(test.Route.Watch.Current);
        Assert.Equal("Rerouted", test.View()?.Change?.Title);
        Assert.Equal(initial.TripId, detour.TripId);
        Assert.Equal(sarum, detour.Systems[1]);
        Assert.Equal(19, detour.JumpsLeft);
        Assert.DoesNotContain((sarum, alkabsi), detour.Systems.Zip(detour.Systems.Skip(1)));
        var originalSecurity = Galaxy.CountSecurity(map, path.Skip(1));
        Assert.True(Galaxy.CountSecurity(map, detour.Systems.Skip(1)).FitsWithin(originalSecurity));
        AssertPinned(map, detour.Systems, test.Writes().Skip(initialPins.Length));
    }

    private static void AssertPinned(SdeLite map, IReadOnlyList<long> expected, IEnumerable<long> waypoints)
    {
        foreach (var preference in Enum.GetValues<Galaxy.RoutePreference>())
            foreach (var penalty in new[] { 0, 50, 100 })
                Assert.Equal(expected, RouteThrough(map, expected[0], waypoints, preference, penalty));
    }

    private static List<long> ShortestThrough(SdeLite map, long origin, IEnumerable<RouteService.Destination> waypoints)
        => RouteThrough(map, origin, waypoints.Select(waypoint => waypoint.SystemId!.Value), Galaxy.RoutePreference.Shortest, 50);

    private static List<long> RouteThrough(SdeLite map, long origin, IEnumerable<long> waypoints, Galaxy.RoutePreference preference, int penalty)
    {
        var path = new List<long> { origin };
        foreach (var waypoint in waypoints)
            path.AddRange(Galaxy.Route(map, path[^1], waypoint, preference, penalty)!.Skip(1));
        return path;
    }

    [Theory]
    [InlineData("Autopilot engaged")]
    [InlineData("Jumping from 11 to 12")]
    [InlineData("Docked at Test Station")]
    [InlineData("clear")]
    public async Task StopRemindsOnTheConfiguredIntervalUntilTravelResumesOrTheWatchEnds(string cancel)
    {
        using var test = new Flight();
        var board = test.Engine.Get<BoardComputer>();
        board.UseDemoData();
        test.Engine.Get<SettingsStore>().Update(config => { config.Voice = true; config.AutopilotReminderSeconds = 150; });
        await test.Set(End, End);
        test.Engine.Time.Advance(TimeSpan.FromSeconds(5));
        await test.Log("Autopilot disabled", "Autopilot disabled");
        test.Route.Step();
        var first = Assert.Single(test.Stops());
        Assert.Equal("Autopilot off at 11, 3 jumps left. Re-engage.", first.Text);
        Assert.True(first.Spoken);
        Assert.Equal(AwayAlerts.Autopilot, first.Delivery?.Away);
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(new("Not watching", "No coverage"), phone.Cue);
        Assert.True(phone.Route?.AutopilotOff);
        test.Engine.Time.Advance(TimeSpan.FromSeconds(149));
        test.RefreshPosition();
        test.Route.Step();
        Assert.Single(test.Stops());
        test.Engine.Time.Advance(TimeSpan.FromSeconds(1));
        test.Route.Step();
        var latest = test.Stops()[1];
        Assert.Equal(first.Delivery!.Incident, latest.Delivery!.Incident);
        if (cancel == "clear") test.Route.Apply(new RouteRequest(0, Clear: true));
        else await test.Log(cancel);
        Assert.False(board.CanInterrupt(latest));
        test.Engine.Time.Advance(TimeSpan.FromSeconds(20));
        test.Route.Step();
        Assert.Equal(2, test.Stops().Length);
    }

    [Theory]
    [InlineData("stop", false)]
    [InlineData("stop", true)]
    [InlineData("reminder", false)]
    [InlineData("reminder", true)]
    [InlineData("camp brake", false)]
    [InlineData("camp brake", true)]
    public async Task RoutePublicationAllowsConcurrentPlaybackValidationAndIntakeOrMute(string publication, bool mute)
    {
        using var test = new Flight(start: Now.AddMinutes(-ThreatField.CampWindowMinutes), realSpeech: true);
        await test.Cover();
        var board = test.Engine.Get<BoardComputer>();
        board.UseDemoData();
        board.Settings.Update(config => config.Voice = true);
        await test.Set(End, End);
        if (publication == "reminder")
        {
            await test.Log("Autopilot disabled");
            await test.Cover(board.Config.AutopilotReminderSeconds);
        }
        if (publication == "camp brake")
        {
            await test.Log("Autopilot engaged");
            await test.CampAt(Next, ReverseCommittedGate);
            test.Accept(1);
        }
        Assert.Equal([true, true, true], test.Route.View(test.Engine.Pilot.Now)!.Checked);

        var timeout = TimeSpan.FromSeconds(5);
        var speech = test.Engine.Get<SpeechService>();
        var published = new TaskCompletionSource<Alert>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublisher = new ManualResetEventSlim();
        board.AlertRaised += alert =>
        {
            if (alert.RuleId != (publication == "camp brake" ? RouteFeature.CampBrakeStopped : RouteFeature.AutopilotStopped)) return;
            published.SetResult(alert);
            releasePublisher.Wait(timeout * 3);
        };
        await speech.RunAudioAsync(async (session, stop) =>
        {
            var publish = Task.Run(async () =>
            {
                if (publication == "camp brake") await test.Check();
                else if (publication == "reminder") test.Route.Step();
                else test.Route.ObserveAutopilot(PilotId, false, false, Now);
            });
            try
            {
                var alert = await published.Task.WaitAsync(timeout);
                Assert.True(session.Queue.Reader.TryRead(out var cue));
                Assert.Equal(alert.Speech ?? alert.Text, cue.Text);
                await SpeechService.RunWorkersAsync(ct => speech.IntakeLoop(session, ct), _ => CheckPlayback(session, cue), stop);
            }
            finally
            {
                releasePublisher.Set();
                await publish.WaitAsync(timeout);
            }
        }, CancellationToken.None);
        Assert.DoesNotContain(test.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.CoverageLost);

        async Task CheckPlayback(SpeechService.AudioSession session, SpeechArbiter.Item cue)
        {
            var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var validated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseValidation = new ManualResetEventSlim();
            session.Arbiter.Add(cue with { IsCurrent = () =>
            {
                checking.TrySetResult();
                var current = cue.IsCurrent!();
                validated.TrySetResult(current);
                releaseValidation.Wait(timeout * 3);
                return current;
            } }, -1);
            var due = cue.At.AddSeconds(1);
            var take = Task.Run(() => session.Arbiter.Take(due));
            try
            {
                await checking.Task.WaitAsync(timeout);
                var interrupt = Task.Run(async () =>
                {
                    if (mute) speech.MuteFor(TimeSpan.FromMinutes(1));
                    else
                    {
                        speech.Say("Test.");
                        Assert.True(await session.Signal.WaitAsync(timeout)); // Intake has added the line.
                    }
                });
                await Task.WhenAll(validated.Task, interrupt).WaitAsync(timeout);
                Assert.True(await validated.Task);
            }
            finally
            {
                releaseValidation.Set();
                await take.WaitAsync(timeout);
            }

            Assert.Equal(mute ? [] : new[] { cue.Text }, (await take).Select(line => line.Text));
            Assert.Equal(mute ? [] : new[] { "Test." }, session.Arbiter.Take(due).Select(line => line.Text));
        }
    }

    [Fact]
    public async Task InTheDestinationSystemTheStopLastsUntilDockingAtTheStation()
    {
        using var test = new Flight(position: End);
        await test.Set(Station, End);
        await test.Log("Autopilot disabled");
        Assert.Contains("Waypoints updated.", Assert.Single(test.Stops()).Text);
        Assert.DoesNotContain("Next gate", test.Stops()[0].Text);
        await test.Log("Docked at Test Station");
        test.Engine.Pilot.MoveTo(End, () => 5, docked: true, dockedLocation: Station);
        test.Engine.Time.Advance(TimeSpan.FromSeconds(20));
        test.Route.Step();
        Assert.Null(test.Route.Watch.Current);
        Assert.Single(test.Stops());
    }

    [Fact]
    public async Task OrdinaryAutopilotStopDoesNotRepeatDuringTheRecordedMinute()
    {
        using var test = new Flight();
        await test.Set(End, End);
        test.Engine.Time.Advance(TimeSpan.FromSeconds(5));
        await test.Log("Autopilot disabled");
        for (var i = 0; i < 3; i++)
        {
            test.Engine.Time.Advance(TimeSpan.FromSeconds(20));
            test.RefreshPosition();
            test.Route.Step();
            Assert.Single(test.Stops());
        }
        for (var i = 0; i < 10; i++)
        {
            test.Engine.Time.Advance(TimeSpan.FromSeconds(30));
            test.RefreshPosition();
            test.Route.Step();
        }
        Assert.Equal(2, test.Stops().Length);
    }

    [Fact]
    public async Task RouteListsRemainingPinsAndExplainsEveryBoardWaypointStop()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, $"autopilot-hint-{PilotId}"), "");
            for (var trip = 0; trip < 2; trip++)
            {
                using var test = new Flight(folder: folder);
                var board = test.Engine.Get<BoardComputer>();
                board.UseDemoData();
                test.Accept(2);
                await test.Route.ApplyAsync(new RouteRequest(End, Systems: [Start, Next, Bypass, Rejoin, End],
                    WaypointId: End), PilotId, default);
                var pins = new[] { Bypass.ToString() };
                var status = JsonSerializer.SerializeToElement(test.Route.Status()).GetProperty("route");
                Assert.Equal(pins, status.GetProperty("autopilot_stops").EnumerateArray().Select(v => v.GetString()));
                Assert.False(WebUiEndpoints.StatusForPage(board).Route?.AutopilotOff);
                Assert.Equal(pins, test.Route.View(test.Engine.Pilot.Now)?.Stops);
                test.Engine.Time.Advance(TimeSpan.FromSeconds(5));
                await test.Log("Autopilot engaged", "Jumping from 11 to 12", "Jumping from 12 to 15",
                    "Autopilot disabled - Waypoint reached");
                test.Route.Step();
                var stop = Assert.Single(test.Stops());
                Assert.Contains("board waypoint", stop.Text);
                Assert.Contains("Disable Autopilot at each Waypoint", stop.Text);
                Assert.Equal(stop.Text, WebUiEndpoints.StatusForPage(board).Route?.WaypointStop);
                Assert.Equal(stop.Text, test.Route.View(test.Engine.Pilot.Now)?.WaypointStop);
                Assert.DoesNotContain(test.Engine.Alerts.All, a => a.RuleId == "nav.arrived");
                Assert.Empty(test.Route.View(test.Engine.Pilot.Now)!.Stops);
                test.Engine.Time.Advance(TimeSpan.FromSeconds(20));
                test.Route.Step();
                Assert.Single(test.Stops());
                await test.Log("Autopilot engaged", "Jumping from 15 to 16", "Jumping from 16 to 14",
                    "Autopilot disabled - Waypoint reached");
                test.Route.Step();
                Assert.Single(test.Stops());
                Assert.Null(test.Route.Watch.Current);
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("approach")]
    [InlineData("fork")]
    [InlineData("clear")]
    [InlineData("off")]
    [InlineData("dock")]
    public async Task PendingDetourWaitsForTheForkUnlessTheWriteIsFree(string action)
    {
        const long origin = 18;
        var map = Map();
        map.Systems[origin] = new("Origin", 0.5, 1, 1);
        map.Gates[origin] = [Start];
        map.Gates[Start].Add(origin);
        using var test = new Flight(position: origin, map: map);
        await test.Cover();
        await test.Set(Station, End);
        await test.Log("Autopilot engaged");
        await test.CampAt(Camp, ArrivalGate);
        await test.Check();
        Assert.Single(test.Writes());
        switch (action)
        {
            case "clear":
            case "approach":
                if (action == "clear")
                {
                    for (var i = 0; i < ThreatField.RouteCampLifetime.TotalSeconds / 30; i++)
                    {
                        test.Engine.Time.Advance(TimeSpan.FromSeconds(30));
                        await test.Engine.Killfeed.StepAsync(default);
                    }
                    test.RefreshPosition();
                }
                test.Engine.Pilot.MoveTo(Start, 5);
                break;
            case "fork":
                test.Engine.Pilot.MoveTo(Next, 5);
                break;
            case "off":
                await test.Log("Autopilot disabled");
                break;
            case "dock":
                await test.Log("Docked at Test Station");
                break;
        }
        test.Accept(2);
        await test.Check();
        if (action == "clear")
        {
            Assert.Single(test.Writes());
            Assert.Null(test.View());
        }
        else
        {
            Assert.Equal([Station, Bypass, Station], test.Writes());
            Assert.Equal([true, true, false], test.Clears());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopDuringTheWaypointBurstExplainsTheFinishedDetour(bool readAfterBurst)
    {
        using var test = new Flight();
        await test.Cover();
        await test.Set(Station, End);
        await test.Log("Autopilot engaged");
        await test.CampAt(Camp, ArrivalGate);
        test.Accept(2);
        var (entered, release) = test.HoldResponse(r => r.RequestUri!.Query.Contains("clear_other_waypoints=false"));
        var check = test.Check();
        var disabledAt = test.Engine.Time.GetUtcNow().UtcDateTime;
        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5));
            if (!readAfterBurst) await test.Log("Autopilot disabled");
            test.Engine.Time.Advance(TimeSpan.FromSeconds(3));
            test.Route.Step();
            Assert.Empty(test.Stops());
        }
        finally { release(); }
        await check;
        if (readAfterBurst) await test.LogAt(disabledAt, "Autopilot disabled");
        test.Route.Step();
        Assert.Equal("Detour set around 13. Re-engage autopilot. Next gate 12.", Assert.Single(test.Stops()).Text);
    }

    [Fact]
    public async Task IdenticalQueueSkipsTheWriteAndWaypointOnlyReportsClearingAWatch()
    {
        using var test = new Flight();
        await test.Set(Station, End);
        await test.Set(Station, End, responses: 0);
        Assert.Single(test.Writes());
        Assert.NotNull(test.Route.Watch.Current);
        test.Accept(1);
        var result = await test.Route.ApplyAsync(new RouteRequest(Bypass, WaypointId: Bypass, WaypointOnly: true,
            AddWaypoint: true), PilotId, default);
        Assert.Equal("Route watch cleared", JsonSerializer.SerializeToElement(ComputerTools.RouteAcknowledgement(result))
            .GetProperty("note").GetString());
        Assert.Null(test.Route.Watch.Current);
    }

    internal static async Task<Flight> ReroutedFlight(string folder)
    {
        var flight = new Flight(folder: folder);
        try
        {
            await flight.Cover();
            await flight.Set(Station, End);
            await flight.CampAt(Camp, ArrivalGate);
            flight.Accept(2);
            await flight.Check();
            return flight;
        }
        catch
        {
            flight.Dispose();
            throw;
        }
    }

    internal sealed class Flight : IDisposable
    {
        internal ReplayEngine Engine { get; }
        internal MockHttpMessageHandler Handler { get; }
        internal RouteFeature Route { get; }
        internal Flight(bool? auto = null, string? folder = null, DateTime? start = null, long position = Start,
            long pilotId = PilotId, SdeLite? map = null, bool shortest = false, SdeService? sde = null, bool realSpeech = false,
            IKillHistory? history = null, Guid? grant = null, ILogger<RouteFeature>? routeLogger = null)
        {
            Handler = new MockHttpMessageHandler();
            var config = new ComputerConfig();
            if (auto is { } enabled) config.AutoReroute = enabled;
            if (shortest) config.ShortestRoutePilots.Add(pilotId);
            Engine = new ReplayEngine(start ?? Now, config, configure: b =>
            {
                b.Services.AddSingleton(sp => new EsiClient(new HttpClient(Handler), new EsiClientOptions { CheckRouteHealth = false },
                    NullLogger<EsiClient>.Instance, sp.GetRequiredService<TimeProvider>()));
                b.Services.AddSingleton(new SsoOptions { ClientId = "test", TokenFile = b.Configuration["EveSso:TokenFile"] });
                if (folder is not null) b.Services.AddSingleton(new ComputerOptions { DataPath = folder });
                if (sde is not null) b.Services.AddSingleton(sde);
                if (history is not null) b.Services.AddSingleton(history);
                if (routeLogger is not null) b.Services.AddSingleton(routeLogger);
                if (realSpeech) b.Services.AddSingleton<ISpeechOutput>(sp => sp.GetRequiredService<SpeechService>());
            });
            var pilot = new StoredCharacter(pilotId, "Test Pilot", "refresh", [.. SsoOptions.DefaultScopes, CharacterDataService.WaypointScope], DateTimeOffset.UtcNow);
            if (grant is { } id) pilot = pilot with { GrantId = id };
            Engine.Get<TokenStore>().Upsert(pilot);
            Engine.Get<EveSsoService>().SeedAccessToken(pilotId, "test", TimeSpan.FromHours(2));
            Engine.Pilot.SetWho(pilot);
            Engine.Pilot.SetOnline(true);
            Engine.Pilot.SetSde(map ?? Map());
            if (position != 0) Engine.Pilot.MoveTo(position, 5);
            Route = Engine.Get<RouteFeature>();
        }

        internal Alert[] Stops() => Engine.Alerts.All.Where(a => a.RuleId == RouteFeature.AutopilotStopped).ToArray();

        internal Task Log(params string[] lines) => LogAt(Engine.Time.GetUtcNow().UtcDateTime, lines);

        internal async Task LogAt(DateTime at, params string[] lines)
        {
            var file = Path.Combine(Engine.GameLogs, $"20261129_190000_{PilotId}.txt");
            if (!File.Exists(file))
            {
                await File.WriteAllTextAsync(file, "Listener: Test Pilot\r\n");
                await Engine.GameLog.StepAsync(true, default);
            }
            await File.AppendAllLinesAsync(file, lines.Select(text => $"[ {at:yyyy.MM.dd HH:mm:ss} ] (notify) {text}"));
            await Engine.GameLog.StepAsync(true, default);
        }

        internal async Task Dock()
        {
            var at = Engine.Time.GetUtcNow().UtcDateTime;
            var log = Path.Combine(Engine.GameLogs, $"{at:yyyyMMdd_HHmmss}_{PilotId}.txt");
            await File.WriteAllTextAsync(log, "Gamelog" + Environment.NewLine);
            await Engine.GameLog.StepAsync(true, default);
            await File.AppendAllLinesAsync(log, [$"[ {at:yyyy.MM.dd HH:mm:ss} ] (notify) Docked at Test Station"]);
            await Engine.GameLog.StepAsync(true, default);
        }

        internal async Task Cover(int seconds = ThreatField.CampWindowMinutes * 60)
        {
            await Engine.Killfeed.StepAsync(default);
            while (seconds > 0)
            {
                var step = Math.Min(30, seconds);
                Engine.Time.Advance(TimeSpan.FromSeconds(step));
                await Engine.Killfeed.StepAsync(default);
                seconds -= step;
            }
            RefreshPosition();
        }

        internal void RefreshPosition()
        {
            foreach (var fix in Engine.Pilot.Pilots())
            {
                Engine.Pilot.SetOnline(fix.Online, fix.Who!.CharacterId);
                if (fix.SystemId != 0)
                    Engine.Pilot.MoveTo(fix.SystemId, () => fix.Radius, characterId: fix.Who!.CharacterId);
            }
        }

        internal async Task CampAt(long system, long gate, bool catchUp = true)
        {
            var now = Engine.Time.GetUtcNow().UtcDateTime;
            var attackers = new List<ThreatField.Attacker> { new(9, 8, null, 27, "Battleship", false) };
            Engine.Killfeed.Threats.Add(new(now.AddSeconds(-50), system, gate, 25, "Frigate", false, attackers, now) { VictimId = 101 });
            Engine.Killfeed.Threats.Add(new(now.AddSeconds(-20), system, gate, 26, "Cruiser", false, attackers, now) { VictimId = 102 });
            if (catchUp) await Engine.Killfeed.StepAsync(default);
        }

        internal void ReportIntel(string message, int ageMinutes = 0)
        {
            var at = Engine.Time.GetUtcNow().AddMinutes(-ageMinutes);
            Engine.Chat.HandleIntel("intel", $"[ {at:yyyy.MM.dd HH:mm:ss} ] Scout > {message}");
        }

        internal async Task PauseFeed(TimeSpan gap)
        {
            Engine.Feed.BackingOff = true;
            Engine.EveKill.BackingOff = true;
            Engine.Time.Advance(gap);
            RefreshPosition();
            await Engine.Killfeed.StepAsync(default);
            await Engine.Killfeed.StepEveKillAsync(default);
        }

        internal void HourlyKills(SystemKills row, int ageMinutes = 30)
            => Handler.QueueResponse(HttpStatusCode.OK, new[] { row }, cacheControl: "max-age=900",
                lastModified: Engine.Time.GetUtcNow().AddMinutes(-ageMinutes));

        internal (Task Entered, Action Release) HoldResponse(Func<HttpRequestMessage, bool> match)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Handler.BeforeResponse = (request, ct) =>
            {
                if (!match(request) || !entered.TrySetResult()) return Task.CompletedTask;
                return release.Task.WaitAsync(ct);
            };
            return (entered.Task, () => release.TrySetResult());
        }

        internal void Accept(int count)
        {
            for (var i = 0; i < count; i++) Handler.QueueResponse(HttpStatusCode.NoContent);
        }

        internal Task Set(long id, long system, bool append = false, int responses = 1, string actor = "You",
            WriteSource source = WriteSource.Manual, bool allowInsecureRoute = false)
        {
            Accept(responses);
            return Route.ApplyAsync(new RouteRequest(system, AddWaypoint: append, DestinationName: id.ToString(), WaypointId: id, Actor: actor,
                    AttributionSource: source, AllowInsecureRoute: allowInsecureRoute),
                PilotId, default);
        }
        internal Task Check() => Route.CheckRerouteAsync(default);
        internal RouteFeature.RerouteState? View() => Route.RerouteView(Engine.Pilot.Now);
        internal Task Stop(Guid id, long pilot = PilotId)
            => Route.ApplyAsync(new RouteRequest(0, StopRerouteId: id), pilot, default);
        internal Guid RouteId()
        {
            using var status = JsonDocument.Parse(JsonSerializer.Serialize(Route.Status()));
            return status.RootElement.GetProperty("auto_reroute").GetProperty("route_id").GetGuid();
        }
        private IEnumerable<HttpRequestMessage> WaypointRequests() => Handler.Requests.Where(r => r.Method == HttpMethod.Post);
        internal long[] Writes() => WaypointRequests().Select(r => long.Parse(r.RequestUri!.Query.Split("destination_id=")[1].Split('&')[0])).ToArray();
        internal bool[] Clears() => WaypointRequests().Select(r => r.RequestUri!.Query.Contains("clear_other_waypoints=true")).ToArray();
        public void Dispose() => Engine.Dispose();
    }
}
