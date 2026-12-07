using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.WebUi;

public sealed class PhoneSnapshotTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private static readonly PilotFix Site = new(new(1, "Pilot", "", [], Now), 10, true, new Dictionary<long, int>(), null);

    [Fact]
    public void PhoneReceivesOnlyTheActiveAlertMuteDeadline()
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        Assert.Null(WebUiEndpoints.StatusForPage(computer).MutedUntil);
        computer.MuteAlertsFor(TimeSpan.FromMinutes(30));
        Assert.Equal(Now.AddMinutes(30), WebUiEndpoints.StatusForPage(computer).MutedUntil);
        replay.Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(WebUiEndpoints.StatusForPage(computer).MutedUntil);
    }

    [Fact]
    public async Task PhoneShowsEmptyModuleAndDiscardsItWhenThePilotGoesOffline()
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        var pilot = Site.Who!;
        replay.Pilot.SetWho(pilot);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var board = replay.Get<BoardComputer>();
        board.UseDemoData();
        var log = Path.Combine(replay.GameLogs, $"20261130_120000_{pilot.CharacterId}.txt");
        await File.WriteAllTextAsync(log, $"Listener: {pilot.Name}\n");
        await replay.GameLog.StepAsync(true, default);
        await File.AppendAllLinesAsync(log,
            ["[ 2026.11.30 12:00:00 ] (notify) Undocking from Tama Station to Tama solar system."]);
        await replay.GameLog.StepAsync(true, default);

        var charge = GameLogFeature.UndockChargeDelivery(pilot.CharacterId, pilot.Name, Now, ["Small Capacitor Booster II"]);
        replay.Get<AlertBus>().Raise(2, "briefing", charge.Title,
            facts: new(GameLogFeature.UndockChargeWarning, CharacterId: pilot.CharacterId), delivery: charge);
        Assert.Equal(new("No charges", "Small Capacitor Booster II"), WebUiEndpoints.StatusForPage(board).Cue);

        replay.Pilot.SetOnline(false);
        Assert.Equal(new("Not watching", "Pilot offline"), WebUiEndpoints.StatusForPage(board).Cue);
        replay.Get<SettingsStore>().Update(config => config.Enabled = false);
        Assert.Equal(new("Not watching", "Board paused"), WebUiEndpoints.StatusForPage(board).Cue);
    }

    [Fact]
    public void CrossingsCarryProgressAndCampEvidenceFromEitherSide()
    {
        var departure = Report(0, "departure", "likely_camp") with { Kills = 7, SpanMinutes = 22 };
        var arrival = Report(1, "arrival", "gate_kill");
        var third = Report(2, "departure", "likely_camp");
        var behind = Report(0, "arrival", "crossing");

        var gates = WebUiEndpoints.NextGates(Route(departure, arrival, third, behind) with { Checked = [true, true, false] });
        Assert.Collection(gates,
            first =>
            {
                Assert.Equal("Kari", first.System);
                Assert.Equal("camp", first.State);
                Assert.Equal(new("likely_camp", "Intel", "Gate", "System", Now, "departure", 7, 22), first.Evidence);
            },
            second =>
            {
                Assert.Equal("Kamela", second.System);
                Assert.Equal("no_kills", second.State);
                Assert.True(second.Checked);
            },
            third => Assert.Equal("camp", third.State));
    }

    [Fact]
    public void SingleSmartbombPodCampExplainsTheKillInPhoneEvidence()
    {
        var field = new ThreatField();
        field.Add(new(Now, ReplayEngine.Tama, ReplayEngine.TamaNourvukaikenGate, ThreatField.CapsuleGroup,
            "Capsule", true, [new(91, null, null, 27, "Rokh", true)]) { VictimId = 92, HighSec = false });
        var camp = RouteCamp.Assess(Assert.Single(field.CampsForRoute(Now)), Now);
        var report = GateReport.FromCamp(camp, new(1, ReplayEngine.Nourvukaiken, ReplayEngine.Tama, null), ReplayEngine.Sde());
        var gate = WebUiEndpoints.NextGates(Route(report))[0];
        Assert.Equal("likely_camp", gate.Evidence?.Kind);
        Assert.Equal(1, gate.Evidence?.Kills);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(gate, WebUiEndpoints.Json));
        Assert.True(json.RootElement.GetProperty("Evidence").TryGetProperty("KillDetail", out var detail));
        Assert.Equal("Smartbombed pod", detail.GetString());
    }

    [Theory]
    [InlineData("intel_report", "camp")]
    [InlineData("possible_camp", "camp")]
    [InlineData("gate_kill", "kill")]
    public void TheStripKeepsTheKindSourceGateSideAndTimeForEvidenceOutsideTheFirstTwoRows(string kind, string state)
    {
        var report = Report(3, "arrival", kind) with { Source = kind == "intel_report" ? "Demo Intel" : "Killmails" };
        var gates = WebUiEndpoints.NextGates(Route(report));
        Assert.Equal(["unreported", "unreported", state], gates.Select(gate => gate.State));
        Assert.Equal(new(kind, report.Source, "Gate", "System", Now, "arrival"), gates[2].Evidence);
    }

    [Fact]
    public void CheckedGatesWithNoReportsHaveTheirOwnState()
    {
        var gates = WebUiEndpoints.NextGates(Route() with { Checked = [true, false, true] });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(gates, WebUiEndpoints.Json));
        Assert.Equal(["no_kills", "unreported", "no_kills"],
            json.RootElement.EnumerateArray().Select(gate => gate.GetProperty("State").GetString()));
        Assert.Equal([true, false, true], gates.Select(gate => gate.Checked));
    }

    [Theory]
    [InlineData("likely_camp", "camp")]
    [InlineData("gate_kill", "kill")]
    public void ThreatEvidenceTakesPrecedenceOverCheckedCoverage(string report, string expected)
    {
        var route = Route(Report(1, "arrival", report)) with { Checked = [true] };
        Assert.Equal(expected, WebUiEndpoints.NextGates(route)[0].State);
    }

    [Fact]
    public void WarningUsesTheMatchingRowName()
    {
        var warning = new RouteFeature.RouteNotice(1, "Pilot", RouteFeature.NotRerouted, Place: "Departure system",
            Reason: RouteFeature.NextGate, Crossing: 1, CampSide: "departure");
        var reroute = new RouteFeature.RerouteState(warning, new(1, "Pilot", "Rerouted", ExtraJumps: 5));
        var gates = WebUiEndpoints.NextGates(Route(Report(0, "departure", "likely_camp")), warning);
        var route = new WebUiEndpoints.Route("Hek", "watching", 3, gates, Passed: 2);
        var cue = WebUiEndpoints.RouteCue(reroute, route);
        Assert.Equal(new("Camp ahead", "Kari, next gate", "Hold before jumping."), cue);
    }

    [Fact]
    public void ScramOutranksPointAndIncomingFireUntilItExpires()
    {
        var fight = new FightState();
        Feed(fight, 0, "Warp scramble attempt from Hostile Pilot[VOID](Demo Ship) to you!");
        Feed(fight, 1, "Warp disruption attempt from Hostile Pilot 2[STAR](Demo Ship 2) to you!");
        Feed(fight, 19, "60 from Hostile Pilot 3[ABCD](Demo Ship 3) - Light Ion Blaster II - Hits");

        Assert.Equal(new("Tackled", "Scram · Hostile Pilot · Demo Ship"), Combat(fight, 19));
        Assert.Equal(new("Tackled", "Point · Hostile Pilot 2 · Demo Ship 2"), Combat(fight, 20));
        Assert.Equal(new("Under fire", "Hostile Pilot 3 · Demo Ship 3"), Combat(fight, 21));
        Assert.Null(Combat(fight, 29));
        Assert.Empty(fight.ReadCombatCues(Site with { SystemId = 11 }, Now.AddSeconds(19)));
    }

    [Fact]
    public void RepeatedTackleAndHullCountdownShareOneBanner()
    {
        var fight = new FightState { Ship = new("Confessor", 1020, 0, 450, 0, 0, 2) };
        Feed(fight, 0, "Warp scramble attempt from Hostile Pilot[VOID](Demo Ship) to you!");
        Feed(fight, 15, "Warp scramble attempt from Hostile Pilot[VOID](Demo Ship) to you!");
        Assert.Equal("Tackled", Combat(fight, 20)?.Title);

        Feed(fight, 21, "400 from Hostile Pilot[VOID](Demo Ship) - Autocannon - Hits");
        Feed(fight, 21, "Stasis webifier from Hostile Pilot[VOID](Demo Ship) to you!");
        Assert.Equal(new("Tackled", "Scram · Hostile Pilot · Demo Ship", HullSeconds: 27), Combat(fight, 21));
    }

    [Fact]
    public void UnderFireIncludesHullCountdown()
    {
        var fight = new FightState { Ship = new("Confessor", 1020, 0, 450, 0, 0, 2) };
        Feed(fight, 0, "90 from Hostile Pilot[VOID](Demo Ship) - Autocannon - Hits");
        Assert.Equal(new("Under fire", "Hostile Pilot · Demo Ship"), Combat(fight, 0));
        Assert.Single(fight.ReadCombatCues(Site, Now));
        Feed(fight, 1, "230 from Hostile Pilot[VOID](Demo Ship) - Autocannon - Hits");
        Feed(fight, 1, "Stasis webifier from Hostile Pilot[VOID](Demo Ship) to you!");
        Feed(fight, 1, "42 GJ energy neutralized Hostile Pilot[VOID](Demo Ship) - Small Energy Neutralizer");

        Assert.Equal(FightState.Verdict.Leave, fight.Current);
        Assert.Equal(new("Under fire", "Hostile Pilot · Demo Ship", HullSeconds: 11), Combat(fight, 1));
    }

    [Fact]
    public void NpcTacklePlayerMissesAndIdleWeaponsHaveNoCombatCue()
    {
        var fight = new FightState
        {
            Ship = new FightState.ShipProfile("Confessor", 1020, 0, 450, 0, 0, 2)
            {
                Capacitor = new(100, 300, 0, 0, [new("Pulse Laser", 20, 2)], [], new Dictionary<long, long>())
            }
        };
        Assert.Empty(Feed(fight, 0, "20 from Corpii Herald - Hits"));
        Feed(fight, 1, "Warp scramble attempt from Corpii Herald to you!");
        Feed(fight, 1, "Hostile Pilot[VOID](Demo Ship) misses you completely - Autocannon");
        Feed(fight, 1, "Stasis webifier from Hostile Pilot[VOID](Demo Ship) to you!");
        Feed(fight, 1, "Energy neutralizer from Hostile Pilot[VOID](Demo Ship) to you!");
        Assert.Null(Combat(fight, 1));
    }

    [Theory]
    [InlineData(null, "Route change failed. Check your route in EVE.")]
    [InlineData("Waypoints unconfirmed", "Route change failed. Check your route in EVE.")]
    [InlineData("Waypoints restored", "Route change failed. Previous route kept.")]
    public void WaypointFailureIsACampBannerEvenWhenTheRouteIsUnavailable(string? recovery, string instruction)
    {
        var failure = new RouteFeature.RouteNotice(1, "Pilot", "Reroute failed", Detail: recovery,
            Reason: RouteFeature.WaypointAccess, Crossing: 3, CampSystem: "Kronsur");
        Assert.Equal(new("Camp ahead", "Kronsur, 3 jumps", instruction), WebUiEndpoints.RouteCue(new(null, failure), null));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "Re-engage autopilot.")]
    public void DetourIncludesJumpCostAndKnownAutopilotStop(bool off, string? instruction)
    {
        var detour = new RouteFeature.RouteNotice(1, "Pilot", "Rerouted", ExtraJumps: 5, Crossing: 3, CampSystem: "Kronsur");
        Assert.Equal(new("Detour set", "Around Kronsur, +5 jumps.", instruction), WebUiEndpoints.DetourCue(new(null, detour), off));
    }

    [Theory]
    [InlineData(RouteFeature.NextGate, 1, false, "Kronsur, next gate", "Hold before jumping.")]
    [InlineData(RouteFeature.NextGate, 1, true, "Kronsur, next gate", "Autopilot stopped. Hold.")]
    [InlineData(RouteFeature.DetourCoverage, 9, false, "Kronsur, 9 jumps", "Detour coverage missing.")]
    [InlineData(RouteFeature.AwaitingFork, 5, false, "Kronsur, 5 jumps", "Detour planned.")]
    [InlineData(RouteFeature.NoSaferRoute, 3, false, "Kronsur, 3 jumps", "No safer detour.")]
    [InlineData(RouteFeature.AddsLowSec, 3, false, "Kronsur, 3 jumps", "Detour adds low-sec or null-sec.")]
    [InlineData(RouteFeature.AutoOff, 3, false, "Kronsur, 3 jumps", "Auto reroute off.")]
    [InlineData(RouteFeature.Stopped, 3, false, "Kronsur, 3 jumps", "Auto reroute stopped.")]
    [InlineData(RouteFeature.WatchOnly, 3, false, "Kronsur, 3 jumps", "Watch only.")]
    [InlineData(RouteFeature.PilotOffline, 3, false, "Kronsur, 3 jumps", "Pilot offline.")]
    [InlineData(RouteFeature.PositionUnknown, 3, false, "Kronsur, 3 jumps", "Position unknown.")]
    [InlineData(RouteFeature.WaypointAccess, 3, false, "Kronsur, 3 jumps", "Waypoint access unavailable.")]
    public void CampShowsTheReasonAtDistanceAndHoldAtTheGate(string reason, int crossing, bool braked, string place, string instruction)
    {
        var warning = new RouteFeature.RouteNotice(1, "Pilot", RouteFeature.NotRerouted, Reason: reason,
            Crossing: crossing, CampSystem: "Kronsur", Braked: braked);
        var gates = Enumerable.Repeat(new WebUiEndpoints.Gate("Quiet", "no_kills", true), crossing - 1)
            .Append(new("Kronsur", "camp", Evidence: new("likely_camp", null, "Gate", "Kronsur", Now, "arrival"))).ToArray();
        Assert.Equal(new("Camp ahead", place, instruction),
            WebUiEndpoints.RouteCue(new(warning, null), new("Hek", "watching", crossing, gates)));
    }

    [Theory]
    [InlineData(false, true, "space", "Computer unreachable")]
    [InlineData(true, false, "space", "Board paused")]
    [InlineData(true, true, "no_pilot", "No pilot")]
    [InlineData(true, true, "offline", "Pilot offline")]
    [InlineData(true, true, "unknown", "Position unknown")]
    [InlineData(true, true, "docked", null)]
    [InlineData(true, true, "space", null)]
    public void UnavailableReasonDependsOnEngineAndPilot(bool active, bool enabled, string position, string? text)
        => Assert.Equal(text, WebUiEndpoints.Unavailable(active, enabled, position));

    [Fact]
    public void TackleAndFireLeadTravelAndFittingCuesAndKeepTheFollowedPilotFirstOnATie()
    {
        WebUiEndpoints.Cue[] cues =
        [
            new("No charges", "Small Capacitor Booster II"),
            new("Under fire", "Hostile Pilot"),
            new("Detour set", "Around Kronsur, +5 jumps.", Pilot: "Demo Scout", PilotId: 2),
            new("Camp ahead", "Kronsur, next gate", "Hold before jumping."),
            new("Tackled", "Point · Hostile Pilot"),
            new("Tackled", "Scram · Hostile Pilot", Pilot: "Demo Hauler", PilotId: 3)
        ];
        Assert.Equal(new[] { cues[4], cues[5], cues[1], cues[3], cues[2], cues[0] }, WebUiEndpoints.OrderCues(cues));
    }

    [Fact]
    public void ACapacitorCountdownStaysInsideTheTackleBanner()
        => Assert.Equal(new("Tackled", "Scram · Hostile", HullSeconds: 8, CapSeconds: 36),
            WebUiEndpoints.CombatBanner([new("scram", Now, Now, "Hostile"), new("hull", Now, Now, Seconds: 8),
                new("cap", Now, Now, Seconds: 36)]));

    private static List<FightState.Call> Feed(FightState fight, int seconds, string line)
    {
        var at = Now.AddSeconds(seconds);
        return fight.Feed($"[ {at:yyyy.MM.dd HH:mm:ss} ] (combat) {line}", at, Site);
    }

    private static WebUiEndpoints.Cue? Combat(FightState fight, int seconds)
        => WebUiEndpoints.CombatBanner(fight.ReadCombatCues(Site, Now.AddSeconds(seconds)));

    private static RouteFeature.WatchedRoute Route(params GateReport[] reports)
        => new("Hek", "watching", 3, ["Kari", "Kamela", "Hek"], [.. reports], null, true);

    private static GateReport Report(int jump, string side, string kind)
        => new("System", "Gate", jump, side, kind, Now, Now, "Intel", "Evidence");
}
