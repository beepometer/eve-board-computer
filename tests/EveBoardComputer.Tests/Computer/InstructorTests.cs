using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

/// <summary>Instructor mode: a spoken "why" after fight calls, retiring rule by rule.</summary>
public sealed class InstructorTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);

    private static Alert? Leave(AlertBus bus) => bus.Raise(2, "combat", "Leave now: your tank will not hold long enough to warp later.", "Warp out now.",
        facts: new AlertFacts("fight.leave", Payload: new { why = "Incoming about 300 per second against repairs of 0: shield and armor gone in about 12 seconds at worst. Getting out takes about 10." }));

    [Fact]
    public void Off_SaysNothingMore_On_ExplainsTheCall()
    {
        using var off = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false });
        _ = off.Trust;
        Leave(off.Get<AlertBus>());
        Assert.DoesNotContain(off.Alerts.All, a => a.RuleId == "instructor.why");

        using var on = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false, Instructor = true });
        _ = on.Trust;
        Leave(on.Get<AlertBus>());
        var why = Assert.Single(on.Alerts.All, a => a.RuleId == "instructor.why");
        Assert.Equal("Why: Incoming about 300 per second against repairs of 0: shield and armor gone in about 12 seconds at worst.", why.Speech);
        Assert.Equal("fight.leave", why.Subject);
        Assert.NotNull(on.Trust.Snapshot("trust"));
    }

    [Fact]
    public void FollowedFiveTimes_TheExplanationRetires()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false, Instructor = true });
        var call = new DebriefCall(T0.AddSeconds(10), "fight.leave", "Warp out now.", "pending", null);
        var d = new Debrief("d", T0, T0.AddSeconds(14), null, null, 0, 0, null, null, null, "jumped out", true, T0.AddSeconds(14), [call], []);
        var samples = new[] { new FightSample(T0.AddSeconds(10), 0.4, null, 100, 8, 9.5, FightState.Verdict.Leave, false, null, null) };
        for (var i = 0; i < TrustFeature.InstructorRetireAfter; i++) replay.Trust.CountFollowedForTest(d, samples);
        Leave(replay.Get<AlertBus>());
        Assert.DoesNotContain(replay.Alerts.All, a => a.RuleId == "instructor.why");
        Assert.Contains("1 of", System.Text.Json.JsonSerializer.Serialize(replay.Trust.Snapshot("trust")));
    }
}
