using EveBoardComputer.Computer;
using EveBoardComputer.Auth;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.Logging.Abstractions;
using Killmail = EveBoardComputer.Models.Killmail;
using LiveKill = EveBoardComputer.Models.LiveKill;
using ZkillKill = EveBoardComputer.Models.ZkillKill;

namespace EveBoardComputer.Tests.Computer;

/// <summary>
/// Route checks on autopilot: the route set through our tools, followed jump by jump (with the
/// client's safer/shorter preference inferred from a jump off the plan), and the spoken warning
/// before jumping into a camp.
/// </summary>
public sealed class RouteWatchTests
{
    // Alpha - Bravo - Charlie - Delta through high-sec, or Alpha - Lima (low-sec) - Delta
    private const long Alpha = 1, Bravo = 2, Charlie = 3, Delta = 4, Lima = 5, Echo = 6;
    private const long CharlieToBravo = 50_000_032, CharlieToDelta = 50_000_034, DeltaToCharlie = 50_000_043;
    private static readonly DateTime T0 = new(2026, 11, 29, 19, 0, 0, DateTimeKind.Utc);

    private static SdeLite Map()
    {
        var sde = new SdeLite
        {
            Systems =
            {
                [Alpha] = new("Alpha", 0.9, 1, Alpha), [Bravo] = new("Bravo", 0.8, 1, Bravo), [Charlie] = new("Charlie", 0.7, 1, Charlie),
                [Delta] = new("Delta", 0.6, 1, Delta), [Lima] = new("Lima", 0.3, 1, Lima), [Echo] = new("Echo", 0.9, 1, Echo),
            },
            Gates =
            {
                [Alpha] = [Bravo, Lima, Echo], [Bravo] = [Alpha, Charlie], [Charlie] = [Bravo, Delta],
                [Delta] = [Charlie, Lima], [Lima] = [Alpha, Delta], [Echo] = [Alpha],
            },
            GateDestinations = { [CharlieToBravo] = Bravo, [CharlieToDelta] = Delta, [DeltaToCharlie] = Charlie },
            Types = { [587] = new("Rifter", 25, true, 27289), [16240] = new("Catalyst", 420, true, 55000) },
            Groups = { [25] = new("Frigate", 6), [420] = new("Destroyer", 6) }
        };
        sde.Index();
        return sde;
    }

    private static readonly SdeLite Sde = Map();
    private static List<long>? Plan(long a, long b, bool secure) => Galaxy.Route(Sde, a, b, secure);

    [Fact]
    public void Galaxy_Route_ShortestOrSafer()
    {
        Assert.Equal([Alpha, Lima, Delta], Galaxy.Route(Sde, Alpha, Delta));
        Assert.Equal([Alpha, Bravo, Charlie, Delta], Galaxy.Route(Sde, Alpha, Delta, secure: true));
        Assert.Null(Galaxy.Route(Sde, Alpha, 999));
    }

    [Fact]
    public void SaferPrefersThreeJumpsThroughLowSecOverTwoThroughNullSec()
    {
        var sde = Map();
        sde.Systems[Lima] = new("Lima", 0, 1, 1);
        sde.Systems[Bravo] = new("Bravo", 0.44, 1, 1);

        Assert.Equal([Alpha, Lima, Delta], Galaxy.Route(sde, Alpha, Delta));
        Assert.Equal([Alpha, Bravo, Charlie, Delta], Galaxy.Route(sde, Alpha, Delta, secure: true));
    }

    private const long Turnur = 30002086, Alsavoinon = 30003836;

    private static SdeLite ZarzakhMap()
    {
        var sde = new SdeLite
        {
            Systems =
            {
                [Turnur] = new("Turnur", 0.3, 1, 1), [Galaxy.Zarzakh] = new("Zarzakh", -1, 1, 1),
                [Alsavoinon] = new("Alsavoinon", 0.3, 1, 1),
            },
            Gates =
            {
                [Turnur] = [Galaxy.Zarzakh], [Galaxy.Zarzakh] = [Turnur, Alsavoinon], [Alsavoinon] = [Galaxy.Zarzakh]
            }
        };
        sde.Index();
        return sde;
    }

    [Fact]
    public void ZarzakhIsAnEndpointAndAnActiveLockUsesTheEntryGate()
    {
        var map = ZarzakhMap();
        Assert.Null(Galaxy.Route(map, Turnur, Alsavoinon));
        Assert.DoesNotContain(Alsavoinon, Galaxy.Distances(map, Turnur, 5, false).Keys);
        Assert.Equal([Turnur, Galaxy.Zarzakh], Galaxy.Route(map, Turnur, Galaxy.Zarzakh));
        Assert.Equal(1, Galaxy.Distances(map, Turnur, 5, false)[Galaxy.Zarzakh]);

        Assert.Equal([Galaxy.Zarzakh, Turnur], Galaxy.Route(map, Galaxy.Zarzakh, Turnur, zarzakhExitSystem: Turnur));
        Assert.Null(Galaxy.Route(map, Galaxy.Zarzakh, Alsavoinon, zarzakhExitSystem: Turnur));
        var locked = Galaxy.Distances(map, Galaxy.Zarzakh, 5, false, Turnur);
        Assert.Equal(1, locked[Turnur]);
        Assert.DoesNotContain(Alsavoinon, locked.Keys);
    }

    [SdeFact]
    public async Task RealGateGraphDoesNotOfferTheTurnurZarzakhShortcut()
    {
        var sde = await new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance).GetAsync();
        var turnur = sde.SystemByName["Turnur"];
        var alsavoinon = sde.SystemByName["Alsavoinon"];
        Assert.Equal(Galaxy.Zarzakh, sde.SystemByName["Zarzakh"]);
        Assert.Equal([turnur, Galaxy.Zarzakh], Galaxy.Route(sde, turnur, Galaxy.Zarzakh));
        Assert.Equal([Galaxy.Zarzakh, turnur], Galaxy.Route(sde, Galaxy.Zarzakh, turnur, zarzakhExitSystem: turnur));
        Assert.DoesNotContain(alsavoinon, Galaxy.Distances(sde, turnur, 2, false).Keys);
        Assert.True(Galaxy.Route(sde, turnur, alsavoinon) is null or { Count: > 3 });
    }

    [Fact]
    public void RouteWatchAndPilotDistancesUseTheLoggedEntryUntilTheLockExpires()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetSde(ZarzakhMap());
        replay.Pilot.MoveTo(Galaxy.Zarzakh, 5); // ESI can report arrival before the log is read
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(Alsavoinon));
        Assert.Equal([Galaxy.Zarzakh, Alsavoinon], route.Watch.Current!.Systems);

        replay.Get<PositionFeature>().MovedByLog(null, Galaxy.Zarzakh, Turnur, T0, undocked: false);
        route.Step();
        Assert.Empty(route.Watch.Current!.Systems);
        Assert.Null(replay.Pilot.JumpsTo(Alsavoinon));
        Assert.DoesNotContain(Alsavoinon, replay.Pilot.Now.Near.Keys);

        route.Apply(new RouteRequest(Turnur));
        Assert.Equal([Galaxy.Zarzakh, Turnur], route.Watch.Current!.Systems);
        Assert.Equal(1, replay.Pilot.JumpsTo(Turnur));

        replay.Time.Advance(TimeSpan.FromHours(6));
        route.Apply(new RouteRequest(Alsavoinon));
        Assert.Equal([Galaxy.Zarzakh, Alsavoinon], route.Watch.Current!.Systems);
        Assert.Equal(1, replay.Pilot.JumpsTo(Alsavoinon));
        Assert.Equal(1, replay.Pilot.Now.Near[Alsavoinon]);
    }

    [Fact]
    public void AJumpOffThePlan_TheOtherPreference_IsInferred()
    {
        var w = new RouteWatch();
        w.Set(Alpha, Delta, false, false, null, Plan, T0);
        Assert.Equal([Alpha, Lima, Delta], w.Current!.Systems);       // planned shortest

        // The client flies the safer route: Bravo is where the secure plan from Alpha goes
        Assert.Equal(RouteWatch.Change.Replanned, w.Moved(Bravo, Plan, T0.AddMinutes(1)));
        var s = w.Current!;
        Assert.Equal((true, "inferred", true), (s.Secure, s.Source, s.Following));
        Assert.Equal([Bravo, Charlie, Delta], s.Systems);
        Assert.Equal([new RouteWatch.Leg(1, Bravo, Charlie, Delta), new RouteWatch.Leg(2, Charlie, Delta, null)], w.Ahead(3));

        Assert.Equal(RouteWatch.Change.OnRoute, w.Moved(Charlie, Plan, T0.AddMinutes(2)));
        Assert.Equal(1, w.Current!.JumpsLeft);
        Assert.Equal(RouteWatch.Change.Arrived, w.Moved(Delta, Plan, T0.AddMinutes(3)));
        Assert.Null(w.Current);
    }

    [Fact]
    public void FlyingElsewhere_StopsTheWarnings_ThenDropsTheRoute()
    {
        var w = new RouteWatch();
        w.Set(Alpha, Delta, false, false, [Alpha, Bravo, Charlie, Delta], Plan, T0);
        Assert.Equal("set", w.Current!.Source);
        Assert.Equal(RouteWatch.Change.Replanned, w.Moved(Echo, Plan, T0.AddMinutes(1)));   // neither plan goes there
        Assert.False(w.Current!.Following);
        Assert.Equal(RouteWatch.Change.OnRoute, w.Moved(Alpha, Plan, T0.AddMinutes(2)));  // on the new plan from Echo: following again
        Assert.True(w.Current!.Following);

        // Three unexplained jumps in a row: the pilot is going somewhere else
        Assert.Equal(RouteWatch.Change.Replanned, w.Moved(Echo, Plan, T0.AddMinutes(3)));
        w.Set(Alpha, Delta, false, false, [Alpha, Bravo, Charlie, Delta], Plan, T0.AddMinutes(4));
        Assert.Equal(RouteWatch.Change.Replanned, w.Moved(Lima, Plan, T0.AddMinutes(5)));
        Assert.Equal(RouteWatch.Change.Replanned, w.Moved(Alpha, Plan, T0.AddMinutes(6)));
        Assert.Equal(RouteWatch.Change.Left, w.Moved(Echo, Plan, T0.AddMinutes(7)));
        Assert.Null(w.Current);

        // And a route nobody flew for hours is forgotten
        w.Set(Alpha, Delta, false, false, null, Plan, T0);
        Assert.Equal(RouteWatch.Change.Left, w.Moved(Lima, Plan, T0 + RouteWatch.Idle + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Waypoints_AreFlownInOrder()
    {
        var w = new RouteWatch();
        w.Set(Alpha, Delta, false, false, null, Plan, T0);
        w.Set(Alpha, Charlie, addWaypoint: true, first: true, null, Plan, T0);
        Assert.Equal([Charlie, Delta], w.Current!.Destinations);
        Assert.Equal([Alpha, Bravo, Charlie, Delta], w.Current.Systems);
        w.Moved(Bravo, Plan, T0.AddMinutes(1));
        Assert.Equal(RouteWatch.Change.Waypoint, w.Moved(Charlie, Plan, T0.AddMinutes(2)));
        Assert.Equal([Delta], w.Current!.Destinations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateLoggedCrossingRetiresItsWaypointWithoutRewindingThePlan(bool appendWaypoint)
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Delta));
        route.Apply(new(Bravo, AddWaypoint: true, First: true));
        Assert.Equal([Alpha, Bravo, Charlie, Delta], route.Watch.Current!.Systems);

        replay.Time.Advance(TimeSpan.FromSeconds(10));
        replay.Pilot.MoveTo(Charlie, 5);
        route.Step();
        Assert.Equal([Bravo, Delta], route.Watch.Current!.Destinations);

        replay.Time.Advance(TimeSpan.FromSeconds(1));
        replay.Pilot.MoveTo(Bravo, 5, T0.AddSeconds(4), Alpha);
        route.Step();
        var confirmed = route.Watch.Current!;
        Assert.Equal([Delta], confirmed.Destinations);
        Assert.Equal(Charlie, confirmed.Here);
        Assert.Equal(T0.AddSeconds(10), confirmed.LastMove);

        replay.Pilot.MoveTo(Charlie, 5, T0.AddSeconds(7), Bravo);
        route.Step();
        if (appendWaypoint)
        {
            route.Apply(new(Lima, AddWaypoint: true));
            Assert.Equal([Delta, Lima], route.Watch.Current!.Destinations);
            Assert.Equal([Charlie, Delta, Lima], route.Watch.Current.Systems);
        }

        replay.Time.Advance(TimeSpan.FromSeconds(2));
        replay.Pilot.MoveTo(Delta, 5, T0.AddSeconds(12), Charlie);
        route.Step();
        if (appendWaypoint)
        {
            Assert.Equal([Lima], route.Watch.Current!.Destinations);
            replay.Time.Advance(TimeSpan.FromSeconds(2));
            replay.Pilot.MoveTo(Lima, 5, T0.AddSeconds(14), Delta);
            route.Step();
        }
        Assert.Null(route.Watch.Current);
        Assert.Equal("arrived", route.View(replay.Pilot.Now)!.State);
    }

    [Fact]
    public void LateCrossingCannotRetireALaterWaypointInTheSameSystem()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Bravo));
        route.Apply(new(Charlie, AddWaypoint: true));
        route.Apply(new(Bravo, AddWaypoint: true));
        route.Apply(new(Delta, AddWaypoint: true));
        Assert.Equal([Alpha, Bravo, Charlie, Bravo, Charlie, Delta], route.Watch.Current!.Systems);

        replay.Time.Advance(TimeSpan.FromSeconds(10));
        replay.Pilot.MoveTo(Bravo, 5);
        replay.Time.Advance(TimeSpan.FromSeconds(2));
        replay.Pilot.MoveTo(Charlie, 5);
        route.Step();
        Assert.Equal([Bravo, Delta], route.Watch.Current!.Destinations);

        replay.Time.Advance(TimeSpan.FromSeconds(1));
        replay.Pilot.MoveTo(Bravo, 5, T0.AddSeconds(9), Alpha);
        replay.Pilot.MoveTo(Charlie, 5, T0.AddSeconds(11), Bravo);
        route.Step();
        Assert.Equal([Bravo, Delta], route.Watch.Current!.Destinations);

        replay.Time.Advance(TimeSpan.FromSeconds(2));
        replay.Pilot.MoveTo(Bravo, 5, T0.AddSeconds(14), Charlie);
        route.Step();
        Assert.Equal([Delta], route.Watch.Current!.Destinations);
    }

    private static ThreatField.Kill GateKill(DateTime at, long system, long gate, bool pod = false) =>
        new(at, system, gate, pod ? ThreatField.CapsuleGroup : 25, pod ? "Capsule" : "Rifter", pod,
            [new(11, 900, 99, 420, "Catalyst", false), new(12, 900, 99, 420, "Catalyst", false), new(13, 900, 99, 420, "Catalyst", false)]) { VictimId = at.Ticks };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewUsesThePilotsOriginAndOnlyReportsGatesOnThePath(bool signedOut)
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        using var _ = esi;
        var at = DateTime.UtcNow.AddMinutes(-9);
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var map = Map();
        map.Systems[Bravo] = map.Systems[Bravo] with { ConstellationId = Charlie };
        handler.QueueJsonResponse(new Killmail { KillmailId = 1, SolarSystemId = Charlie, KillmailTime = at });
        var kills = new MockHttpMessageHandler().QueueJsonResponse(new[]
        {
            new ZkillKill { KillmailId = 1, SolarSystemId = Charlie, Zkb = new() { LocationId = CharlieToBravo, Hash = hash } },
            new ZkillKill { KillmailId = 2, SolarSystemId = Charlie, Zkb = new() { LocationId = CharlieToBravo } },
            new ZkillKill { KillmailId = 3, SolarSystemId = Charlie, Zkb = new() { LocationId = CharlieToDelta }, KillmailTime = at.AddMinutes(1) }
        });
        using var http = new HttpClient(kills);
        var pilot = new StoredCharacter(11, "Test Pilot", "", [], DateTimeOffset.UtcNow);
        var fix = signedOut ? PilotFix.Unknown : new PilotFix(pilot, Bravo, true, new Dictionary<long, int>(), map);
        var preview = await RouteService.CheckAsync(fix, signedOut ? "Bravo" : "", "Charlie", map, new SearchService(esi),
            new ZkillClient(http), new GameplayService(esi), default);

        Assert.Equal(signedOut ? null : pilot.CharacterId, preview.CharacterId);
        Assert.Equal([Bravo, Charlie], preview.Shortest.Path);
        Assert.False(preview.Shortest.Complete);
        Assert.Null(preview.Shortest.Detour);
        var gate = Assert.Single(preview.Shortest.Reports);
        Assert.Equal("zKillboard", gate.Source);
        Assert.True(gate.Observed > at);
        Assert.Equal(("the Bravo gate", "arrival", "gate_kill", (DateTime?)at), (gate.Gate, gate.Side, gate.Kind, gate.At));
        Assert.Single(handler.Requests);
        Assert.Contains($"/constellationID/{Charlie}/", Assert.Single(kills.Requests).RequestUri!.AbsolutePath);
    }

    [Fact]
    public void DetourAvoidsTheObservedGateOnEitherSide()
    {
        var shortest = new long[] { Alpha, Lima, Delta };
        var gates = new Dictionary<(long, long), int> { [(Lima, Alpha)] = 3 };
        Assert.Equal([Alpha, Bravo, Charlie, Delta], RouteService.Detour(Sde, shortest, gates, null));
        gates = new() { [(Alpha, Lima)] = 3 };
        Assert.Equal([Alpha, Bravo, Charlie, Delta], RouteService.Detour(Sde, shortest, gates, null));
        gates[(Bravo, Charlie)] = 3;
        Assert.Null(RouteService.Detour(Sde, shortest, gates, null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RoutePreviewPricesTheDetourAndRequiresEvidenceToOfferIt(bool haul, bool partial)
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        using var _ = esi;
        var map = Map();
        var pickup = TradeHubs.All[0];
        var dropoff = TradeHubs.All[1];
        map.StationSystem[pickup.StationId] = Alpha;
        map.StationSystem[dropoff.StationId] = Delta;
        const long limaGate = 50_000_051;
        map.GateDestinations[limaGate] = Alpha;
        var at = DateTime.UtcNow.AddMinutes(-6);
        var requests = new System.Collections.Concurrent.ConcurrentBag<long>();
        using var http = new HttpClient(new SystemKills((id, _) =>
        {
            requests.Add(id);
            if (partial && id == Bravo) throw new HttpRequestException();
            return Task.FromResult<ZkillKill[]>(id == Lima
                ? [new() { KillmailId = 1, Zkb = new() { LocationId = limaGate }, KillmailTime = at }]
                : []);
        }));

        var preview = await RouteService.CheckAsync(PilotFix.Unknown, haul ? "Ignored" : "Alpha", haul ? "Ignored" : "Delta",
            map, new SearchService(esi), new ZkillClient(http), new GameplayService(esi), default, haul ? (pickup, dropoff) : null,
            preference: Galaxy.RoutePreference.Shortest);

        Assert.Null(preview.CharacterId);
        Assert.Equal(haul ? dropoff.StationId : Delta, preview.Target.Id);
        Assert.Equal(haul ? dropoff.Name : "Delta", preview.Target.Name);
        Assert.Equal([Alpha, Lima, Delta], preview.Shortest.Path);
        Assert.Equal(new Galaxy.SecurityCounts(1, 0), preview.Shortest.Security);
        Assert.Equal([Alpha, Bravo, Charlie, Delta], preview.Safer.Path);
        Assert.Equal(default, preview.Safer.Security);
        Assert.Equal("Lima", preview.Shortest.Worst?.System);
        Assert.Equal(1, preview.Shortest.DetourExtraJumps);
        if (partial)
            Assert.Null(preview.Shortest.Detour);
        else
        {
            Assert.Equal([Alpha, Bravo, Charlie, Delta], preview.Shortest.Detour?.Path);
            Assert.True(preview.Shortest.Detour?.Complete);
            Assert.Null(preview.Shortest.Detour?.Worst);
        }
        Assert.Empty(handler.Requests);
        Assert.Equal(5, requests.Count);
    }

    [Fact]
    public void WatchOnlyKeepsItsSelectedPathAndUsesTimestampedArrivalsForLeadTime()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { WarningLeadTime = true });
        replay.Pilot.SetWho(new(1, "Demo Pilot", "", [], DateTimeOffset.UtcNow));
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Delta, Systems: [Alpha, Bravo, Charlie, Delta], WatchOnly: true));
        Assert.True(route.View(replay.Pilot.Now)!.WatchOnly);
        Assert.Equal([Alpha, Bravo, Charlie, Delta], route.Watch.Current!.Systems);

        var kill = GateKill(T0.AddMinutes(-2), Charlie, CharlieToBravo) with { Received = T0.AddMinutes(-1) };
        replay.Killfeed.Threats.Add(kill);
        route.Step();
        Assert.Equal(0, route.LeadTimeSummary().Matched);

        replay.Time.Advance(TimeSpan.FromSeconds(20));
        replay.Pilot.MoveTo(Bravo, 5);
        replay.Pilot.MoveTo(Charlie, 5); // ESI can update first, without the exact time.
        route.Step();
        Assert.Equal(0, route.LeadTimeSummary().Matched);
        replay.Pilot.MoveTo(Charlie, 5, T0.AddSeconds(10), Bravo);
        route.Step();
        Assert.Equal(new WarningLeadTime.Summary(1, 1), route.LeadTimeSummary());
        var crossing = Assert.Single(route.View(replay.Pilot.Now)!.Reports, r => r.Source == "Own log");
        Assert.Equal(("arrival", T0.AddSeconds(10)), (crossing.Side, crossing.At));
    }

    [Theory]
    [InlineData(15, 1, false)]
    [InlineData(31, 0, false)]
    [InlineData(15, 1, true)]
    public void FinalGateWarningWaitsABoundedTimeForTheJumpLog(int delay, int matched, bool esiSkipsIntermediateSystem)
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { WarningLeadTime = true });
        replay.Pilot.SetWho(new(1, "Demo Pilot", "", [], DateTimeOffset.UtcNow));
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(esiSkipsIntermediateSystem ? Alpha : Bravo, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Charlie, WatchOnly: true));
        replay.Killfeed.Threats.Add(GateKill(T0.AddSeconds(-2), Charlie, CharlieToBravo));
        route.Step();

        replay.Time.Advance(TimeSpan.FromSeconds(5));
        replay.Pilot.MoveTo(Charlie, 5);
        route.Step();
        Assert.Equal("arrived", route.View(replay.Pilot.Now)?.State);
        Assert.Equal(0, route.LeadTimeSummary().Matched);

        replay.Time.Advance(TimeSpan.FromSeconds(delay));
        replay.Pilot.MoveTo(Charlie, 5, T0.AddSeconds(4), Bravo);
        route.Step();
        Assert.Equal(new WarningLeadTime.Summary(matched, matched), route.LeadTimeSummary());
    }

    [Theory]
    [InlineData(Charlie, false)]
    [InlineData(Charlie, true)]
    [InlineData(Delta, true)]
    public void LoggedShortcutStopsACheckedWatchEvenAfterAnEsiPosition(long landing, bool esiFirst)
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        var map = Map();
        map.Gates[Alpha].Add(landing);
        map.Gates[landing].Add(Alpha);
        replay.Pilot.SetSde(map);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Delta, Systems: [Alpha, Bravo, Charlie, Delta], WatchOnly: true));

        replay.Time.Advance(TimeSpan.FromSeconds(10));
        if (esiFirst)
        {
            replay.Pilot.MoveTo(landing, 5);
            route.Step();
            Assert.Equal(landing == Delta ? "arrived" : "watching", route.View(replay.Pilot.Now)?.State);
            replay.Time.Advance(TimeSpan.FromSeconds(1));
        }

        replay.Pilot.MoveTo(landing, 5, T0.AddSeconds(9), Alpha);
        route.Step();

        Assert.Null(route.Watch.Current);
        var view = route.View(replay.Pilot.Now)!;
        Assert.Equal("off_route", view.State);
        Assert.Empty(view.Reports);
        Assert.Empty(view.Ahead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateLogsConfirmTheRouteBehindAnEsiPosition(bool separateReads)
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Delta, Systems: [Alpha, Bravo, Charlie, Delta], WatchOnly: true));
        replay.Time.Advance(TimeSpan.FromSeconds(10));
        replay.Pilot.MoveTo(Charlie, 5);
        route.Step();
        Assert.Equal("watching", route.View(replay.Pilot.Now)?.State);

        replay.Time.Advance(TimeSpan.FromSeconds(1));
        replay.Pilot.MoveTo(Bravo, 5, T0.AddSeconds(4), Alpha);
        if (separateReads)
        {
            route.Step();
            Assert.Equal("pending", route.View(replay.Pilot.Now)?.State);
        }
        replay.Pilot.MoveTo(Charlie, 5, T0.AddSeconds(7), Bravo);
        route.Step();

        Assert.Equal([Alpha, Bravo, Charlie, Delta], route.Watch.Current!.Systems);
        var view = route.View(replay.Pilot.Now)!;
        Assert.Equal(("watching", 1), (view.State, view.JumpsLeft));
        Assert.Equal(["Delta"], view.Ahead);

        // A subsequent real return through an earlier gate is a deviation.
        replay.Time.Advance(TimeSpan.FromSeconds(2));
        replay.Pilot.MoveTo(Bravo, 5, T0.AddSeconds(12), Charlie);
        route.Step();
        Assert.Equal("off_route", route.View(replay.Pilot.Now)?.State);
    }

    [Fact]
    public void ArrivalDrainsEarlierGateWarningMatchesBeforePruning()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { WarningLeadTime = true });
        replay.Pilot.SetWho(new(1, "Pilot", "", [], DateTimeOffset.UtcNow));
        var map = Map();
        const long bravoToAlpha = 50_000_021;
        map.GateDestinations[bravoToAlpha] = Alpha;
        replay.Pilot.SetSde(map);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Charlie, Systems: [Alpha, Bravo, Charlie], WatchOnly: true));
        replay.Killfeed.Threats.Add(GateKill(T0.AddSeconds(-2), Bravo, bravoToAlpha));
        replay.Killfeed.Threats.Add(GateKill(T0.AddSeconds(-2), Charlie, CharlieToBravo));
        route.Step();

        replay.Time.Advance(TimeSpan.FromSeconds(45));
        replay.Pilot.MoveTo(Charlie, 5);
        replay.Pilot.MoveTo(Bravo, 5, T0.AddSeconds(5), Alpha);
        replay.Pilot.MoveTo(Charlie, 5, T0.AddSeconds(44), Bravo);
        route.Step();

        Assert.Equal("arrived", route.View(replay.Pilot.Now)?.State);
        Assert.Equal(new WarningLeadTime.Summary(2, 2), route.LeadTimeSummary());
    }

    [Fact]
    public async Task McpWatchPlansALocalPathAndIsExcludedFromEveWaypoints()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        using var data = new FakeSde();
        replay.Pilot.SetWho(new(1, "Pilot", "", [], DateTimeOffset.UtcNow));
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        var route = replay.Get<RouteFeature>();

        var reply = await EveBoardComputer.Tools.ComputerTools.ComputerWrite(
            replay.Get<IBoardComputerView>(), data.Service, "route_set", "Tama");
        Assert.Contains("\"watch_only\":true", reply);
        Assert.True(route.View(replay.Pilot.Now)!.WatchOnly);
        Assert.Equal([ReplayEngine.Nourvukaiken, ReplayEngine.Tama], route.Watch.Current!.Systems);

        route.Apply(new(ReplayEngine.Kedama, AddWaypoint: true));
        Assert.False(route.View(replay.Pilot.Now)!.WatchOnly);
        Assert.Equal([ReplayEngine.Kedama], route.Watch.Current!.Destinations);
    }

    [Fact]
    public async Task PublicPreviewPublishesThePathBeforeOverlappingLookupsAndStreamsCoverage()
    {
        var (esi, _) = TestEsiClientFactory.Create();
        using var client = esi;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previews = new System.Collections.Concurrent.ConcurrentQueue<RouteService.Preview>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var http = new HttpClient(new SystemKills(async (id, ct) =>
        {
            if (id == Bravo)
            {
                firstStarted.TrySetResult();
                await firstResponse.Task.WaitAsync(ct);
            }
            return [];
        }));
        var progress = new RouteProgress(preview =>
        {
            previews.Enqueue(preview);
            if (preview.Shortest.Stops.Last().Checked) secondObserved.TrySetResult();
        });

        var pending = RouteService.CheckAsync(PilotFix.Unknown, "Bravo", "Charlie", Sde,
            new SearchService(esi), new ZkillClient(http), new GameplayService(esi), stop.Token, progress: progress);
        await firstStarted.Task.WaitAsync(stop.Token);
        Assert.True(previews.TryPeek(out var initial));
        Assert.Equal([Bravo, Charlie], initial.Shortest.Path);
        Assert.All(initial.Shortest.Stops, row => Assert.True(row.Pending));
        await secondObserved.Task.WaitAsync(stop.Token);
        Assert.False(pending.IsCompleted);
        Assert.Contains(previews, p => !p.Shortest.Stops[0].Checked && p.Shortest.Stops[1].Checked);
        firstResponse.SetResult();
        var final = await pending;
        Assert.True(final.Shortest.Complete);
        Assert.False(final.Checking);
    }

    [Fact]
    public async Task RoutePreviewKeepsTheDelayedCutoffUntilTheSnapshotRefreshes()
    {
        var (esi, _) = TestEsiClientFactory.Create();
        using var client = esi;
        var map = Map();
        map.Gates[Bravo].Remove(Alpha);
        map.Gates[Alpha].Remove(Bravo);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0);
        var responseAt = T0;
        var calls = 0;
        using var http = new HttpClient(new SystemKills((id, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<ZkillKill[]>(id == Charlie
                ? [new() { KillmailId = 1, KillmailTime = T0.AddMinutes(-3), Zkb = new() { LocationId = CharlieToBravo } }]
                : []);
        }, date: () => responseAt));
        var zkill = new ZkillClient(http, clock);
        var first = Check();
        clock.Advance(TimeSpan.FromSeconds(1));
        var original = await first.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.True(original.Shortest.Complete);
        Assert.Equal(T0.AddMinutes(-5), original.Shortest.OldestCheck);
        Assert.Empty(original.Shortest.Reports);

        clock.Advance(TimeSpan.FromMinutes(4));
        var cached = await Check();
        Assert.Equal(2, calls);
        Assert.All(cached.Shortest.Stops, stop => Assert.Equal(T0.AddMinutes(-5), stop.Observed));
        Assert.Empty(cached.Shortest.Reports);

        clock.Advance(TimeSpan.FromMinutes(2));
        responseAt = clock.GetUtcNow().UtcDateTime;
        var fresh = Check();
        clock.Advance(TimeSpan.FromSeconds(1));
        var updated = await fresh.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(responseAt.AddMinutes(-5), updated.Shortest.OldestCheck);
        Assert.Single(updated.Shortest.Reports);
        Assert.Equal(4, calls);

        Task<RouteService.Preview> Check() => RouteService.CheckAsync(PilotFix.Unknown, "Bravo", "Charlie", map,
            new SearchService(esi), zkill, new GameplayService(esi), default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetourReplansAfterFindingAWorseGateAndRequiresComparableCutoffs(bool stale)
    {
        var (esi, _) = TestEsiClientFactory.Create();
        using var client = esi;
        var map = Map();
        const long Foxtrot = 7, Golf = 8;
        map.Systems[Foxtrot] = new("Foxtrot", 0.8, 1, Foxtrot);
        map.Systems[Golf] = new("Golf", 0.8, 1, Golf);
        map.Gates[Echo].Add(Foxtrot);
        map.Gates[Foxtrot] = [Echo, Golf];
        map.Gates[Golf] = [Foxtrot, Delta];
        map.Gates[Delta].Add(Golf);
        const long limaGate = 50_000_051;
        map.GateDestinations[limaGate] = Alpha;
        var at = DateTime.UtcNow.AddMinutes(-6);
        var calls = new System.Collections.Concurrent.ConcurrentBag<long>();
        using var http = new HttpClient(new SystemKills((id, _) =>
        {
            calls.Add(id);
            return Task.FromResult<ZkillKill[]>(id switch
            {
                Lima => [Kill(1, limaGate)],
                Charlie => [Kill(2, CharlieToBravo), Kill(3, CharlieToBravo), Kill(4, CharlieToBravo), Kill(5, CharlieToBravo)],
                _ => []
            });
        }, age: id => stale && id == Echo ? TimeSpan.FromMinutes(4) : null));

        var preview = await RouteService.CheckAsync(PilotFix.Unknown, "Alpha", "Delta", map, new SearchService(esi),
            new ZkillClient(http), new GameplayService(esi), default);
        Assert.Contains(Charlie, calls);
        Assert.Contains(Echo, calls);
        Assert.Equal(calls.Count, calls.Distinct().Count());
        Assert.Equal("Lima", preview.Shortest.Worst?.System);
        if (stale)
            Assert.Null(preview.Shortest.Detour);
        else
        {
            Assert.Equal([Alpha, Echo, Foxtrot, Golf, Delta], preview.Shortest.Detour?.Path);
            Assert.Equal(2, preview.Shortest.DetourExtraJumps);
        }

        ZkillKill Kill(long id, long gate) => new() { KillmailId = id, KillmailTime = at, Zkb = new() { LocationId = gate } };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetourSearchContinuesWhenCoverageAloneRejectsTheFirstCandidate(bool stale)
    {
        var (esi, _) = TestEsiClientFactory.Create();
        using var client = esi;
        var map = Map();
        // Both bypasses share Alpha → Bravo. The second diverges at Bravo.
        const long Foxtrot = 7, Golf = 8;
        map.Systems[Foxtrot] = new("Foxtrot", 0.8, 1, Foxtrot);
        map.Systems[Golf] = new("Golf", 0.8, 1, Golf);
        map.Gates[Bravo].Add(Foxtrot);
        map.Gates[Foxtrot] = [Bravo, Golf];
        map.Gates[Golf] = [Foxtrot, Delta];
        map.Gates[Delta].Add(Golf);
        const long limaGate = 50_000_051;
        map.GateDestinations[limaGate] = Alpha;
        var calls = new System.Collections.Concurrent.ConcurrentBag<long>();
        using var http = new HttpClient(new SystemKills((id, _) =>
        {
            calls.Add(id);
            return Task.FromResult<ZkillKill[]>(id switch
            {
                Lima => [new() { KillmailId = 1, KillmailTime = DateTime.UtcNow.AddMinutes(-6), Zkb = new() { LocationId = limaGate } }],
                Charlie when !stale => [new() { KillmailId = 2 }],
                _ => []
            });
        }, age: id => stale && id == Charlie ? TimeSpan.FromMinutes(4) : null));

        var preview = await RouteService.CheckAsync(PilotFix.Unknown, "Alpha", "Delta", map, new SearchService(esi),
            new ZkillClient(http), new GameplayService(esi), default);

        Assert.Contains(Charlie, calls);
        Assert.Equal(7, calls.Count);
        Assert.Equal(7, calls.Distinct().Count());
        Assert.Equal([Alpha, Bravo, Foxtrot, Golf, Delta], preview.Shortest.Detour?.Path);
        Assert.Equal(2, preview.Shortest.DetourExtraJumps);
    }

    private sealed class RouteProgress(Action<RouteService.Preview> report) : IProgress<RouteService.Preview>
    {
        public void Report(RouteService.Preview value) => report(value);
    }

    private sealed class SystemKills(Func<long, CancellationToken, Task<ZkillKill[]>> lookup,
        Func<DateTime>? date = null, Func<long, TimeSpan?>? age = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("constellationID/", request.RequestUri!.Segments[3]);
            Assert.EndsWith("/pastSeconds/7200/", request.RequestUri.AbsolutePath);
            var system = long.Parse(request.RequestUri.Segments[4].Trim('/'));
            var kills = await lookup(system, ct);
            foreach (var kill in kills) kill.SolarSystemId = system;
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = System.Net.Http.Json.JsonContent.Create(kills)
            };
            response.Headers.Date = date?.Invoke();
            response.Headers.Age = age?.Invoke(system);
            return response;
        }
    }

    [Fact]
    public void CheckedWatchOnlyRouteStaysOffRouteAfterMatchingTheOtherPreference()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetWho(new(1, "Demo Pilot", "", [], T0));
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Delta, Systems: [Alpha, Lima, Delta], WatchOnly: true));
        Assert.Equal(Bravo, Plan(Alpha, Delta, true)![1]);

        replay.Pilot.MoveTo(Bravo, 5);
        route.Step();
        var deviated = route.View(replay.Pilot.Now)!;
        Assert.Equal("off_route", deviated.State);
        Assert.True(deviated.WatchOnly);
        Assert.Empty(deviated.Ahead);
        Assert.Empty(deviated.Reports);

        replay.Pilot.MoveTo(Charlie, 5);
        route.Step();
        Assert.Equal("off_route", route.View(replay.Pilot.Now)?.State);
        route.Apply(new(Delta, Systems: [Charlie, Delta], WatchOnly: true));
        Assert.Equal("watching", route.View(replay.Pilot.Now)?.State);
    }

    [Theory]
    [InlineData(15, 1)]
    [InlineData(121, 0)]
    public void FinalEdgeWarningWaitsForTheLogAfterEsiArrival(int logDelay, int matched)
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { WarningLeadTime = true });
        replay.Pilot.SetWho(new(1, "Demo Pilot", "", [], T0));
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Charlie, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(Delta, Systems: [Charlie, Delta], WatchOnly: true));
        replay.Killfeed.Threats.Add(GateKill(T0.AddMinutes(-2), Delta, DeltaToCharlie));
        route.Step();

        replay.Time.Advance(TimeSpan.FromSeconds(20));
        replay.Pilot.MoveTo(Delta, 5);
        route.Step();
        Assert.Equal("arrived", route.View(replay.Pilot.Now)?.State);
        Assert.Equal(0, route.LeadTimeSummary().Matched);

        replay.Time.Advance(TimeSpan.FromSeconds(logDelay));
        replay.Pilot.MoveTo(Delta, 5, T0.AddSeconds(10), Charlie);
        route.Step();
        Assert.Equal(new WarningLeadTime.Summary(matched, matched), route.LeadTimeSummary());
    }

    [Fact]
    public void FailedReplacementRemovesTheOldWatchAndReportsTheAcceptedDestination()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        var sde = Map();
        sde.Systems[999] = new("Isolated", 0.4, 1, 1);
        replay.Pilot.SetSde(sde);
        replay.Pilot.MoveTo(Bravo, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(Delta));
        Assert.Equal("watching", route.View(replay.Pilot.Now)?.State);

        route.Apply(new RouteRequest(999));
        var failed = route.View(replay.Pilot.Now)!;
        Assert.Equal(("Isolated", "unavailable", "No stargate route"), (failed.Destination, failed.State, failed.Issue));
        Assert.Null(failed.JumpsLeft);
        Assert.Empty(failed.Ahead);
        Assert.Null(route.Watch.Current);
    }

    [Fact]
    public void OffRouteHidesTentativeJumpsAndGateReports()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(Delta));
        replay.Pilot.MoveTo(Echo, 5);
        route.Step();

        var paused = route.View(replay.Pilot.Now)!;
        Assert.Equal("off_route", paused.State);
        Assert.Null(paused.JumpsLeft);
        Assert.Empty(paused.Reports);
    }

    [Fact]
    public async Task OnAutopilot_CampSpeaksAheadAndEscalatesAtTheNextGate()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false, Voice = true });
        replay.Pilot.SetWho(new EveBoardComputer.Auth.StoredCharacter(1, "Demo Pilot", "", [], DateTimeOffset.UtcNow));
        replay.Pilot.SetSde(Sde);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        var view = replay.Get<IBoardComputerView>();

        // eve_set_destination tells the engine (here with the safer system list, as the client would fly it)
        await view.RouteAsync(new RouteRequest(Delta, Systems: [Alpha, Bravo, Charlie, Delta]), default);

        // The same three Catalysts kill on Charlie's gate to Bravo, where the pilot will arrive
        var threats = replay.Killfeed.Threats;
        threats.Add(GateKill(T0.AddMinutes(-9), Charlie, CharlieToBravo));
        threats.Add(GateKill(T0.AddMinutes(-9).AddSeconds(20), Charlie, CharlieToBravo, pod: true) with { VictimId = T0.AddMinutes(-9).Ticks });
        threats.Add(GateKill(T0.AddMinutes(-3), Charlie, CharlieToBravo));
        // One kill on Delta's gate to Charlie
        threats.Add(GateKill(T0.AddMinutes(-5), Delta, DeltaToCharlie));

        route.Step();
        route.Step();                                                  // the cooldown holds the repeat back
        var camp = Assert.Single(replay.Alerts.All, a => a.RuleId == "route.camp_ahead");
        Assert.Equal("Camp ahead on the Bravo gate in Charlie, two jumps ahead.", camp.Speech);
        Assert.StartsWith("Camp likely on the Bravo gate in Charlie, two jumps ahead on your route", camp.Text);
        Assert.Equal((2, Charlie, "the Bravo gate"), (camp.Priority, camp.SystemId!.Value, camp.Subject));
        Assert.True(camp.Confidence >= 0.7);
        Assert.Equal("arrival", camp.Payload!.Value.GetProperty("side").GetString());
        var kill = Assert.Single(replay.Alerts.All, a => a.RuleId == "route.gate_kill_ahead");
        Assert.StartsWith("Gate kill on the Charlie gate in Delta, three jumps ahead on your route: Rifter 5 minutes ago", kill.Text);
        Assert.True(camp.Delivery!.VoiceOnly);
        Assert.Equal(camp.Speech, Assert.Single(replay.Speech.All).Text);
        Assert.Empty(replay.Get<AlertBus>().LiveAlerts());

        // One jump on: the last warning before the jump into it
        replay.Time.Advance(TimeSpan.FromMinutes(1));
        replay.Pilot.MoveTo(Bravo, 5);
        route.Step();
        route.Step();
        var live = Assert.Single(replay.Alerts.All, a => a.Delivery is { VoiceOnly: false } && a.RuleId == "route.camp_ahead");
        Assert.Equal((Bravo, Charlie, "Camp ahead"), (live.Delivery!.FromSystem, live.Delivery.NextSystem, live.Delivery.Title));
        Assert.True(live.Spoken);
        Assert.Equal([camp.Speech, live.Speech], replay.Speech.All.Where(item => item.Kind == "intel").Select(item => item.Text));

        // Off the route and not explained by either preference: no warnings until the jumps follow again
        replay.Pilot.MoveTo(Alpha, 5);
        route.Step();
        var count = replay.Alerts.All.Count;
        replay.Pilot.MoveTo(Echo, 5);
        route.Step();
        Assert.False(route.Watch.Current?.Following ?? false);
        Assert.Equal(count, replay.Alerts.All.Count);
    }

    [Fact]
    public void NextJumpUsesTheSharedCampVerdictOnBothGateSidesAndEscalatesForSmartbombs()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetWho(new EveBoardComputer.Auth.StoredCharacter(1, "Demo Pilot", "", [], DateTimeOffset.UtcNow));
        replay.Pilot.SetSde(Sde);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(Charlie, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(Delta, Systems: [Charlie, Delta]));
        var threats = replay.Killfeed.Threats;
        List<ThreatField.Attacker> arrivalHunters = [new(21, 800, 98, 420, "Catalyst", false)];
        threats.Add(GateKill(T0.AddMinutes(-8), Delta, DeltaToCharlie) with { Attackers = arrivalHunters });
        threats.Add(GateKill(T0.AddMinutes(-6), Delta, DeltaToCharlie) with { Attackers = arrivalHunters });
        threats.Add(GateKill(T0.AddMinutes(-3), Charlie, CharlieToDelta));
        threats.Add(GateKill(T0.AddMinutes(-2), Charlie, CharlieToDelta));
        route.Step();
        route.Step();

        var deliveries = replay.Alerts.All.Where(a => a.Delivery is not null).ToArray();
        Assert.Equal(2, deliveries.Length);
        var warning = Assert.Single(deliveries, a => a.SystemId == Charlie);
        Assert.Equal(1, warning.Delivery!.Stage);
        Assert.Equal(1, Assert.Single(deliveries, a => a.SystemId == Delta).Delivery!.Stage);

        replay.Time.Advance(TimeSpan.FromSeconds(5));
        var smartbomb = GateKill(T0.AddSeconds(3), Charlie, CharlieToDelta, pod: true);
        smartbomb.Attackers[0] = smartbomb.Attackers[0] with { Smartbomb = true };
        threats.Add(smartbomb);
        route.Step();
        route.Step();

        var escalated = Assert.Single(replay.Alerts.All, a => a.Delivery?.Stage == 2);
        Assert.Equal(warning.Delivery.Incident, escalated.Delivery!.Incident);
        Assert.Equal(smartbomb.Time, escalated.Delivery.Observed);
        Assert.NotEqual(warning.Id, escalated.Id);
    }

    [Fact]
    public async Task OfflineAndStalePositionKeepCampEvidenceWithoutLiveDelivery()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { Voice = true });
        var computer = replay.Get<BoardComputer>();
        replay.Pilot.SetWho(new EveBoardComputer.Auth.StoredCharacter(1, "Demo Pilot", "", [], T0));
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Charlie, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(Delta, Systems: [Charlie, Delta]));
        var threats = replay.Killfeed.Threats;
        threats.Add(GateKill(T0.AddSeconds(-15), Delta, DeltaToCharlie));
        threats.Add(GateKill(T0.AddSeconds(-5), Delta, DeltaToCharlie));

        route.Step();
        Assert.Contains("likely_camp", System.Text.Json.JsonSerializer.Serialize(route.PhoneRoute(replay.Pilot.Now)));
        Assert.DoesNotContain(replay.Alerts.All, a => a.Delivery is not null);
        Assert.Empty(replay.Speech.All);

        replay.Pilot.SetOnline(true);
        route.Step();
        Assert.Empty(replay.Speech.All);
        replay.Pilot.MoveTo(Charlie, 5);
        route.Step();
        var alert = Assert.Single(replay.Alerts.All, a => a.Delivery is not null && a.RuleId == "route.camp_ahead");
        var queued = Assert.Single(replay.Speech.All, item => item.Kind == "intel");
        Assert.True(computer.CanInterrupt(alert));
        var arbiter = new SpeechArbiter();
        arbiter.Add(new("Demo alert", 2, "combat", computer.UtcNow), -1);
        arbiter.Add(queued, -1);
        var batch = arbiter.TakeForPlayback(computer.UtcNow.AddSeconds(1));
        Assert.Equal(2, batch.Count);

        replay.Time.Advance(TimeSpan.FromSeconds(46));
        Assert.False(computer.CanInterrupt(alert));
        Assert.True(SpeechArbiter.Stale(queued, computer.UtcNow));
        replay.Pilot.MoveTo(Charlie, 5);
        replay.Pilot.SetOnline(false);
        Assert.False(computer.CanInterrupt(alert));
        Assert.True(SpeechArbiter.Stale(queued, computer.UtcNow));
        var played = new List<string>();
        await SpeechService.PlayBatchAsync(batch, (text, _) =>
        {
            played.Add(text);
            return Task.FromResult(true);
        });
        Assert.Equal(["Demo alert"], played);
    }

    [Fact]
    public void RouteWarnsForTheExitCampWhileTheStrongerArrivalCampIsOnCooldown()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Bravo, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(Delta, Systems: [Bravo, Charlie, Delta]));
        var threats = replay.Killfeed.Threats;
        threats.Add(GateKill(T0.AddMinutes(-3), Charlie, CharlieToBravo));
        threats.Add(GateKill(T0.AddMinutes(-3).AddSeconds(20), Charlie, CharlieToBravo, pod: true));
        route.Step();

        threats.Add(GateKill(T0.AddMinutes(-2), Charlie, CharlieToDelta));
        threats.Add(GateKill(T0.AddMinutes(-1), Charlie, CharlieToDelta));
        route.Step();

        Assert.Equal(["arrival", "departure"], replay.Alerts.All.Where(a => a.RuleId == "route.camp_ahead")
            .Select(a => a.Payload!.Value.GetProperty("side").GetString()));
    }

    [Fact]
    public void RouteCooldownDoesNotSuppressAnOrdinaryCampAlert()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Bravo, 5);
        replay.Pilot.SetOnline(true);
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(Delta, Systems: [Bravo, Charlie, Delta]));
        var threats = replay.Killfeed.Threats;
        threats.Add(GateKill(T0.AddMinutes(-3), Charlie, CharlieToDelta));
        threats.Add(GateKill(T0.AddMinutes(-2), Charlie, CharlieToDelta));
        route.Step();

        replay.Killfeed.ProcessKill(new LiveKill
        {
            KillmailId = 1,
            Esi = new()
            {
                SolarSystemId = Charlie, KillmailTime = T0, Victim = new() { ShipTypeId = 587 },
                Attackers = [new() { CharacterId = 11, AllianceId = 99, ShipTypeId = 16240 }]
            },
            Zkb = new() { LocationId = CharlieToDelta }
        });

        Assert.Single(replay.Alerts.All, a => a.RuleId == "route.camp_ahead");
        Assert.Single(replay.Alerts.All, a => a.RuleId == "threat.camp");
    }

    [Fact]
    public async Task NoRouteSet_NothingIsChecked()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false, Voice = true });
        replay.Pilot.SetSde(Sde);
        replay.Pilot.MoveTo(Alpha, 5);
        var route = replay.Get<RouteFeature>();
        replay.Killfeed.Threats.Add(GateKill(T0.AddMinutes(-2), Charlie, CharlieToBravo));
        route.Step();
        Assert.Empty(replay.Alerts.All);
        var status = System.Text.Json.JsonSerializer.Serialize(await replay.Get<IBoardComputerView>().RouteAsync(null, default));
        Assert.Contains("\"state\":\"idle\"", status);
        Assert.Contains("\"auto_reroute\":null", status);
    }
}
