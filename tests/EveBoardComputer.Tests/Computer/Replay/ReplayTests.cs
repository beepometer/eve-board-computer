using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
using Xunit.Abstractions;
using LiveKill = EveBoardComputer.Models.LiveKill;

namespace EveBoardComputer.Tests.Computer.Replay;

/// <summary>
/// Recorded logs in, alerts out: an evening near Tama replayed through the engine as the app
/// composes it (killfeed, an intel channel and a corp channel, the game log with a jump and a
/// fight), on a fake clock. Kill fixtures are R2Z2 entries, chat logs UTF-16 with the client's
/// header, the game log UTF-8 with the client's color tags.
/// </summary>
public sealed class ReplayTests(ITestOutputHelper output)
{
    private static readonly DateTime Start = new(2026, 11, 28, 20, 58, 0, DateTimeKind.Utc);
    private static DateTime At(int h, int m, int s) => new(2026, 11, 28, h, m, s, DateTimeKind.Utc);

    private static ComputerConfig Config() => new()
    {
        Radius = 5,
        IntelChannels = ["intel"],
        SystemReports = false, // the system report asks ESI and zKillboard: not part of a replay
        Watchers = false,
        Voice = true,
    };

    private static ReplayEngine Evening(ComputerConfig config, TimeSpan? feedDelay = null)
    {
        var replay = new ReplayEngine(Start, config);
        replay.Pilot.SetWho(new EveBoardComputer.Auth.StoredCharacter(90000001, "Demo Pilot", "", [], DateTimeOffset.UtcNow));
        replay.Pilot.MoveTo(ReplayEngine.Tama, config.Radius);
        replay.Pilot.SetOnline(true);
        // What the fitting engine would have said about the flown Rifter
        replay.GameLog.Fight.Ship = new FightState.ShipProfile("Rifter", 450, 400, 500, 0, 0, 4.5);
        replay.Killmails("killfeed.json", feedDelay);
        replay.ChatLogFile("chatlog-intel.txt", "Tama_Intel_20261128_204520_90000001.txt");
        replay.ChatLogFile("chatlog-corp.txt", "Corp_20261128_204520_90000001.txt");
        replay.GameLogFile("gamelog.txt", "20261128_204512_90000001.txt");
        return replay;
    }

    private void Dump(IEnumerable<Alert> alerts)
    {
        foreach (var a in alerts)
            output.WriteLine($"{a.Time:HH:mm:ss} p{a.Priority} {a.RuleId} | {a.Text} | {a.Speech} | spoken={a.Spoken}");
    }

    [Fact]
    public async Task InterleavedClientsKeepCombatAndTravelOnTheFollowedPilot()
    {
        using var replay = new ReplayEngine(Start, Config());
        replay.Pilot.SetWho(new EveBoardComputer.Auth.StoredCharacter(90000001, "Demo Pilot", "", [], DateTimeOffset.UtcNow));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var primary = Path.Combine(replay.GameLogs, "20261128_205800_90000001.txt");
        var alt = Path.Combine(replay.GameLogs, "20261128_205800_90000002.txt");
        File.WriteAllText(primary, "Listener: Demo Pilot\r\n");
        File.WriteAllText(alt, "Listener: Demo Alt\r\n");
        await replay.GameLog.StepAsync(true, CancellationToken.None);

        File.AppendAllLines(alt,
        [
            "[ 2026.11.28 20:58:01 ] (None) Jumping from Tama to Nourvukaiken",
            "[ 2026.11.28 20:58:03 ] (combat) Warp scramble attempt from Alt Hostile[TEST](Demo Ship) to you!"
        ]);
        File.AppendAllLines(primary,
        [
            "[ 2026.11.28 20:58:02 ] (None) Jumping from Tama to Kedama",
            "[ 2026.11.28 20:58:04 ] (combat) Warp scramble attempt from Primary Hostile[TEST](Demo Ship) to you!"
        ]);
        replay.Time.Advance(TimeSpan.FromSeconds(5));
        await replay.GameLog.StepAsync(true, CancellationToken.None);

        Assert.Equal(ReplayEngine.Kedama, replay.Pilot.Now.SystemId);
        Assert.Equal("Nourvukaiken", replay.GameLog.SessionFor(90000002)?.System);
        Assert.Contains(replay.Alerts.All, a => a.Subject?.Contains("Primary Hostile") == true);
        Assert.DoesNotContain(replay.Alerts.All, a => a.Subject?.Contains("Alt Hostile") == true);
        Assert.True(replay.GameLog.Fight.Active(Start.AddSeconds(5)));
        replay.Pilot.SetWho(new EveBoardComputer.Auth.StoredCharacter(90000002, "Demo Alt", "", [], DateTimeOffset.UtcNow));
        Assert.False(replay.GameLog.Fight.Active(Start.AddSeconds(5)));
        Assert.Equal("Nourvukaiken", replay.GameLog.Session?.System);
    }

    [Fact]
    public async Task SignedInClientsKeepTheirMissionFightAndCueAcrossFollowChanges()
    {
        using var replay = new ReplayEngine(Start, Config());
        var primary = new StoredCharacter(1, "Demo Pilot", "", [], Start);
        var scout = new StoredCharacter(2, "Demo Scout", "", [], Start);
        StoredCharacter[] pilots = [primary, scout];
        replay.Pilot.SetRoster(pilots, primary);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.MoveTo(ReplayEngine.Tama, () => 5, characterId: scout.CharacterId);
        var view = replay.Get<IBoardComputerView>();
        var board = replay.Get<BoardComputer>();
        await view.FightMissionAsync("Primary mission", [new("Wave 1", "First trigger", "")], default, primary.CharacterId);
        await view.FightMissionAsync("Scout mission", [new("Wave 1", "Scout trigger", "")], default, scout.CharacterId);

        var primaryLog = Path.Combine(replay.GameLogs, "20261128_205800_1.txt");
        var scoutLog = Path.Combine(replay.GameLogs, "20261128_205800_2.txt");
        await File.WriteAllTextAsync(primaryLog, Header(primary.Name));
        await File.WriteAllTextAsync(scoutLog, Header(scout.Name));
        await replay.GameLog.StepAsync(true, default);
        replay.Time.Advance(TimeSpan.FromSeconds(5));
        await File.AppendAllLinesAsync(primaryLog,
        [
            "[ 2026.11.28 20:58:01 ] (combat) 350 from Primary Hostile[STAR](Demo Ship) - Railgun - Hits",
            "[ 2026.11.28 20:58:03 ] (combat) Warp disruption attempt from Demo Ship [STAR] [Primary Hostile] - to Demo Ship [TEST] [Demo Pilot] -"
        ]);
        await File.AppendAllLinesAsync(scoutLog,
        [
            "[ 2026.11.28 20:58:01 ] (None) Jumping from Tama to Nourvukaiken",
            "[ 2026.11.28 20:58:01 ] (combat) Warp disruption attempt from Demo Ship 3 [TEST] [Bystander Pilot] - to Demo Ship [TEST] [Demo Pilot] -",
            "[ 2026.11.28 20:58:02 ] (combat) 450 from Scout Hostile[STAR](Demo Ship 2) - Autocannon - Hits",
            "[ 2026.11.28 20:58:04 ] (combat) Warp scramble attempt from Demo Ship 2 [STAR] [Scout Hostile] - to Demo Ship [TEST] [Demo Scout] -"
        ]);
        await replay.GameLog.StepAsync(true, default);
        await replay.Trust.StepAsync(default);

        Assert.Equal("Nourvukaiken", (await view.PilotAsync(default, scout.CharacterId)).System);
        Assert.Equal(ReplayEngine.Nourvukaiken, replay.Pilot.FixFor(scout.CharacterId).SystemId);
        var cues = WebUiEndpoints.PilotCues(board, board.FollowedPilot, null, null, null, [board.PilotFixFor(scout.CharacterId)]);
        Assert.Collection(cues,
            cue => Assert.Equal(("Tackled", null, "Point · Primary Hostile · Demo Ship"), (cue.Title, cue.Pilot, cue.Text)),
            cue => Assert.Equal(("Tackled", "Demo Scout", "Scram · Scout Hostile · Demo Ship 2"), (cue.Title, cue.Pilot, cue.Text)));
        Assert.Contains(replay.Alerts.All, a => a.Delivery is { PilotId: 2, Title: "Tackled", Place: "Nourvukaiken" });

        var contact = Assert.Single(replay.Alerts.All, a => a.RuleId == "fight.under_fire" && a.CharacterId == scout.CharacterId);
        Assert.Equal("Under fire", contact.Delivery?.Title);
        Assert.Equal(Start.AddSeconds(2), contact.Delivery?.Observed);
        Assert.DoesNotContain(replay.Alerts.All, a => a.Subject?.Contains("Bystander Pilot") == true);

        replay.Pilot.SetRoster(pilots, scout);
        Assert.Equal("Scout mission", replay.GameLog.Fight.TrackedMission()?.Title);
        Assert.Equal("Primary mission", replay.GameLog.FightFor(primary.CharacterId).TrackedMission()?.Title);
        Assert.Equal("Scout Hostile", Assert.Single(replay.GameLog.Fight.Read(board.UtcNow).Attackers).Name);
        Assert.Equal("Primary Hostile", Assert.Single(replay.GameLog.FightFor(primary.CharacterId).Read(board.UtcNow).Attackers).Name);

        replay.Time.Advance(TimeSpan.FromSeconds(1));
        await File.AppendAllLinesAsync(scoutLog, ["[ 2026.11.28 20:58:06 ] (notify) Docked at Scout Station"]);
        await File.AppendAllLinesAsync(primaryLog, ["[ 2026.11.28 20:58:06 ] (None) Jumping from Tama to Kedama"]);
        await replay.GameLog.StepAsync(true, default);
        await replay.Trust.StepAsync(default);

        Assert.Empty(board.CombatCues(board.FollowedPilot));
        var reviews = replay.Trust.Debriefs.All().OrderBy(d => d.Encounter?.CharacterId).ToArray();
        Assert.Collection(reviews,
            review => Assert.Equal((1L, "Tama", 350L, "jumped out"), (review.Encounter?.CharacterId, review.System, review.DamageIn, review.Ending)),
            review => Assert.Equal((2L, "Nourvukaiken", 450L, "docked"), (review.Encounter?.CharacterId, review.System, review.DamageIn, review.Ending)));
        Assert.Equal("Scout trigger", replay.GameLog.Fight.TrackedMission()?.Next?.Trigger);

        static string Header(string pilot) => $"""
            ------------------------------------------------------------
              Gamelog
              Listener: {pilot}
              Session Started: 2026.11.28 20:58:00
            ------------------------------------------------------------

            """;
    }

    [Fact]
    public async Task BatchedJumpsReachRouteAndTrustInLogOrder()
    {
        using var replay = new ReplayEngine(Start, Config());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(ReplayEngine.Kedama));
        route.Apply(new RouteRequest(ReplayEngine.Sujarento, AddWaypoint: true));
        var trust = replay.Trust;
        trust.Ledger.Open(new Prediction("first", Start, "route.camp_ahead", "camp", 0.75, "likely",
            ReplayEngine.Tama, null, Start.AddMinutes(10), "", GateTo: ReplayEngine.Kedama));
        trust.Ledger.Open(new Prediction("second", Start, "route.camp_ahead", "camp", 0.75, "likely",
            ReplayEngine.Kedama, null, Start.AddMinutes(10), "", GateTo: ReplayEngine.Okkamon));

        var gamelog = Path.Combine(replay.GameLogs, "20261128_205800_90000001.txt");
        File.WriteAllText(gamelog, "Listener: Demo Pilot\r\n");
        await replay.GameLog.StepAsync(true, CancellationToken.None);
        var first = Start.AddSeconds(3);
        var second = Start.AddSeconds(8);
        File.AppendAllLines(gamelog,
        [
            $"[ {first:yyyy.MM.dd HH:mm:ss} ] (None) Jumping from Tama to Kedama",
            $"[ {second:yyyy.MM.dd HH:mm:ss} ] (None) Jumping from Kedama to Okkamon",
        ]);
        replay.Time.Advance(TimeSpan.FromSeconds(12));
        await replay.GameLog.StepAsync(true, CancellationToken.None);
        route.Step();
        await trust.StepAsync(CancellationToken.None);

        var state = Assert.IsType<RouteWatch.State>(route.Watch.Current);
        Assert.Equal(ReplayEngine.Okkamon, state.Here);
        Assert.Equal(ReplayEngine.Sujarento, Assert.Single(state.Destinations));
        Assert.Equal(second, state.LastMove);
        Assert.Equal(first, trust.Ledger.Pending().Single(p => p.Id == "first").PassedAt);
        Assert.Equal(second, trust.Ledger.Pending().Single(p => p.Id == "second").PassedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DockingDropsQueuedHullSpeechBeforePlayback(bool samePoll)
    {
        const long pilot = 90000001;
        using var replay = new ReplayEngine(Start, new ComputerConfig { Voice = true });
        replay.Pilot.SetWho(new StoredCharacter(pilot, "Demo Pilot", "", [], Start));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetOnline(true);
        replay.GameLog.Fight.Ship = new("Confessor", 500, 1000, 900, 0, 0, 5);
        var board = replay.Get<BoardComputer>();
        var log = Path.Combine(replay.GameLogs, $"20261128_205800_{pilot}.txt");
        await File.WriteAllTextAsync(log, "Listener: Demo Pilot\r\n");
        await replay.GameLog.StepAsync(true, default);

        var hitAt = Start.AddSeconds(1);
        var dockAt = Start.AddSeconds(2);
        var hit = $"[ {hitAt:yyyy.MM.dd HH:mm:ss} ] (combat) 1000 from Raider - Hits";
        var dock = $"[ {dockAt:yyyy.MM.dd HH:mm:ss} ] (notify) Docked at Tama Station.";
        replay.Time.SetUtcNow(samePoll ? dockAt : hitAt);
        await File.AppendAllLinesAsync(log, samePoll ? [hit, dock] : [hit]);
        await replay.GameLog.StepAsync(true, default);

        var alert = Assert.Single(replay.Alerts.All, a => a.RuleId == "fight.hull_soon");
        var arbiter = new SpeechArbiter();
        arbiter.Add(Assert.Single(replay.Speech.All), -1);
        var batch = arbiter.TakeForPlayback(replay.Time.GetUtcNow().UtcDateTime.AddMilliseconds(100));
        if (!samePoll)
        {
            Assert.True(board.CanInterrupt(alert));
            Assert.Single(batch);
            replay.Time.SetUtcNow(dockAt);
            await File.AppendAllLinesAsync(log, [dock]);
            await replay.GameLog.StepAsync(true, default);
        }
        Assert.False(board.CanInterrupt(alert));
        Assert.True(alert.Delivery!.Fresh(replay.Time.GetUtcNow().UtcDateTime));
        await SpeechService.PlayBatchAsync(batch, (line, _) => throw new InvalidOperationException($"Spoke stale warning: {line}"));
    }

    [Theory]
    [InlineData(true, "fight.capacitor", "Capacitor empty in")]
    [InlineData(false, "fight.hull_soon", "Hull gone in")]
    public async Task CombatCountdownIsTheOnlyAlertAndSpokenLine(bool repair, string rule, string prefix)
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig { Voice = true });
        var pilot = new StoredCharacter(90000001, "Demo Pilot", "", [], Start);
        replay.Pilot.SetWho(pilot);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetOnline(true);
        var fight = replay.GameLog.Fight;
        fight.Ship = repair
            ? new FightState.ShipProfile("Confessor", 5000, 5000, 900, 30, 0, 5)
            {
                Capacitor = new(100, 300, 6, 0, [], [], new Dictionary<long, long>())
            }
            : new("Confessor", 500, 1000, 900, 0, 0, 5);
        var alerts = new List<Alert>();
        replay.Get<AlertBus>().Interrupt += alerts.Add;

        var log = Path.Combine(replay.GameLogs, "20261128_205800_90000001.txt");
        await File.WriteAllTextAsync(log, "Listener: Demo Pilot\r\n");
        await replay.GameLog.StepAsync(true, default);

        for (var s = 1; s <= 26; s++)
        {
            var at = Start.AddSeconds(s);
            replay.Time.SetUtcNow(at);
            var incoming = repair || s < 8 ? 20 : 500;
            var incomingLine = repair && s < 5 ? "Raider misses you completely" : $"{incoming} from Raider - Hits";
            var shot = s % 3 == 0 ? "30 to Raider - Pulse Laser - Grazes" : "Your Pulse Laser misses Raider completely";
            await File.AppendAllLinesAsync(log,
            [
                $"[ {at:yyyy.MM.dd HH:mm:ss} ] (combat) {incomingLine}",
                $"[ {at:yyyy.MM.dd HH:mm:ss} ] (combat) {shot}",
                $"[ {at:yyyy.MM.dd HH:mm:ss} ] (combat) 1 GJ energy neutralized Raider - Small Energy Neutralizer"
            ]);
            await replay.GameLog.StepAsync(true, default);
            await replay.Trust.StepAsync(default);

            if (repair && s < 5) Assert.Empty(replay.Speech.All);
            if (s == (repair ? 5 : 8))
            {
                var board = replay.Get<BoardComputer>();
                var cue = Assert.Single(WebUiEndpoints.PilotCues(board, board.FollowedPilot, null, null, null, []));
                Assert.Equal("Under fire", cue.Title);
                Assert.NotNull(repair ? cue.CapSeconds : cue.HullSeconds);
                Assert.Equal(cue.Title, board.LiveAlert?.Delivery?.Title);
            }
        }

        if (repair) Assert.Equal(0, fight.Cap(Start.AddSeconds(26))!.Pct);
        var alert = Assert.Single(replay.Alerts.All, a => a.Kind == "combat");
        Assert.Equal(rule, alert.RuleId);
        Assert.Equal(alert, Assert.Single(alerts));
        var queued = Assert.Single(replay.Speech.All);
        var arbiter = new SpeechArbiter();
        arbiter.Add(queued, -1);
        Assert.Matches($@"^{prefix} \d+ seconds\.$", Assert.Single(arbiter.Take(queued.At.AddMilliseconds(100))).Text);
        Assert.Equal("Under fire", alert.Delivery!.Title);

        replay.Time.Advance(TimeSpan.FromSeconds(56));
        await replay.Trust.StepAsync(default);
        var review = replay.Trust.Review(Assert.Single(replay.Trust.Debriefs.All()).Id);
        Assert.Equal(100, review?.Estimate?.GrazedPercent);
        Assert.True(review?.Estimate?.MissedPercent > 50);
        Assert.Equal(26, review?.Estimate?.NeutralizedGj);
        Assert.Single(replay.Speech.All);
    }

    [Fact]
    public async Task EveningNearTama_RaisesTheExpectedAlerts()
    {
        using var replay = Evening(Config());
        await replay.RunAsync(until: At(21, 30, 0));
        var alerts = replay.Alerts.All;
        Dump(alerts);

        (DateTime, int, string, string)[] expected =
        [
            // The pod belongs to the Venture pilot. The next independent loss triggers the camp warning.
            (At(20, 58, 31), 2, "killfeed.kill", "Kill in your system in Tama: Venture (1.2M ISK) by 4 pilots in Catalyst, on a stargate."),
            (At(21, 2, 1), 2, "threat.camp", "Likely camp on the Nourvukaiken gate in Tama · 3 observed kills · 4 min span · distinct intercepted pilots · same attackers · interdictor"),
            (At(21, 2, 1), 2, "killfeed.kill", "Kill in your system in Tama: Rifter (3.5M ISK) by 4 pilots in Catalyst, on a stargate."),
            // Intel: the repeat 15 s later is held back, the MOTD and the corp channel are not intel
            (At(21, 2, 6), 2, "intel.report", "Tama Intel: Tama (in your system) — Scout Alpha: Nourvukaiken gate in tama +4 red"),
            // The NPC kill in Tama and the Jita kill say nothing; the Atron gang comes closer
            (At(21, 3, 21), 0, "killfeed.kill", "Kill 3 jumps out in Sujarento: Venture (1.2M ISK) by 3 pilots in Atron."),
            (At(21, 4, 31), 0, "intel.clear", "Tama Intel: Okkamon (2 jumps out) — Scout Bravo: Okkamon clr"),
            (At(21, 4, 31), 2, "threat.gang", "3-pilot gang (Atron) seen in Okkamon, 2 jumps out. About 2 minutes of travel."),
            (At(21, 4, 31), 1, "killfeed.kill", "Kill 2 jumps out in Okkamon: Rifter (3.3M ISK) by 3 pilots in Atron."),
            // Game log: the jump moves the pilot at once, then the fight on the other side
            (At(21, 6, 21), 1, "nav.arrived", "Autopilot: destination reached, Nourvukaiken."),
            (At(21, 6, 32), 2, "fight.under_fire", "Under fire"),
            (At(21, 6, 32), 2, "fight.hull_soon", "Hull "),
            (At(21, 6, 32), 2, "fight.tackle", "Tackled"),
            // Intel after the jump counts from Nourvukaiken: Tama is one jump now
            (At(21, 7, 31), 1, "intel.raw", "Tama Intel: Tama (1 jump out) — Scout Alpha: sabre left tama, now kedama"),
            // The next replay tick after the fight's log delivery grace.
            (At(21, 8, 1), 1, "debrief.fight", "Debrief: 9 s in the Rifter in Nourvukaiken, logged 1,166 in, 275 out"),
            // Twenty quiet minutes end the session
            (At(21, 27, 1), 1, "session.report", "Session 21:06-21:06 UTC: 0 thousand ISK bounties, damage taken 1,166, dealt 275, 1 jumps."),
        ];
        Assert.Equal(expected.Length, alerts.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            var (time, priority, rule, text) = expected[i];
            var a = alerts[i];
            Assert.True((time, priority, rule) == (a.Time, a.Priority, a.RuleId) && a.Text.StartsWith(text, StringComparison.Ordinal),
                $"alert {i}: expected {time:HH:mm:ss} p{priority} {rule} \"{text}\", got {a.Time:HH:mm:ss} p{a.Priority} {a.RuleId} \"{a.Text}\"");
        }

        // The structured side the journal keeps
        var camp = alerts.Single(a => a.RuleId == "threat.camp");
        Assert.Equal((0.94, ReplayEngine.Tama, "the Nourvukaiken gate"), (camp.Confidence!.Value, camp.SystemId!.Value, camp.Subject));
        Assert.Equal(ReplayEngine.TamaNourvukaikenGate, camp.Payload!.Value.GetProperty("gate_id").GetInt64());
        var kill = alerts.First(a => a.RuleId == "killfeed.kill");
        Assert.Equal(131000101, kill.Payload!.Value.GetProperty("killmail_id").GetInt64());
        Assert.Equal("https://zkillboard.com/kill/131000101/", kill.Url);
        Assert.Equal(ReplayEngine.Okkamon, alerts.Single(a => a.RuleId == "intel.clear").SystemId);

        Assert.Equal(["fight.under_fire", "fight.hull_soon", "fight.tackle"], alerts.Where(a => a.Spoken).Select(a => a.RuleId));
        Assert.Equal(alerts.Where(a => a.Spoken).Select(a => a.Speech ?? a.Text), replay.Speech.All.Select(s => s.Text));

        // The pilot followed the game log into Nourvukaiken, with the near systems counted from there
        Assert.Equal(ReplayEngine.Nourvukaiken, replay.Pilot.Now.SystemId);
        Assert.Equal(1, replay.Pilot.Now.Near[ReplayEngine.Tama]);
        Assert.Null(replay.GameLog.Session!.Current(At(21, 30, 0))); // the session ended
    }

    [Fact]
    public async Task KillsTheFeedDeliversLate_AreTrackedButNotAnnounced()
    {
        // zKillboard sometimes gets killmails hours late: old news is not read out, but camps still show on the threat page
        using var replay = Evening(Config(), feedDelay: TimeSpan.FromMinutes(11));
        await replay.RunAsync(until: At(21, 10, 0));
        var alerts = replay.Alerts.All;
        Dump(alerts);
        Assert.DoesNotContain(alerts, a => a.RuleId is "killfeed.kill" or "threat.camp" or "threat.gang");
        var camp = Assert.Single(replay.Killfeed.Threats.Camps(At(21, 10, 0)));
        Assert.Equal((ReplayEngine.TamaNourvukaikenGate, 1, 1), (camp.GateId, camp.Kills, camp.Pods));
        Assert.Equal(2, replay.Killfeed.KillsSeen); // the third feed entry arrives at 21:12:41
        Assert.Contains(alerts, a => a.RuleId == "intel.report");
    }

    [Fact]
    public async Task RepublishingAKillUnderANewSequenceDoesNotCreateACamp()
    {
        var config = Config();
        using var replay = new ReplayEngine(Start, config);
        replay.Pilot.MoveTo(ReplayEngine.Tama, config.Radius);
        replay.Pilot.SetOnline(true);
        await replay.Killfeed.StepAsync(default);

        LiveKill GateKill(long id, DateTime at) => new()
        {
            KillmailId = id,
            Esi = new()
            {
                KillmailTime = at, SolarSystemId = ReplayEngine.Tama, Victim = new() { ShipTypeId = 587, CharacterId = 100 + id },
                Attackers = [new() { CharacterId = 1, AllianceId = 99, ShipTypeId = 16240 }]
            },
            Zkb = new() { LocationId = ReplayEngine.TamaNourvukaikenGate }
        };

        replay.Feed.Publish(GateKill(1, Start));
        await replay.Killfeed.StepAsync(default);
        replay.Feed.Publish(GateKill(1, Start));
        await replay.Killfeed.StepAsync(default);

        Assert.Single(replay.Killfeed.Threats.Recent(Start));
        Assert.DoesNotContain(replay.Alerts.All, a => a.RuleId == "threat.camp");
        replay.Time.Advance(TimeSpan.FromMinutes(1));
        replay.Feed.Publish(GateKill(2, Start.AddMinutes(1)));
        await replay.Killfeed.StepAsync(default);

        Assert.Equal(2, replay.Killfeed.Threats.Recent(Start).Count);
        Assert.Single(replay.Alerts.All, a => a.RuleId == "threat.camp");
    }

    [Fact]
    public async Task ReplayStopsAtTheReceiptCutoff()
    {
        using var replay = new ReplayEngine(Start, Config());
        var cutoff = Start.AddSeconds(37);
        var delivered = new List<int>();
        replay.At(cutoff - replay.ReadLag - TimeSpan.FromSeconds(2), () => delivered.Add(1));
        replay.At(cutoff - replay.ReadLag, () => delivered.Add(2));
        replay.At(cutoff - replay.ReadLag + TimeSpan.FromMilliseconds(1), () => delivered.Add(3));

        await replay.RunAsync(cutoff);

        Assert.Equal([1, 2], delivered);
        Assert.Equal(cutoff, replay.Time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task ReplayClampsTheFinalIdleAdvance()
    {
        using var replay = new ReplayEngine(Start, Config());
        var cutoff = Start.AddSeconds(37);
        await replay.RunAsync(cutoff);
        Assert.Equal(cutoff, replay.Time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task EventRules_ApplyInTheReplay()
    {
        // The pilot switched kill alerts off and keeps intel silent
        var config = Config();
        config.Events["kill"] = new EventRule { Enabled = false };
        config.Events["intel"] = new EventRule { Speak = false };
        config.CombatAlerts = false;
        using var replay = Evening(config);
        await replay.RunAsync(until: At(21, 10, 0));
        var alerts = replay.Alerts.All;
        Dump(alerts);
        Assert.DoesNotContain(alerts, a => a.Kind == "kill" || a.Kind == "combat");
        Assert.Contains(alerts, a => a.RuleId == "threat.camp"); // camps are intel, still raised
        Assert.All(alerts.Where(a => a.Kind == "intel"), a => Assert.False(a.Spoken));
        Assert.DoesNotContain(replay.Speech.All, s => s.Kind == "intel");
    }
}
