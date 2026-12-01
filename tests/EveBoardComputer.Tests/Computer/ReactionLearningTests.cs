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

    private static DebriefCall C(int sec, string rule) => new(T0.AddSeconds(sec), rule, "Tank thinning.", "pending", null);

    [Fact]
    public void FromDebriefUsesOnlyObservedExitsAfterActionableCalls()
    {
        var inferred = D("warped out (inferred)", true, 22, C(10, "fight.tank_thinning"));
        Assert.Null(ReactionLearning.FromDebrief(inferred, [S(0), S(10)]));
        var jump = D("jumped out", true, 14, C(10, "fight.hull_soon"));
        Assert.Equal(4.0, ReactionLearning.FromDebrief(jump, [S(0), S(10)])!.Seconds);
        Assert.Null(ReactionLearning.FromDebrief(jump with { Lost = true }, [S(0), S(10)]));
        Assert.Null(ReactionLearning.FromDebrief(jump, [S(0), S(10, tackled: true)]));
        Assert.Null(ReactionLearning.FromDebrief(jump, [S(15)]));
        Assert.Null(ReactionLearning.FromDebrief(D("docked", true, 9, C(10, "fight.hull_soon")), [S(0)]));
        Assert.Null(ReactionLearning.FromDebrief(D("jumped out", true, 200, C(10, "fight.hull_soon")), [S(0)]));
    }

    [Fact]
    public void Propose_OnlyWithEnoughSamples_AndASecondOfDifference()
    {
        TrustState R(params double[] seconds)
        {
            var state = new TrustState();
            foreach (var value in seconds) state.AddReaction(new ReactionSample(T0, "fight.hull_soon", value, "jumped out"));
            return state;
        }
        Assert.Null(ReactionLearning.Propose(R(5, 5, 5, 5), null));
        Assert.Null(ReactionLearning.Propose(R(3.5, 3.6, 3.2, 3.9, 3.4), null));
        var state = R(4.5, 5, 6, 5, 4.8, 9);
        var p = ReactionLearning.Propose(state, null)!;
        Assert.Equal(("reaction:5", "ReactionSeconds", 3.0, 5.0), (p.Id, p.Setting, (double)p.From!, (double)p.To));
        Assert.Contains("about 3 s earlier", p.Why);
        Assert.Null(ReactionLearning.Propose(state, 5));
        var slow = R(45, 45, 45, 45, 45);
        Assert.Equal(45, ReactionLearning.Learned(slow.Reactions));
        Assert.Equal(20.0, Assert.IsType<double>(ReactionLearning.Propose(slow, null)!.To));
        Assert.Null(ReactionLearning.Propose(slow, 20));
    }

    [Fact]
    public void DismissalExpiresAfterFiveNewReactionsEvenAtRetentionCap()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        var sample = new ReactionSample(T0, "fight.hull_soon", 5, "jumped out");
        for (var i = 0; i < TrustState.KeepReactions; i++) replay.Trust.Learn(sample);
        var proposal = Assert.Single(replay.Trust.Proposals());
        replay.Trust.Dismiss(proposal.Id);
        for (var i = 0; i < ReactionLearning.MinSamples - 1; i++) replay.Trust.Learn(sample);
        Assert.Empty(replay.Trust.Proposals());
        replay.Trust.Learn(sample);
        var folder = Path.GetDirectoryName(replay.Trust.Debriefs.FilePath!);
        var state = TrustState.Load(folder);
        Assert.Equal(TrustState.KeepReactions, state.Reactions.Count);
        Assert.Equal(TrustState.KeepReactions + ReactionLearning.MinSamples, (int)state.ReactionObservations);
        Assert.Equal(proposal.Id, ReactionLearning.Propose(state, null)?.Id);
    }

    [Fact]
    public async Task Accepting_ChangesTheSetting_AndTheLeaveCallsLeadTime()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false });
        var fight = replay.GameLog.Fight;
        fight.Ship = new FightState.ShipProfile("Rifter", 450, 400, 500, 0, 0, 4.5);
        var exitBefore = fight.ExitSeconds;
        foreach (var s in new[] { 5.0, 5.5, 4.5, 6, 5 })
            replay.Trust.Learn(new ReactionSample(T0, "fight.hull_soon", s, "jumped out"));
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
