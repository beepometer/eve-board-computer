using System.Net;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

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
        Assert.Equal("likely lost", debrief.Ending);
        Assert.Equal(1646L, debrief.DamageIn);
        Assert.Equal(348L, debrief.DamageOut);
        Assert.Equal(Pocket, Assert.Single(replay.Alerts.All, a => a.RuleId == "debrief.fight").SystemId);
    }

    [Theory]
    [InlineData("(None) Jumping from AD042 to Replay Origin", false)]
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
        Assert.Equal(lost ? "ship lost" : "left the Abyss", debrief.Ending);
        Assert.Equal(lost ? FightMarker.Loss : FightMarker.Exit, debrief.Evidence?.Markers.Last().Kind);

        Task Log(DateTime at, string line)
        {
            File.AppendAllText(path, $"[ {at:yyyy.MM.dd HH:mm:ss} ] {line}\n");
            return Step(replay);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    [InlineData(14)]
    [InlineData(16)]
    public async Task CloneStationWithoutDeathLineStaysLikelyLostUnlessTheKillmailArrivesInTime(int? mailDelay)
    {
        const long kill = 8000042;
        using var replay = CreateReplay();
        var exit = Entry.AddSeconds(434);
        var lostAt = exit.AddSeconds(-1);
        var log = ScheduleCombat(replay);
        replay.At(lostAt, () => log(lostAt, "(notify) Docked at Replay Clone Station"));
        replay.At(exit, async () =>
        {
            Assert.Empty(replay.Trust.Debriefs.All());
            replay.Pilot.MoveTo(Home, () => 5, docked: true, dockedLocation: 60000042);
            await Step(replay);
        });
        string? debriefId = null;
        replay.At(exit.AddSeconds(1), () =>
        {
            var debrief = Assert.Single(replay.Trust.Debriefs.All());
            debriefId = debrief.Id;
            Assert.Equal((PocketName, exit, "likely lost", false, false),
                (debrief.System, debrief.LeftAt, debrief.Ending, debrief.Left, debrief.Lost));
            Assert.Equal((TimeSpan.FromSeconds(419), 4577L, 14895L), (debrief.Duration, debrief.DamageIn, debrief.DamageOut));
        });
        if (mailDelay is { } minutes)
            replay.At(exit.AddMinutes(minutes), () =>
            {
                replay.Killfeed.ProcessKill(Mail(kill - 1, Pilot, replay.Pilot.Now.SystemId, lostAt), notify: false);
                replay.Killfeed.ProcessKill(Mail(kill - 2, Pilot, Pocket, Entry.AddSeconds(-1)), notify: false);
                Assert.Equal("likely lost", Assert.Single(replay.Trust.Debriefs.All()).Ending);
                replay.Killfeed.ProcessKill(Mail(kill, Pilot, Pocket, lostAt), notify: false);
            });

        await replay.RunAsync(exit.AddMinutes(17));

        var saved = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal(debriefId, saved.Id);
        var alert = Assert.Single(replay.Alerts.All, a => a.RuleId == "debrief.fight");
        Assert.EndsWith("likely lost.", alert.Text);
        if (mailDelay is 5 or 14)
        {
            Assert.Equal(("ship lost", true, kill.ToString()), (saved.Ending, saved.Lost, saved.AutopsyId));
            var review = Assert.IsType<FightReview>(replay.Trust.Review(saved.Id));
            Assert.Equal(("Ship lost", kill.ToString()), (review.Outcome, review.KillmailId));
            Assert.Contains(review.Evidence!.Markers, m => m.At == lostAt && m.Kind == FightMarker.Loss);
            Assert.DoesNotContain(replay.Alerts.All, a => a.RuleId == "autopsy.loss" && a.SystemId == Pocket);
        }
        else
            Assert.Equal(("likely lost", false, null), (saved.Ending, saved.Lost, saved.AutopsyId));
    }

    [Theory]
    [InlineData(7, "left the Abyss")]
    [InlineData(20, "likely lost")]
    public async Task PositionBackAtOriginUsesTheDeadline(int minutes, string ending)
    {
        using var replay = CreateReplay();
        ScheduleCombat(replay);
        var exit = Entry.AddMinutes(minutes);
        replay.At(exit, async () =>
        {
            replay.Pilot.MoveTo(Origin, 5);
            await Step(replay);
        });
        await replay.RunAsync(exit.AddSeconds(2));

        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal((ending, ending == "left the Abyss", exit), (debrief.Ending, debrief.Left, debrief.LeftAt));
    }

    [Theory]
    [InlineData(910001, "left the Abyss")]
    [InlineData(910002, "likely lost")]
    public async Task FreshShipIdCanSettleAnUnexpectedExit(long exitShip, string ending)
    {
        var http = new MockHttpMessageHandler()
            .QueueJsonResponse(new { ship_item_id = 910001, ship_type_id = 587 })
            .QueueJsonResponse(new { ship_item_id = exitShip, ship_type_id = 587 });
        using var replay = CreateReplay(b => b.Services.AddSingleton(sp => new EsiClient(new HttpClient(http),
            new EsiClientOptions { CheckRouteHealth = false }, NullLogger<EsiClient>.Instance, sp.GetRequiredService<TimeProvider>())));
        replay.Get<SsoOptions>().ClientId = "fixture";
        var pilot = replay.Pilot.Now.Who! with { RefreshToken = "fixture", Scopes = ["esi-location.read_ship_type.v1"] };
        replay.Get<TokenStore>().Upsert(pilot);
        replay.Get<EveSsoService>().SeedAccessToken(Pilot, "fixture", TimeSpan.FromHours(1));
        replay.Pilot.SetWho(pilot);

        ScheduleCombat(replay);
        var releaseShipRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replay.At(Entry.AddSeconds(1), async () =>
        {
            var visit = replay.GameLog.FightPilots().Single(p => p.Id == Pilot).Abyss;
            Assert.NotNull(await visit!.EntryShip!.WaitAsync(TimeSpan.FromSeconds(5)));
            http.BeforeResponse = (_, ct) => releaseShipRead.Task.WaitAsync(ct);
        });
        var exit = Entry.AddMinutes(8);
        Task<bool>? shipCheck = null;
        replay.At(exit.AddSeconds(1), async () =>
        {
            replay.Pilot.MoveTo(Home, () => 5, positionAt: exit);
            await Step(replay);
            var live = replay.GameLog.FightPilots().Single(p => p.Id == Pilot);
            shipCheck = Assert.Single(live.Completed).AbyssExit!.ShipSurvived;
        });
        replay.At(exit.AddSeconds(2), async () =>
        {
            Assert.Equal("likely lost", Assert.Single(replay.Trust.Debriefs.All()).Ending);
            Assert.DoesNotContain(replay.Alerts.All, a => a.RuleId == "debrief.fight");
            releaseShipRead.SetResult();
            await shipCheck!.WaitAsync(TimeSpan.FromSeconds(5));
        });
        await replay.RunAsync(exit.AddSeconds(3));
        Assert.Equal(ending, Assert.Single(replay.Trust.Debriefs.All()).Ending);
        Assert.EndsWith(ending + ".", Assert.Single(replay.Alerts.All, a => a.RuleId == "debrief.fight").Text);
    }

    private static LiveKill Mail(long kill, long pilot, long system, DateTime at) => new()
    {
        KillmailId = kill,
        Esi = new()
        {
            KillmailTime = at, SolarSystemId = system, Victim = new() { CharacterId = pilot, ShipTypeId = 587 },
            Attackers = [new() { ShipTypeId = 1003 }]
        }
    };

    private static Func<DateTime, string, Task> ScheduleCombat(ReplayEngine replay)
    {
        var path = Path.Combine(replay.GameLogs, $"20260102_155400_{Pilot}.txt");
        File.WriteAllText(path, "Listener: Live Replay Pilot\n");
        replay.Pilot.MoveTo(Origin, 5);
        replay.At(Entry, async () =>
        {
            replay.Pilot.MoveTo(Pocket, 5);
            await Step(replay);
        });
        var first = Entry.AddSeconds(14);
        var last = Entry.AddSeconds(433);
        replay.At(first, () => Log(first, "(combat) 4577 from Devoted Hunter - Hits"));
        replay.At(last, () => Log(last, "(combat) 14895 to Devoted Hunter - Hits"));
        return Log;

        Task Log(DateTime at, string line)
        {
            File.AppendAllText(path, $"[ {at:yyyy.MM.dd HH:mm:ss} ] {line}\n");
            return Step(replay);
        }
    }

    private static ReplayEngine CreateReplay(Action<IHostApplicationBuilder>? configure = null)
    {
        var start = Entry.AddMinutes(-5);
        var replay = new ReplayEngine(start, new ComputerConfig { SystemReports = false, Voice = true }, configure: configure)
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
