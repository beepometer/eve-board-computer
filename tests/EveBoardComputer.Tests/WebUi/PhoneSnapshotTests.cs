using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.WebUi;

public sealed class PhoneSnapshotTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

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
                Assert.Equal(new(7, 22, Now, "departure"), first.Camp);
            },
            second =>
            {
                Assert.Equal("Kamela", second.System);
                Assert.Equal("unreported", second.State);
                Assert.True(second.Checked);
            },
            third => Assert.Equal("camp", third.State));
    }

    [Fact]
    public void ClearRequiresReportsFromBothSidesAndNoThreatEvidence()
    {
        var departure = Report(0, "departure", "intel_clear");
        var arrival = Report(1, "arrival", "intel_clear");
        Assert.Equal("unreported", WebUiEndpoints.NextGates(Route(departure))[0].State);
        Assert.Equal("clear", WebUiEndpoints.NextGates(Route(departure, arrival))[0].State);
        Assert.Equal("kill", WebUiEndpoints.NextGates(Route(departure, arrival, Report(1, "arrival", "gate_kill")))[0].State);
    }

    [Fact]
    public void WarningUsesTheMatchingRowNameAndTackleTakesPriority()
    {
        var warning = new RouteFeature.RouteNotice(1, "Pilot", RouteFeature.NotRerouted, Place: "Departure system",
            Reason: RouteFeature.NextGate, Crossing: 1, CampSide: "departure");
        var reroute = new RouteFeature.RerouteState(warning, new(1, "Pilot", "Rerouted", ExtraJumps: 5));
        var gates = WebUiEndpoints.NextGates(Route(Report(0, "departure", "likely_camp")), warning);
        var route = new WebUiEndpoints.Route("Hek", "watching", 3, gates, Passed: 2, SetBy: "Codex");
        var cue = WebUiEndpoints.FlightCue(null, reroute, route, Now);
        Assert.Equal("Not rerouted", cue?.Title);
        Assert.Equal("NEXT GATE", cue?.Detail);
        Assert.Equal(gates[0].System, cue?.Place);

        var tackle = new AlertDelivery("fight", 3, "Scram attempt", 1, "Pilot", "Kari", Now,
            Now.AddSeconds(20), Now.AddMinutes(1), AwayAlerts.Tackle, Source: "Rook Venn · Svipul");
        Assert.Equal("Scrambled", WebUiEndpoints.FlightCue(tackle, reroute, route, Now)?.Title);
        Assert.Equal("NO WARP", WebUiEndpoints.FlightCue(tackle, reroute, route, Now)?.Detail);
        Assert.Equal("Not rerouted", WebUiEndpoints.FlightCue(tackle, reroute, route, tackle.Expires)?.Title);
    }

    [Fact]
    public void SuccessfulAndFailedWritesProjectDistinctCues()
    {
        var route = new WebUiEndpoints.Route("Hek", "watching", 3, [new("Kari", "camp")]);
        var result = new RouteFeature.RouteNotice(1, "Pilot", "Rerouted", ExtraJumps: 5, Crossing: 3, CampSystem: "Austraka");
        var rerouted = WebUiEndpoints.FlightCue(null, new(null, result), route, Now);
        Assert.Equal(5, rerouted?.ExtraJumps);
        Assert.Equal("Austraka", rerouted?.Place);
        Assert.Equal("3 ahead", rerouted?.Detail);

        var failure = result with { Title = "Reroute failed", ExtraJumps = null, Reason = RouteFeature.WaypointAccess, Crossing = 1 };
        var failed = WebUiEndpoints.FlightCue(null, new(null, failure), route, Now);
        Assert.Equal("Reroute failed", failed?.Title);
        Assert.Equal("WAYPOINT ACCESS", failed?.Detail);

        var snapshot = new WebUiEndpoints.PhoneStatus(true, true, Now, 1, "Pilot", "Sist", "space",
            failed, null, route, new(2, "Codex"));
        var json = JsonSerializer.Serialize(snapshot, WebUiEndpoints.Json);
        Assert.DoesNotContain("Soon", json);
        Assert.DoesNotContain("WatchRules", json);
        Assert.DoesNotContain("Coverage", json, StringComparison.OrdinalIgnoreCase);
        using var body = JsonDocument.Parse(json);
        Assert.Equal(2, body.RootElement.GetProperty("Watch").GetProperty("MaxJumps").GetInt32());
    }

    private static RouteFeature.WatchedRoute Route(params GateReport[] reports)
        => new("Hek", "watching", 3, ["Kari", "Kamela", "Hek"], [.. reports], null, true);

    private static GateReport Report(int jump, string side, string kind)
        => new("System", "Gate", jump, side, kind, Now, Now, "Intel", "Evidence");
}
