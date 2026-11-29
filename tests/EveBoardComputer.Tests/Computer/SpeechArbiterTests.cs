using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class SpeechArbiterTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Urgent_InterruptsALesserLine_ButNotAnotherUrgentOne()
    {
        var a = new SpeechArbiter();

        Assert.True(a.Add(new("Warp scramble.", 2, "combat", T0), playingPriority: 1));
        Assert.False(a.Add(new("Web.", 2, "combat", T0), playingPriority: 2));
        Assert.False(a.Add(new("Web.", 2, "combat", T0), playingPriority: -1)); // nothing playing
    }

    [Fact]
    public void Info_IsNeverSpoken_OnlyKeptForBriefings()
    {
        var a = new SpeechArbiter();
        a.Add(new("Jumped to Hek.", 0, "system", T0), -1);

        Assert.Empty(a.Take(T0.AddSeconds(5), inCombat: false));
        Assert.Single(a.Digest(T0.AddMinutes(-1)));
    }

    [Fact]
    public void Notable_WaitsForQuiet_AfterUrgent()
    {
        var a = new SpeechArbiter();
        a.Add(new("Tackled.", 2, "combat", T0), -1);
        a.Add(new("Skill done.", 1, "skills", T0), -1);

        var first = a.Take(T0.AddSeconds(1), inCombat: false);
        Assert.Equal(["Tackled."], first.Select(l => l.Text));
        Assert.Empty(a.Take(T0.AddSeconds(3), inCombat: false)); // still within the quiet window
        Assert.Equal(["Skill done."], a.Take(T0.AddSeconds(8), inCombat: false).Select(l => l.Text));
    }

    [Fact]
    public void Notable_IsHeldDuringCombat_AndExpiresIfCombatLasts()
    {
        var a = new SpeechArbiter();
        a.Add(new("Order undercut.", 1, "market", T0), -1);

        Assert.Empty(a.Take(T0.AddSeconds(10), inCombat: true));
        Assert.Empty(a.Take(T0.AddMinutes(3), inCombat: false)); // stale by then
        Assert.Equal(0, a.Pending);
    }

    [Fact]
    public void Urgent_ExpiresIfItCouldNotBeSpokenInTime()
    {
        var a = new SpeechArbiter();
        a.Add(new("Gate camp.", 2, "kill", T0), -1);

        Assert.Empty(a.Take(T0.AddSeconds(45), inCombat: false));
    }

    [Fact]
    public void TestPhrases_NeverExpire()
    {
        var a = new SpeechArbiter();
        a.Add(new("Testing.", 1, "say", T0), -1);

        Assert.Equal(["Testing."], a.Take(T0.AddMinutes(10), inCombat: true).Select(l => l.Text));
    }

    [Fact]
    public void Urgent_IsDueAfterAShortBurstWindow_NotableWaitsLonger()
    {
        var a = new SpeechArbiter();
        a.Add(new("Warp out now.", 2, "combat", T0), -1);
        Assert.InRange(a.WaitHint(T0).TotalMilliseconds, 50, 100);
        Assert.Equal(["Warp out now."], a.Take(T0.AddMilliseconds(80), inCombat: true).Select(l => l.Text));

        var b = new SpeechArbiter();
        b.Add(new("Skill done.", 1, "skills", T0), -1);
        Assert.InRange(b.WaitHint(T0.AddMilliseconds(100)).TotalMilliseconds, 290, 320);
        Assert.Empty(b.Take(T0.AddMilliseconds(80), inCombat: false));
        Assert.Equal(TimeSpan.FromSeconds(1), new SpeechArbiter().WaitHint(T0)); // nothing queued
    }

    [Fact]
    public void BurstIsSpokenAsAWhole()
    {
        var a = new SpeechArbiter();
        a.Add(new("Kill A.", 1, "kill", T0), -1);
        Assert.Empty(a.Take(T0.AddMilliseconds(100), inCombat: false)); // burst still arriving
        a.Add(new("Kill B.", 1, "kill", T0.AddMilliseconds(200)), -1);
        a.Add(new("Kill C.", 1, "kill", T0.AddMilliseconds(300)), -1);

        var lines = a.Take(T0.AddSeconds(2), inCombat: false);
        Assert.Equal(["3 kills nearby."], lines.Select(l => l.Text));
    }
}
