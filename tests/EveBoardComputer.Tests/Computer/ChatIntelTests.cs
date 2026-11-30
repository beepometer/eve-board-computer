using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

public sealed class ChatIntelTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 19, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void NamedGatePreservesChannelAndBothTimestamps()
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(ReplayEngine.Kedama, Systems: [ReplayEngine.Nourvukaiken, ReplayEngine.Tama, ReplayEngine.Kedama], WatchOnly: true));
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 18:59:00 ] Scout > Nourvukaiken gate in Tama +3 reds");
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 18:59:30 ] Scout > Tama +7 on gate");
        var row = Assert.Single(route.View(replay.Pilot.Now)!.Reports);
        Assert.Equal(("arrival", "Tama Intel", "Partial"), (row.Side, row.Source, row.Coverage));
        Assert.Equal(Now.AddMinutes(-1), row.At);
        Assert.Equal(Now, row.Observed);
    }

    [Theory]
    [InlineData("Kedama clear, Tama +5 on gate")]
    [InlineData("Tama +5 on gate, Kedama clear")]
    public void ClausesAssignVerdictsToTheirOwnSystems(string message)
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Chat.HandleIntel("Tama Intel", $"[ 2026.11.29 19:00:00 ] Scout > {message}");

        var hostile = Assert.Single(replay.Alerts.All, a => a.SystemId == ReplayEngine.Tama);
        Assert.Equal(("intel.report", 2), (hostile.RuleId, hostile.Priority));
        var clear = Assert.Single(replay.Alerts.All, a => a.SystemId == ReplayEngine.Kedama);
        Assert.Equal(("intel.clear", 0), (clear.RuleId, clear.Priority));
    }

    [Theory]
    [InlineData("Kedama and Tama clear")]
    [InlineData("Kedama, Tama clear")]
    [InlineData("Jita or Tama clear")]
    [InlineData("Tama clear?")]
    public void AmbiguousClearRemainsRawIntel(string message)
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Chat.HandleIntel("Tama Intel", $"[ 2026.11.29 19:00:00 ] Scout > {message}");

        var raw = Assert.Single(replay.Alerts.All);
        Assert.Equal("intel.raw", raw.RuleId);
        Assert.Contains(message, raw.Text);
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:01 ] Scout > Tama +5 on gate");
        Assert.Contains(replay.Alerts.All, a => a is { RuleId: "intel.report", Priority: 2, SystemId: ReplayEngine.Tama });
    }
}
