using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

/// <summary>The loss autopsy's counterfactual, from a recorded fight.</summary>
public sealed class AutopsyTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 19, 38, 58, DateTimeKind.Utc);

    private static FightSample S(int sec, double tank, FightState.Verdict verdict, bool tackled = false, double exit = 13)
        => new(T0.AddSeconds(sec), tank, tank > 0.5 ? $"shield about {tank * 100:0}%" : $"armor about {tank * 200:0}%", 150, null, exit, verdict, tackled,
            tackled ? "Hostile Atron" : null, null);

    private static Alert Call(int sec, string rule, string speech) => new(T0.AddSeconds(sec), 1, "combat", speech, RuleId: rule, Speech: speech);

    private static Evidence.Kill Loss(int sec) => new(T0.AddSeconds(sec), 30002811, null, false, true, false, false, "Vexor", [], 0, 131000999, "3 attackers (Thrasher, Atron)");

    [Fact]
    public void LeavingAtLosing_WouldHaveSavedIt()
    {
        var samples = Enumerable.Range(0, 75).Select(i => S(i, 1 - i / 80.0,
            i < 33 ? FightState.Verdict.Holding : i < 51 ? FightState.Verdict.Thinning : FightState.Verdict.Leave, tackled: i >= 36)).ToList();
        var calls = new[] { Call(33, "fight.losing", "Losing. Plan exit."), Call(51, "fight.leave", "Warp out now.") };
        var a = AutopsyBuilder.Build(Loss(74), "Okkamon", samples, calls);
        Assert.Equal("Lost 74 s into the fight to 3 attackers (Thrasher, Atron).", a.Verdict[0]);
        Assert.Equal("“Losing. Plan exit.” came 41 s before the loss, “Warp out now.” came 23 s before the loss.", a.Verdict[1]);
        // The Atron's scram landed 3 s after "Losing": too soon for a 13 s exit
        Assert.StartsWith("Estimate: Leaving at “Losing. Plan exit.” would probably not have worked: Hostile Atron tackled you 3 s later", a.Counterfactual);
        Assert.Equal(T0.AddSeconds(36), a.PointOfNoReturn);
        Assert.Contains(a.Timeline, e => e.Text == "The numbers turn against you (estimate)");
        Assert.Contains("estimates", a.Note);
    }

    [Fact]
    public void NoTackle_LeavingInTimeSavesIt_OrIsTooLate()
    {
        var samples = Enumerable.Range(0, 60).Select(i => S(i, 1 - i / 60.0, i < 20 ? FightState.Verdict.Holding : FightState.Verdict.Thinning)).ToList();
        var early = AutopsyBuilder.Build(Loss(60), null, samples, [Call(20, "fight.losing", "Losing. Plan exit.")]);
        Assert.StartsWith("Estimate: Leaving at “Losing. Plan exit.” (40 s before the loss; getting out takes about 13 s) would probably have saved the ship.", early.Counterfactual);
        Assert.Null(early.PointOfNoReturn);
        var late = AutopsyBuilder.Build(Loss(60), null, samples, [Call(52, "fight.leave", "Warp out now.")]);
        Assert.StartsWith("Estimate: Even “Warp out now.” came too late", late.Counterfactual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASecondTackleCanBlockAnExitAfterTheFirstClears(bool tackledAgain)
    {
        var samples = new List<FightSample>
        {
            S(0, 1, FightState.Verdict.Holding, tackled: true),
            S(10, 0.8, FightState.Verdict.Holding),
            S(20, 0.6, FightState.Verdict.Thinning)
        };
        if (tackledAgain) samples.Add(S(25, 0.5, FightState.Verdict.Tackled, tackled: true));
        var review = AutopsyBuilder.Build(Loss(40), null, samples, [Call(20, "fight.leave", "Warp out now.")]);

        Assert.Contains(review.Timeline, e => e.At == T0.AddSeconds(10) && e.Text == "Tackle cleared");
        Assert.Contains(tackledAgain ? "tackled you 5 s later" : "would probably have saved the ship", review.Counterfactual);
        Assert.Equal(tackledAgain ? 2 : 1, review.Timeline.Count(e => e.Text.StartsWith("Tackled by", StringComparison.Ordinal)));
        Assert.Null(review.PointOfNoReturn);
    }

    [Fact]
    public void NoFightRecorded_SaysSo()
    {
        var a = AutopsyBuilder.Build(Loss(0), "Okkamon", [], [new Alert(T0.AddSeconds(-60), 2, "intel", "Probable gate camp on the Kedama gate", RuleId: "threat.camp")]);
        Assert.Null(a.Counterfactual);
        Assert.Equal(["Intel: Probable gate camp on the Kedama gate", "Vexor destroyed"], a.Timeline.Select(e => e.Text));
        Assert.Contains("journal only", a.Note);
    }
}
