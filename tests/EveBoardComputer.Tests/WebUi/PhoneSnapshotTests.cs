using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.WebUi;

public sealed class PhoneSnapshotTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CampsOnEitherSideBelongToTheCrossingAndSilenceIsAGap()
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
                Assert.Equal("gap", second.State);
                Assert.Empty(second.Reports);
            });
    }

    [Fact]
    public void ClearRequiresReportsFromBothSidesAndNoThreatEvidence()
    {
        var departure = Report(0, "departure", "intel_clear");
        var arrival = Report(1, "arrival", "intel_clear");
        Assert.Equal("gap", WebUiEndpoints.NextGates(Route(departure))[0].State);
        Assert.Equal("clear", WebUiEndpoints.NextGates(Route(departure, arrival))[0].State);
        Assert.Equal("gap", WebUiEndpoints.NextGates(Route(departure, arrival, Report(1, "arrival", "gate_kill")))[0].State);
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

        var soon = WebUiEndpoints.Soon([first, second]);
        Assert.Equal(["jobs_ready", "extractor", "contract_due", "job_due", "contract_expires"], soon.Select(t => t.Kind));
        Assert.Equal(["First", "Second", "Second", "First", "Second"], soon.Select(t => t.Pilot));
        Assert.Null(soon[0].At);
    }

    private static RouteFeature.WatchedRoute Route(params GateReport[] reports)
        => new("Hek", "watching", 3, ["Kari", "Kamela", "Hek"], [.. reports], null, true);

    private static GateReport Report(int jump, string side, string kind)
        => new("System", "Gate", jump, side, kind, Now, Now, "Intel", "Partial", "Evidence");
}
