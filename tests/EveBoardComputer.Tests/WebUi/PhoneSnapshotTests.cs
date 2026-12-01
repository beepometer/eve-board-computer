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
    public void ReportedClearRequiresReportsFromBothSidesAndNoThreatEvidence()
    {
        var departure = Report(0, "departure", "intel_clear");
        var arrival = Report(1, "arrival", "intel_clear");
        Assert.Equal("unreported", WebUiEndpoints.NextGates(Route(departure))[0].State);
        var oneSide = Route(departure) with { Checked = [true] };
        Assert.Equal("unreported", WebUiEndpoints.NextGates(oneSide)[0].State);
        Assert.True(WebUiEndpoints.NextGates(oneSide)[0].Checked);
        Assert.Equal("clear", WebUiEndpoints.NextGates(Route(departure, arrival))[0].State);
        Assert.Equal("kill", WebUiEndpoints.NextGates(Route(departure, arrival, Report(1, "arrival", "gate_kill")))[0].State);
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
    public void WarningUsesTheMatchingRowNameAndTackleTakesPriority()
    {
        var warning = new RouteFeature.RouteNotice(1, "Pilot", RouteFeature.NotRerouted, Place: "Departure system",
            Reason: RouteFeature.NextGate, Crossing: 1, CampSide: "departure");
        var reroute = new RouteFeature.RerouteState(warning, new(1, "Pilot", "Rerouted", ExtraJumps: 5));
        var gates = WebUiEndpoints.NextGates(Route(Report(0, "departure", "likely_camp")), warning);
        var route = new WebUiEndpoints.Route("Hek", "watching", 3, gates, Passed: 2, SetBy: "Codex");
        var cue = WebUiEndpoints.FlightCue(null, reroute, route);
        Assert.Equal("Not rerouted", cue?.Title);
        Assert.Equal("NEXT GATE", cue?.Detail);
        Assert.Equal(gates[0].System, cue?.Place);

        var fight = new FightState();
        Feed(fight, 0, "Warp scramble attempt from Hostile Pilot[VOID](Demo Ship) to you!");
        var pressure = fight.ReadPlayerPressure(Site, Now);
        Assert.Equal("Scrambled", WebUiEndpoints.FlightCue(pressure, reroute, route)?.Title);
        var expired = fight.ReadPlayerPressure(Site, Now.AddSeconds(20));
        Assert.Equal("Not rerouted", WebUiEndpoints.FlightCue(expired, reroute, route)?.Title);
    }

    [Fact]
    public void ScramOutranksPointAndIncomingFireUntilItExpires()
    {
        var fight = new FightState();
        Feed(fight, 0, "Warp scramble attempt from Hostile Pilot[VOID](Demo Ship) to you!");
        Feed(fight, 1, "Warp disruption attempt from Hostile Pilot 2[STAR](Demo Ship 2) to you!");
        Feed(fight, 19, "60 from Hostile Pilot 3[ABCD](Demo Ship 3) - Light Ion Blaster II - Hits");

        Assert.Equal(new("scram", "Scrambled", Source: "Hostile Pilot · Demo Ship"), Combat(fight, 19));
        Assert.Equal(new("point", "Pointed", Source: "Hostile Pilot 2 · Demo Ship 2"), Combat(fight, 20));
        Assert.Equal(new("fire", "Under fire", Source: "Hostile Pilot 3 · Demo Ship 3"), Combat(fight, 21));
        Assert.Null(Combat(fight, 29));
        Assert.Null(fight.ReadPlayerPressure(Site with { SystemId = 11 }, Now.AddSeconds(19)));
    }

    [Fact]
    public void RepeatedTackleAndTankFadingKeepTheCountdownOnTheTackleCue()
    {
        var fight = new FightState { Ship = new("Confessor", 1020, 0, 450, 0, 0, 2) };
        Feed(fight, 0, "Warp scramble attempt from Hostile Pilot[VOID](Demo Ship) to you!");
        Feed(fight, 15, "Warp scramble attempt from Hostile Pilot[VOID](Demo Ship) to you!");
        Assert.Equal("Scrambled", Combat(fight, 20)?.Title);

        Feed(fight, 21, "280 from Hostile Pilot[VOID](Demo Ship) - Autocannon - Hits");
        Feed(fight, 21, "Stasis webifier from Hostile Pilot[VOID](Demo Ship) to you!");
        Assert.Equal(new("scram", "Scrambled", Source: "Hostile Pilot · Demo Ship", HullSeconds: 27, Webbed: true), Combat(fight, 21));
    }

    [Fact]
    public void LeaveVerdictAddsOnlyTheHullCountdownToUnderFire()
    {
        var fight = new FightState { Ship = new("Confessor", 1020, 0, 450, 0, 0, 2) };
        Feed(fight, 0, "100 from Hostile Pilot[VOID](Demo Ship) - Autocannon - Hits");
        Assert.Equal(new("fire", "Under fire", Source: "Hostile Pilot · Demo Ship"), Combat(fight, 0));
        Feed(fight, 1, "220 from Hostile Pilot[VOID](Demo Ship) - Autocannon - Hits");
        Feed(fight, 1, "Stasis webifier from Hostile Pilot[VOID](Demo Ship) to you!");
        Feed(fight, 1, "42 GJ energy neutralized Hostile Pilot[VOID](Demo Ship) - Small Energy Neutralizer");

        Assert.Equal(FightState.Verdict.Leave, fight.Current);
        Assert.Equal(new("fire", "Under fire", Source: "Hostile Pilot · Demo Ship", HullSeconds: 7, Webbed: true, Neuted: true), Combat(fight, 1));
    }

    [Fact]
    public void NpcCallsLowCapacitorPlayerMissesAndStandaloneEffectsHaveNoCombatCue()
    {
        var fight = new FightState
        {
            Ship = new("Confessor", 1020, 0, 450, 0, 0, 2,
                CapCapacity: 100, CapRechargeSeconds: 300, CapUsagePerSecond: 20)
        };
        var calls = Feed(fight, 0, "990 from Corpii Herald - Hits");
        Assert.Contains(calls, call => call.Rule == "fight.capacitor");
        Feed(fight, 1, "Warp scramble attempt from Corpii Herald to you!");
        Feed(fight, 1, "Hostile Pilot[VOID](Demo Ship) misses you completely - Autocannon");
        Feed(fight, 1, "Stasis webifier from Hostile Pilot[VOID](Demo Ship) to you!");
        Feed(fight, 1, "Energy neutralizer from Hostile Pilot[VOID](Demo Ship) to you!");
        Assert.Null(Combat(fight, 1));
    }

    [Fact]
    public void SuccessfulAndFailedWritesProjectDistinctCues()
    {
        var route = new WebUiEndpoints.Route("Hek", "watching", 3, [new("Kari", "camp")]);
        var result = new RouteFeature.RouteNotice(1, "Pilot", "Rerouted", ExtraJumps: 5, Crossing: 3, CampSystem: "Austraka");
        var rerouted = WebUiEndpoints.FlightCue(null, new(null, result), route);
        Assert.Equal(5, rerouted?.ExtraJumps);
        Assert.Equal("Austraka", rerouted?.Place);
        Assert.Equal("3 ahead", rerouted?.Detail);

        var failure = result with { Title = "Reroute failed", ExtraJumps = null, Reason = RouteFeature.WaypointAccess, Crossing = 1 };
        var failed = WebUiEndpoints.FlightCue(null, new(null, failure), route);
        Assert.Equal(RouteFeature.NotRerouted, failed?.Title);
        Assert.Equal("waypoint-warning", failed?.Tone);
        Assert.Equal("WAYPOINT ACCESS", failed?.Detail);

        var snapshot = new WebUiEndpoints.PhoneStatus(true, true, Now, 1, "Demo Pilot", "Sist", "space",
            failed, route, new(2, "Codex"));
        var json = JsonSerializer.Serialize(snapshot, WebUiEndpoints.Json);
        Assert.DoesNotContain("Soon", json);
        Assert.DoesNotContain("WatchRules", json);
        Assert.DoesNotContain("Coverage", json, StringComparison.OrdinalIgnoreCase);
        using var body = JsonDocument.Parse(json);
        Assert.Equal(2, body.RootElement.GetProperty("Watch").GetProperty("MaxJumps").GetInt32());
    }

    private static List<FightState.Call> Feed(FightState fight, int seconds, string line)
    {
        var at = Now.AddSeconds(seconds);
        return fight.Feed($"[ {at:yyyy.MM.dd HH:mm:ss} ] (combat) {line}", at, Site);
    }

    private static WebUiEndpoints.Cue? Combat(FightState fight, int seconds)
        => WebUiEndpoints.FlightCue(fight.ReadPlayerPressure(Site, Now.AddSeconds(seconds)), null, null);

    private static RouteFeature.WatchedRoute Route(params GateReport[] reports)
        => new("Hek", "watching", 3, ["Kari", "Kamela", "Hek"], [.. reports], null, true);

    private static GateReport Report(int jump, string side, string kind)
        => new("System", "Gate", jump, side, kind, Now, Now, "Intel", "Evidence");
}
