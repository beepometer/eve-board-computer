using EveBoardComputer.Auth;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer.Replay;

public sealed class LiveAbyssTests
{
    private const long Pilot = 90000042, Home = 30000101, Origin = 30000102, Pocket = 32000042;
    private static readonly DateTime Entry = new(2026, 1, 2, 15, 58, 55, DateTimeKind.Utc);
    private static readonly DateTime Collapse = Entry.AddMinutes(20).AddSeconds(9);
    private const string PocketName = "AD042";

    [Fact]
    public async Task IncidentReplayUsesPocketForCombatAndKeepsOneDebriefUntilExit()
    {
        using var replay = CreateReplay();
        var board = replay.Get<BoardComputer>();
        replay.GameLogFile("abyss-live.txt", $"20260102_155400_{Pilot}.txt");

        replay.At(Entry.AddSeconds(1), async () =>
        {
            // The entry was observed by position polling. The gamelog's last jump still says Replay Origin.
            replay.Pilot.MoveTo(Pocket, () => 5, positionAt: Entry);
            await Step(replay);
        });
        replay.At(Entry.AddMinutes(4), async () =>
        {
            replay.Pilot.MoveTo(Pocket, 5);
            await Step(replay);
        });
        foreach (var minute in new[] { 15, 18, 19 })
            replay.At(Entry.AddMinutes(minute), () => Step(replay));
        replay.At(Entry.AddMinutes(19).AddSeconds(1), () =>
        {
            Assert.Empty(replay.Trust.Debriefs.All());
            Assert.Equal(Pocket, replay.GameLog.Fight.Recording.Site?.SystemId);
            Assert.Contains(board.LiveAlerts, a => a.RuleId == "abyss.timer");
        });
        replay.At(Entry.AddMinutes(19).AddSeconds(5), () =>
        {
            Assert.Contains(board.LiveAlerts, a => a.RuleId == "fight.capacitor" && a.Delivery?.Place == PocketName);
        });
        replay.At(Collapse, async () =>
        {
            replay.Pilot.MoveTo(Home, 5);
            await Step(replay);
        });

        await replay.RunAsync(Collapse.AddMinutes(2));

        var cap = Assert.Single(replay.Alerts.All, a => a.RuleId == "fight.capacitor");
        Assert.Equal(("Cap 0 s", Pocket, PocketName, true),
            (cap.Text, cap.SystemId, cap.Delivery?.Place, cap.Spoken));
        var boundary = Assert.Single(replay.Alerts.All, a => a.RuleId == "abyss.boundary");
        Assert.Equal(("Outside boundary. Move in.", 2, Pocket, Entry.AddSeconds(164)),
            (boundary.Text, boundary.Priority, boundary.SystemId, boundary.Time));
        var timers = replay.Alerts.All.Where(a => a.RuleId == "abyss.timer").ToArray();
        Assert.Equal(new[] { Entry.AddMinutes(15), Entry.AddMinutes(18), Entry.AddMinutes(19) }, timers.Select(a => a.Time));
        Assert.Equal(new[] { 0, 1, 2 }, timers.Select(a => a.Priority));
        Assert.All(timers, a => Assert.True(a.Spoken && a.SystemId == Pocket));
        Assert.Equal(3, replay.Speech.All.Count(s => s.Text.EndsWith("left.", StringComparison.Ordinal)));
        Assert.Single(replay.Speech.All, s => s.Text == boundary.Text);
        var pace = Assert.Single(replay.Alerts.All, a => a.RuleId == "abyss.pace");
        Assert.Equal(Pocket, pace.SystemId);
        Assert.InRange(pace.Time, Entry.AddMinutes(18).AddSeconds(1), Entry.AddMinutes(19));

        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal(PocketName, debrief.System);
        Assert.Equal(Pocket, debrief.Encounter?.SystemId);
        Assert.Equal(Collapse, debrief.LeftAt);
        Assert.Equal("left the Abyss", debrief.Ending);
        Assert.Equal(1646L, debrief.DamageIn);
        Assert.Equal(348L, debrief.DamageOut);
        Assert.Equal(Pocket, Assert.Single(replay.Alerts.All, a => a.RuleId == "debrief.fight").SystemId);
    }

    [Theory]
    [InlineData("(None) Jumping from AD042 to Replay Home", false)]
    [InlineData("(notify) Your ship has been destroyed.", true)]
    public async Task LoggedExitOrDeathCancelsTimerAndQueuedSpeech(string exit, bool lost)
    {
        using var replay = CreateReplay();
        var board = replay.Get<BoardComputer>();
        var path = Path.Combine(replay.GameLogs, $"20260102_155400_{Pilot}.txt");
        File.WriteAllText(path, "Listener: Live Replay Pilot\n");
        replay.At(Entry, () => Log(Entry, "(None) Jumping from Replay Origin to AD042"));
        replay.At(Entry.AddSeconds(10), () => Log(Entry.AddSeconds(10), "(combat) 300 from Devoted Hunter - Hits"));
        replay.At(Entry.AddMinutes(15), async () =>
        {
            await Step(replay);
            Assert.True(Assert.Single(replay.Speech.All, s => s.Text == "Abyss. 5 minutes left.").IsCurrent?.Invoke());
        });
        var exitAt = Entry.AddMinutes(15).AddSeconds(1);
        replay.At(exitAt, async () =>
        {
            await Log(exitAt, exit);
            Assert.False(Assert.Single(replay.Speech.All, s => s.Text == "Abyss. 5 minutes left.").IsCurrent?.Invoke());
            Assert.DoesNotContain(board.LiveAlerts, a => a.RuleId == "abyss.timer");
        });

        await replay.RunAsync(Entry.AddMinutes(21));

        Assert.Single(replay.Alerts.All, a => a.RuleId == "abyss.timer");
        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal((exitAt, lost), (debrief.LeftAt, debrief.Lost));
        Assert.Equal(lost ? FightMarker.Loss : FightMarker.Exit, debrief.Evidence?.Markers.Last().Kind);

        Task Log(DateTime at, string line)
        {
            File.AppendAllText(path, $"[ {at:yyyy.MM.dd HH:mm:ss} ] {line}\n");
            return Step(replay);
        }
    }

    private static ReplayEngine CreateReplay()
    {
        var start = Entry.AddMinutes(-5);
        var replay = new ReplayEngine(start, new ComputerConfig { SystemReports = false, Voice = true })
        {
            ReadLag = TimeSpan.Zero
        };
        var sde = ReplayEngine.Sde();
        sde.Systems[Home] = new("Replay Home", 1, 10000002, 20000020);
        sde.Systems[Origin] = new("Replay Origin", 1, 10000002, 20000020);
        sde.Systems[Pocket] = new(PocketName, -1, 12000001, 22000001);
        sde.Types[1001] = new("Ephialtes Lancer", 1982, false, null);
        sde.Types[1002] = new("Lucid Watchman", 1982, false, null);
        sde.Types[1003] = new("Devoted Hunter", 1982, false, null);
        sde.Index();
        replay.Pilot.SetSde(sde);
        replay.Pilot.SetWho(new StoredCharacter(Pilot, "Live Replay Pilot", "", [], start));
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(Home, 5);
        return replay;
    }

    private static Task Step(ReplayEngine replay) => replay.GameLog.StepAsync(true, CancellationToken.None);
}
