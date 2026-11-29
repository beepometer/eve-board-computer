using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

/// <summary>Learned reaction time: measured in debriefs, proposed for the leave call, applied only when accepted.</summary>
public sealed class ReactionLearningTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);

    private static FightSample S(int sec, bool tackled = false, double exit = 12)
        => new(T0.AddSeconds(sec), 0.5, "armor about 50%", 100, 20, exit, FightState.Verdict.Thinning, tackled, tackled ? "X" : null, null);

    private static Debrief D(string ending, bool left, int leftAt, params DebriefCall[] calls)
        => new("d", T0, T0.AddSeconds(leftAt), "Myrmidon", "Kedama", 1000, 1000, 0.4, "armor about 40%", T0, ending, left, left ? T0.AddSeconds(leftAt) : null, [.. calls], []);

    private static DebriefCall C(int sec, string rule) => new(T0.AddSeconds(sec), rule, "Losing. Plan exit.", "pending", null);

    [Fact]
    public void FromDebrief_TakesTheAlignOutOfAWarp_CountsJumpsWhole()
    {
        // Exit 12 s = 7 s align + 3 s reaction + 2 s margin: the hits stopped 12 s after "Losing", so 5 s to react
        var warp = ReactionLearning.FromDebrief(D("warped out (inferred: the hits stopped while losing)", true, 22, C(10, "fight.losing")), [S(0), S(10)], 3)!;
        Assert.Equal((5.0, "warped out", "fight.losing"), (warp.Seconds, warp.How, warp.Rule));
        var jump = ReactionLearning.FromDebrief(D("jumped out", true, 14, C(10, "fight.leave")), [S(0), S(10)], 3)!;
        Assert.Equal(4.0, jump.Seconds);
        // Tackled at the call: leaving was not possible, so it says nothing about reactions; stayed: nothing either
        Assert.Null(ReactionLearning.FromDebrief(D("jumped out", true, 40, C(10, "fight.leave")), [S(0), S(10, tackled: true)], 3));
        Assert.Null(ReactionLearning.FromDebrief(D("stayed", false, 40, C(10, "fight.leave")), [S(0)], 3));
        Assert.Null(ReactionLearning.FromDebrief(D("jumped out", true, 200, C(10, "fight.leave")), [S(0)], 3)); // minutes later: not a reaction
    }

    [Fact]
    public void Propose_OnlyWithEnoughSamples_AndASecondOfDifference()
    {
        List<ReactionSample> R(params double[] s) => s.Select((x, i) => new ReactionSample(T0.AddMinutes(i), "fight.leave", x, "jumped out")).ToList();
        Assert.Null(ReactionLearning.Propose(R(5, 5, 5, 5), null, []));              // four: too few
        Assert.Null(ReactionLearning.Propose(R(3.5, 3.6, 3.2, 3.9, 3.4), null, [])); // about the default
        var p = ReactionLearning.Propose(R(4.5, 5, 6, 5, 4.8, 9), null, [])!;
        Assert.Equal(("reaction:5", "ReactionSeconds", 3.0, 5.0), (p.Id, p.Setting, (double)p.From!, (double)p.To));
        Assert.Contains("about 3 s earlier", p.Why);
        // "Not now" holds until five more reactions came in
        Assert.Null(ReactionLearning.Propose(R(4.5, 5, 6, 5, 4.8, 9), null, [new Dismissed("reaction:5", 6)]));
        Assert.NotNull(ReactionLearning.Propose(R(4.5, 5, 6, 5, 4.8, 9, 5, 5, 5, 5, 5), null, [new Dismissed("reaction:5", 6)]));
        // Already accepted: nothing left to propose
        Assert.Null(ReactionLearning.Propose(R(4.5, 5, 6, 5, 4.8, 9), 5, []));
    }

    [Fact]
    public async Task Accepting_ChangesTheSetting_AndTheLeaveCallsLeadTime()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false });
        var fight = replay.GameLog.Fight;
        fight.Ship = new FightState.ShipProfile("Rifter", 450, 400, 500, 0, 0, 4.5);
        var exitBefore = fight.ExitSeconds;
        foreach (var s in new[] { 5.0, 5.5, 4.5, 6, 5 })
            replay.Trust.Learn(new ReactionSample(T0, "fight.leave", s, "jumped out"));
        var p = Assert.Single(replay.Trust.Proposals());

        // Proposed, never applied silently
        await replay.Trust.StepAsync(CancellationToken.None);
        Assert.Null(replay.Get<SettingsStore>().Current.ReactionSeconds);
        Assert.Equal(exitBefore, fight.ExitSeconds);

        replay.Trust.Accept(p.Id, replay.Get<SettingsStore>(), SettingsScope.Claude);
        Assert.Equal(5, replay.Get<SettingsStore>().Current.ReactionSeconds);
        await replay.Trust.StepAsync(CancellationToken.None);
        Assert.Equal(exitBefore + 2, fight.ExitSeconds);
        Assert.Empty(replay.Trust.Proposals());
        Assert.Throws<ArgumentException>(() => replay.Trust.Accept("reaction:9", replay.Get<SettingsStore>(), SettingsScope.Claude));
    }

    [Fact]
    public void Setting_IsClampedAndOpenToClaude()
    {
        var store = new SettingsStore(null);
        store.Apply(new JsonObject { ["ReactionSeconds"] = 99 }, SettingsScope.Claude, strict: true);
        Assert.Equal(20, store.Current.ReactionSeconds);
        store.Apply(new JsonObject { ["ReactionSeconds"] = 4.5 }, SettingsScope.Claude, strict: true);
        Assert.Equal(4.5, store.Current.ReactionSeconds);
        store.Apply(new JsonObject { ["ReactionSeconds"] = null }, SettingsScope.Claude, strict: true);
        Assert.Null(store.Current.ReactionSeconds);
    }
}
