using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.WebUi;

public sealed class PhoneSnapshotTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CampsOnEitherSideBelongToTheCrossingAndSilenceHasNoReport()
    {
        var departure = Report(0, "departure", "likely_camp");
        var arrival = Report(1, "arrival", "gate_kill");
        var unrelated = Report(2, "departure", "likely_camp");
        var behind = Report(0, "arrival", "crossing");

        var gates = WebUiEndpoints.NextGates(Route(departure, arrival, unrelated, behind));
        Assert.Collection(gates,
            first =>
            {
                Assert.Equal("Kari", first.System);
                Assert.Equal("camp", first.State);
                Assert.Equal([departure, arrival], first.Reports);
            },
            second =>
            {
                Assert.Equal("Kamela", second.System);
                Assert.Equal("unreported", second.State);
                Assert.Empty(second.Reports);
            });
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
    public void SoonMergesAltsInTimeOrderLimitsRowsAndIgnoresStaleData()
    {
        var first = new WatchersFeature.PilotDeadlines(1, "First",
        [
            new("Skills", Now, Now, "ready", [new("training", Now.AddHours(4))]),
            new("Industry", Now, Now, "ready", [new("jobs_ready", Count: 2), new("job_due", Now.AddHours(2))]),
            new("War notices", Now, Now, "stale", [new("war_active")])
        ]);
        var second = new WatchersFeature.PilotDeadlines(2, "Second",
        [
            new("PI", Now, null, "partial", [new("extractor", Now.AddMinutes(10))]),
            new("Contracts", Now, Now, "ready", [new("contract_due", Now.AddHours(1)), new("contract_expires", Now.AddHours(3))])
        ]);

        var soon = WebUiEndpoints.Soon([first, second], [], Now);
        Assert.Equal(["jobs_ready", "extractor", "contract_due", "job_due", "contract_expires"], soon.Select(t => t.Kind));
        Assert.Equal(["First", "Second", "Second", "First", "Second"], soon.Select(t => t.Pilot));
        Assert.Null(soon[0].At);
    }

    [Fact]
    public void FreshNextGateWarningsOutrankPriorRerouteAndDownstreamReportsDoNot()
    {
        var stop = Guid.NewGuid();
        var reroute = new RouteFeature.RerouteState(null, new(1, "Pilot", "Rerouted", StopRouteId: stop));
        var warning = new AlertDelivery("new-gate", 1, "Smartbomb camp ahead", 1, "Pilot", "Kari",
            Now.AddSeconds(-20), Now.AddMinutes(1), Now.AddMinutes(3), AwayAlerts.Gate, NextSystem: 2, Source: "zKill");
        var downstream = new WebUiEndpoints.Route("Hek", "watching", 3, [
            new("Kari", "unreported", []), new("Kamela", "camp", [Report(2, "arrival", "likely_camp")])
        ], null);
        Assert.Equal("Smartbomb camp ahead", WebUiEndpoints.FlightCue(warning, reroute, downstream, Now)?.Title);
        Assert.Equal("Rerouted", WebUiEndpoints.FlightCue(warning with { Expires = Now }, reroute, downstream, Now)?.Title);
        Assert.Equal("Camp ahead", WebUiEndpoints.FlightCue(null, null, downstream, Now)?.Title);
        var next = downstream with { Gates = [new("Kari", "camp", [Report(1, "arrival", "likely_camp")])] };
        Assert.Equal("Camp ahead", WebUiEndpoints.FlightCue(null, reroute, next, Now)?.Title);
        Assert.Equal(stop, reroute.Change!.StopRouteId);
    }

    [Fact]
    public void SoonIncludesFreshOffPilotOrderExceptionsAndLabelsPausedTraining()
    {
        var pilot = new WatchersFeature.PilotDeadlines(1, "Current", [
            new("Skills", Now, Now, "ready", [new("training_paused"), new("training", Now.AddHours(3))])
        ]);
        var order = new WatchersFeature.TradingInboxOrder(2, "Trading Alt", 10, "Shield Failover Report", "Amarr",
            "Undercut", 32, 31, Now.AddMinutes(-10), Now.AddHours(2), Now.AddMinutes(-1), Now.AddMinutes(-1),
            Now.AddMinutes(1), "ready");

        var soon = WebUiEndpoints.Soon([pilot], [
            order, order with { Item = "Expired book", BookUntil = Now },
            order with { Item = "Old report", EvidenceAt = Now.AddHours(-1) },
            order with { Item = "Unverified", RivalPrice = null }
        ], Now);
        Assert.Collection(soon,
            first => { Assert.Equal("Order undercut", first.Label); Assert.Equal("Trading Alt", first.Pilot); },
            second => Assert.Equal("Training paused", second.Label),
            third => Assert.Equal("Training ends", third.Label));
    }

    [Fact]
    public void PhoneWarningShowsTheOutcomeAndRouteOmitsFeedStates()
    {
        var warning = new RouteFeature.RouteNotice(1, "Pilot", "Likely camp", Place: "Kari", NotRerouted: true);
        var cue = WebUiEndpoints.FlightCue(null, new(warning, null), null, Now);
        Assert.Equal("Not rerouted", cue?.Detail);

        var route = new WebUiEndpoints.Route("Hek", "watching", 3,
            WebUiEndpoints.NextGates(Route(Report(1, "arrival", "likely_camp"))), null);
        var json = System.Text.Json.JsonSerializer.Serialize(route);
        Assert.DoesNotContain("Feed", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Coverage", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Partial", json, StringComparison.OrdinalIgnoreCase);
    }

    private static RouteFeature.WatchedRoute Route(params GateReport[] reports)
        => new("Hek", "watching", 3, ["Kari", "Kamela", "Hek"], [.. reports], null, true);

    private static GateReport Report(int jump, string side, string kind)
        => new("System", "Gate", jump, side, kind, Now, Now, "Intel", "Evidence");
}
