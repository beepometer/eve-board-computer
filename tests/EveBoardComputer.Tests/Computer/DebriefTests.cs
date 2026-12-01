using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

/// <summary>The debrief built from a recorded fight (samples and calls).</summary>
public sealed class DebriefTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);

    private static FightSample S(int sec, double tank, FightState.Verdict verdict = FightState.Verdict.Holding, string? target = null, double exit = 9)
        => new(T0.AddSeconds(sec), tank, $"armor about {tank * 100:0}%", 120, null, exit, verdict, false, null, target);

    private static Alert Call(int sec, string rule, string text, string speech)
        => new(T0.AddSeconds(sec), 1, "combat", text, RuleId: rule, Speech: speech);

    [Fact]
    public void DepartureTimingAndTankCallsAreRecordedAsFindings()
    {
        var samples = new[]
        {
            S(0, 0.9), S(30, 0.4, FightState.Verdict.Thinning),
            S(41, 0.22, FightState.Verdict.Leave), S(52, 0.3, FightState.Verdict.Leave)
        };
        var calls = new[]
        {
            Call(30, "fight.tank_thinning", "Tank thinning.", "Tank thinning."),
            Call(41, "fight.hull_soon", "Estimated time to hull: 8 s.", "Hull 8 seconds."),
        };
        var d = DebriefBuilder.Build("x", T0, T0.AddSeconds(52), "Myrmidon", "Kedama", 18240, 26410, samples, calls,
            left: true, how: "jumped out", leftAt: T0.AddSeconds(52));

        Assert.Equal(("armor about 22%", 0.22), (d.ClosestCall, d.LowestPct));
        Assert.All(d.Calls, c =>
        {
            Assert.Equal("estimate", c.Outcome);
            Assert.Null(c.PredictionId);
        });
        Assert.Equal("You jumped out 22 s after the first tank warning.", Assert.Single(d.Change));
        Assert.Equal("52 s", DebriefBuilder.Duration(d.Duration));
        Assert.Equal("2 min 12 s", DebriefBuilder.Duration(TimeSpan.FromSeconds(132)));
        Assert.DoesNotContain("armor", DebriefBuilder.Spoken(d));
    }

    [Fact]
    public void DeepTankWithoutACall_ReportsTheLowestEstimate()
    {
        var samples = new[] { S(0, 0.8), S(20, 0.15), S(40, 0.3) };
        var d = DebriefBuilder.Build("y", T0, T0.AddSeconds(40), null, null, 900, 1200, samples, [], false, "stayed", null);
        Assert.Equal("Lowest tank estimate: armor about 15%.", Assert.Single(d.Change));
    }

    [Fact]
    public void SavedAdviceIsShownAsFindingsInFightReview()
    {
        var d = DebriefBuilder.Build("old", T0, T0.AddSeconds(40), null, null, 900, 1200, [], [], false, "stayed", null) with
        {
            Calls =
            [
                new(T0.AddSeconds(5), "fight.kill_order", "Primary B. Webs.", "not followed", null),
                new(T0.AddSeconds(10), "fight.leave", "Warp out now.", "untested", null)
            ],
            Change = ["You left 22 s after “Warp out now.”; getting out takes about 9 s. Start aligning at the first call."]
        };

        var review = FightReview.Build(d, null);
        Assert.Contains(review.Timeline, e => e.Text == "Hull approaching (estimate).");
        Assert.DoesNotContain(review.Timeline, e => e.Text.StartsWith("Primary"));
        Assert.DoesNotContain("Start aligning", review.Change);
    }
}
