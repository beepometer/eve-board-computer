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
    public void LeftLate_ClosestCall_KillOrderFollowed()
    {
        var samples = new[]
        {
            S(0, 0.9, target: "Pith Eliminator"), S(10, 0.7, target: "Pith Eliminator"), S(14, 0.62, target: "Pithi Arrogator"),
            S(30, 0.4, FightState.Verdict.Thinning), S(41, 0.22, FightState.Verdict.Leave), S(52, 0.3, FightState.Verdict.Leave)
        };
        var calls = new[]
        {
            Call(8, "fight.kill_order", "Primary: Pithi Arrogator (scrambles).", "Primary Pithi Arrogator. Scrambles."),
            Call(30, "fight.losing", "Losing the tank race: plan your exit.", "Losing. Plan exit."),
            Call(41, "fight.leave", "Leave now: your tank will not hold long enough to warp later.", "Warp out now."),
        };
        var d = DebriefBuilder.Build("x", T0, T0.AddSeconds(52), "Myrmidon", "Kedama", 18240, 26410, samples, calls,
            left: true, how: "warped out (inferred: the hits stopped while losing)", leftAt: T0.AddSeconds(52));

        Assert.Equal(("armor about 22%", 0.22), (d.ClosestCall, d.LowestPct));
        Assert.Equal(("followed", "you switched in 6 s"), (d.Calls[0].Outcome, d.Calls[0].Why));
        Assert.Equal(("pending", "you warped out 22 s after it"), (d.Calls[1].Outcome, d.Calls[1].Why));
        Assert.NotNull(d.Calls[1].PredictionId);
        // 22 s after "Losing" with a 9 s exit: start aligning at the first call
        Assert.Equal("You left 22 s after “Losing. Plan exit.”; getting out takes about 9 s. Start aligning at the first call.", d.Change[0]);
        Assert.Equal("52 s", DebriefBuilder.Duration(d.Duration));
        Assert.Equal("2 min 12 s", DebriefBuilder.Duration(TimeSpan.FromSeconds(132)));
        Assert.Contains("Closest call: armor about 22 percent", DebriefBuilder.Spoken(d));
    }

    [Fact]
    public void DeepTankWithoutACall_AndKillOrderIgnored()
    {
        var samples = new[] { S(0, 0.8, target: "A"), S(20, 0.15, target: "A"), S(40, 0.3, target: "A") };
        var calls = new[] { Call(5, "fight.kill_order", "Primary: B (webs).", "Primary B. Webs.") };
        var d = DebriefBuilder.Build("y", T0, T0.AddSeconds(40), null, null, 900, 1200, samples, calls, false, "stayed", null);
        Assert.Equal("not followed", d.Calls[0].Outcome);
        Assert.Contains(d.Change, c => c.StartsWith("The tank went down to armor about 15% with no leave call"));
        Assert.Contains(d.Change, c => c.StartsWith("Kill order: you kept shooting"));
    }
}
