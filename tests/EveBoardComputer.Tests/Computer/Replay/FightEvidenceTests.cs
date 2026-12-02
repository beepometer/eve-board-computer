using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Computer.Replay;

public sealed class FightEvidenceTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);
    private const long Pilot = 90000001;
    private const string KillmailScope = "esi-killmails.read_killmails.v1";

    private static ReplayEngine Create(bool esi = true, bool feed = false)
    {
        var replay = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false, Killfeed = feed });
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetWho(new StoredCharacter(Pilot, "Demo Pilot", "", esi ? [KillmailScope] : [], DateTimeOffset.UtcNow));
        replay.Pilot.SetOnline(true);
        // Keep the tank healthy so the scenario can test a historical loss prediction by itself.
        replay.GameLog.Fight.Ship = new FightState.ShipProfile("Rifter", 4000, 3000, 2000, 0, 0, 4.5);
        _ = replay.Trust;
        return replay;
    }

    private static async Task At(ReplayEngine replay, int second, bool feed = false)
    {
        replay.Time.SetUtcNow(new DateTimeOffset(T0.AddSeconds(second)));
        if (feed) await replay.Killfeed.StepAsync(CancellationToken.None);
        await replay.Trust.StepAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DockAndUndockInvalidateOldTankBeforeTheNextCombatLineInTheSameRead()
    {
        using var replay = Create();
        var live = replay.GameLog.FightPilots().Single(p => p.Id == Pilot);
        var oldRequest = live.BeginProfileRefresh(T0, force: true)!.Value;
        var log = Path.Combine(replay.GameLogs, $"20261129_200000_{Pilot}.txt");
        File.WriteAllText(log, "Gamelog" + Environment.NewLine);
        await replay.GameLog.StepAsync(true, default);
        replay.Time.SetUtcNow(T0.AddSeconds(15));
        File.AppendAllLines(log,
        [
            "[ 2026.11.29 20:00:05 ] (notify) Docked at Tama Station.",
            "[ 2026.11.29 20:00:08 ] (notify) Undocking from Tama Station to Tama solar system.",
            "[ 2026.11.29 20:00:11 ] (combat) 100 from Hostile Pilot[RDLN](Sabre) - Hits"
        ]);
        await replay.GameLog.StepAsync(true, default);
        Assert.Null(live.Fight.Ship);
        Assert.Null(live.Fight.TimeToHull(T0.AddSeconds(15)));
        Assert.Equal(100, live.Fight.Recording.At(T0, T0.AddSeconds(15)).DamageIn);

        var profile = new FightState.ShipProfile("Demo Ship", 600, 300, 400, 1, 0, 5);
        var fit = new FitParser.ParsedFit(2, "Demo Ship", [], [], [])
        {
            ShipItemId = 123, ChargeSnapshotAt = T0.AddSeconds(10)
        };
        var overlapping = live.BeginProfileRefresh(T0.AddSeconds(15), force: true)!.Value;
        var latest = live.BeginProfileRefresh(T0.AddSeconds(15), force: true)!.Value;
        Assert.False(live.PublishProfile(oldRequest, fit, profile, T0.AddSeconds(15)));
        Assert.False(live.PublishProfile(latest, fit with { ChargeSnapshotAt = T0.AddSeconds(7) }, profile, T0.AddSeconds(15)));
        Assert.True(live.PublishProfile(latest, fit, profile, T0.AddSeconds(15)));
        Assert.False(live.PublishProfile(overlapping, fit, profile with { Shield = 9000 }, T0.AddSeconds(15)));
        Assert.Equal(500, live.Fight.Estimate(T0.AddSeconds(11)).ShieldLow);
        Assert.Equal("Demo Ship", live.Fight.Recording.Ship);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LastFightLoadsDiskDebriefsOnlyForTheirPilot(bool attributed)
    {
        using var replay = Create();
        var beforeLoad = new JsonLineStore<Debrief>(replay.Get<ComputerOptions>().Folder, TrustFeature.DebriefsFile, d => d.Id);
        var previous = DebriefBuilder.Build("20261129195900", T0.AddMinutes(-1), T0.AddSeconds(-24), "Rifter", "Tama",
            null, null, [], [], false, "quiet", null);
        beforeLoad.Put(previous);
        var owned = previous with { Id = $"{Pilot}-{ReplayEngine.Tama}-20261129195900",
            Encounter = new(Pilot, ReplayEngine.Tama, previous.Start) };
        if (attributed) beforeLoad.Put(owned);

        Assert.NotNull(replay.Trust.Review(previous.Id));
        Assert.Equal(attributed ? owned.Id : null, replay.Trust.LatestReview(Pilot)?.Id);
        Assert.Null(replay.Trust.LatestReview(Pilot + 1));
    }

    [Fact]
    public async Task FightReviewRequiresAnEncounterAndReadsOnlyItsPilotAndEvidence()
    {
        using var replay = Create();
        var trust = replay.Trust;
        foreach (var pilot in new[] { Pilot, Pilot + 1 })
        {
            var fight = DebriefBuilder.Build($"fight-{pilot}", T0, T0.AddSeconds(20), "Demo Ship", "Tama",
                null, null, [], [], false, "quiet", null);
            trust.Debriefs.Put(fight with { Encounter = new(pilot, ReplayEngine.Tama, T0) });
        }
        var view = replay.Get<IBoardComputerView>();
        Assert.Contains("An encounter ID is required", await ComputerTools.Computer(view, "fight"));
        using var result = System.Text.Json.JsonDocument.Parse(await ComputerTools.Computer(view, "fight", id: $"fight-{Pilot + 1}"));
        Assert.Equal(Pilot + 1, result.RootElement.GetProperty("PilotId").GetInt64());
        Assert.Equal($"fight-{Pilot + 1}", result.RootElement.GetProperty("Id").GetString());
    }

    private static void Hit(ReplayEngine replay, int second)
    {
        var at = T0.AddSeconds(second);
        replay.Time.SetUtcNow(new DateTimeOffset(at));
        replay.GameLog.HandleCombat($"[ {at:yyyy.MM.dd HH:mm:ss} ] (combat) 100 from Hostile Pilot[RDLN](Sabre) - Hits");
    }

    private static void LegacyLossPrediction(ReplayEngine replay) => replay.Get<AlertBus>().Raise(2, "combat", "Legacy ship loss forecast.", facts: new AlertFacts("fight.leave"));

    private static Killmail Loss(long id, DateTime when) => new()
    {
        KillmailId = id, KillmailTime = when, SolarSystemId = ReplayEngine.Tama,
        Victim = new KillmailVictim { CharacterId = Pilot, ShipTypeId = 587 },
        Attackers = [new KillmailAttacker { CharacterId = 90000002, ShipTypeId = 22456 }]
    };

    private static async Task StartFight(ReplayEngine replay, bool feed = false)
    {
        Hit(replay, 0);
        await At(replay, 0, feed);
        Hit(replay, 10);
        LegacyLossPrediction(replay);
        await At(replay, 10, feed);
    }

    private static string? ExitCallOutcome(ReplayEngine replay)
        => replay.Trust.Ledger.Outcomes().SingleOrDefault(o => o.Prediction.RuleId == "fight.leave")?.Outcome;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstHitAndJumpInOneLogReadKeepTheSourceFight(bool esiFirst)
    {
        using var replay = Create();
        var log = Path.Combine(replay.GameLogs, $"20261129_200000_{Pilot}.txt");
        File.WriteAllText(log, "Gamelog" + Environment.NewLine);
        await replay.GameLog.StepAsync(true, default);
        replay.Time.SetUtcNow(T0.AddSeconds(5));
        if (esiFirst) replay.Pilot.MoveTo(ReplayEngine.Kedama, 5);
        File.AppendAllLines(log,
        [
            "[ 2026.11.29 20:00:01 ] (combat) 250 from Hostile Pilot[RDLN](Sabre) - Hits",
            "[ 2026.11.29 20:00:03 ] (None) Jumping from Tama to Kedama",
            "[ 2026.11.29 20:00:04 ] (combat) 350 from Second Pilot[RDLN](Sabre) - Hits"
        ]);
        await replay.GameLog.StepAsync(true, default);
        await At(replay, 5);

        var source = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal((ReplayEngine.Tama, "Tama", 250L, T0.AddSeconds(3), "jumped out"),
            (source.Encounter!.SystemId, source.System, source.DamageIn, source.LeftAt!.Value, source.Ending));
        Assert.Contains(source.Calls, call => call.Rule == "fight.under_fire");
        Assert.Contains(source.Evidence!.Markers, m => m.Kind == FightMarker.Exit && m.At == T0.AddSeconds(3));

        await At(replay, 59);
        var destination = replay.Trust.Debriefs.All().Single(d => d.Encounter!.SystemId == ReplayEngine.Kedama);
        Assert.Equal(350, destination.DamageIn);
        Assert.DoesNotContain(destination.Evidence!.Markers, m => m.Kind == FightMarker.Exit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoggedDockingSeparatesFightsAcrossAQuickSameSystemUndock(bool inOneRead)
    {
        using var replay = Create();
        var log = Path.Combine(replay.GameLogs, $"20261129_200000_{Pilot}.txt");
        File.WriteAllText(log, "Gamelog" + Environment.NewLine);
        await replay.GameLog.StepAsync(true, default);

        async Task ReadAt(int second, params string[] lines)
        {
            replay.Time.SetUtcNow(T0.AddSeconds(second));
            File.AppendAllLines(log, lines);
            await replay.GameLog.StepAsync(true, default);
            await At(replay, second);
        }

        const string first = "[ 2026.11.29 20:00:01 ] (combat) 250 from Hostile Pilot[RDLN](Sabre) - Hits";
        const string dock = "[ 2026.11.29 20:00:05 ] (notify) Docked at Tama Station";
        const string undock = "[ 2026.11.29 20:00:08 ] (notify) Undocking from Tama Station to Tama solar system.";
        const string second = "[ 2026.11.29 20:00:10 ] (combat) 350 from Second Pilot[RDLN](Sabre) - Hits";
        if (inOneRead)
            await ReadAt(11, first, dock, undock, second);
        else
        {
            await ReadAt(2, first);
            await ReadAt(6, dock);
            await ReadAt(11, undock, second);
        }

        var before = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal(("Tama", 250L, "docked", T0.AddSeconds(5)), (before.System, before.DamageIn, before.Ending, before.LeftAt));
        Assert.Contains(before.Evidence!.Markers, marker => marker.Kind == FightMarker.Exit && marker.At == T0.AddSeconds(5));

        await At(replay, 65);
        var after = replay.Trust.Debriefs.All().Single(d => d.Start == T0.AddSeconds(10));
        Assert.Equal(("Tama", 350L, "combat ended"), (after.System, after.DamageIn, after.Ending));
        Assert.DoesNotContain(after.Evidence!.Markers, marker => marker.Kind == FightMarker.Exit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PositionPollWaitsForAnOwnLogExit(bool logArrives)
    {
        using var replay = Create();
        var followed = replay.Pilot.Now.Who!;
        replay.Pilot.SetWho(new StoredCharacter(Pilot + 1, "Other Pilot", "", [], DateTimeOffset.UtcNow));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.MoveTo(ReplayEngine.Kedama, 5, T0.AddSeconds(11), ReplayEngine.Tama);
        replay.Pilot.SetWho(followed);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        await StartFight(replay);

        replay.Time.SetUtcNow(T0.AddSeconds(12));
        replay.Pilot.MoveTo(ReplayEngine.Kedama, 5);
        await At(replay, 12);
        Assert.Empty(replay.Trust.Debriefs.All());

        if (logArrives)
        {
            replay.Time.SetUtcNow(T0.AddSeconds(17));
            replay.Pilot.MoveTo(ReplayEngine.Kedama, 5, T0.AddSeconds(11), ReplayEngine.Tama);
        }
        await At(replay, 30);
        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal(logArrives ? "jumped out" : "exit unconfirmed", debrief.Ending);
        Assert.Equal(logArrives ? T0.AddSeconds(11) : (DateTime?)null, debrief.LeftAt);
        Assert.Equal(logArrives, debrief.Evidence!.Markers.Any(m => m.Kind == FightMarker.Exit));
    }

    [Fact]
    public async Task TurningOffTheFeedDoesNotAddAMarkerToCombatEvidence()
    {
        using var replay = Create(feed: true);
        await StartFight(replay, feed: true);
        replay.Feed.BackingOff = true;
        await At(replay, 12, feed: true);
        replay.Get<SettingsStore>().Update(c => c.Killfeed = false);
        await At(replay, 15, feed: true);
        Hit(replay, 20);
        await At(replay, 75);

        var evidence = Assert.Single(replay.Trust.Debriefs.All()).Evidence!;
        Assert.Equal([FightMarker.Contact], evidence.Markers.Select(marker => marker.Kind));
    }

    [Fact]
    public async Task ReviewUsesLogSecondsAndIncludesAttemptsSuppressedByAlertCooldown()
    {
        using var replay = Create();
        string Line(int second, string text) => $"[ {T0.AddSeconds(second):yyyy.MM.dd HH:mm:ss} ] (combat) {text}";
        replay.Time.SetUtcNow(T0.AddSeconds(6));
        replay.GameLog.HandleCombat(Line(0, "100 from Hostile Pilot[RDLN](Sabre) - Hits"));
        replay.GameLog.HandleCombat(Line(0, "65 from Hostile Pilot[RDLN](Sabre) - Hits"));
        replay.GameLog.HandleCombat(Line(4, "50 to Hostile Pilot[RDLN](Sabre) - Hits"));
        replay.GameLog.HandleCombat(Line(4, "Warp scramble attempt from Hostile Pilot[RDLN](Sabre) to you!"));
        replay.GameLog.HandleCombat(Line(6, "Warp scramble attempt from Hostile Pilot[RDLN](Sabre) to you!"));
        await At(replay, 6);
        replay.Pilot.MoveTo(ReplayEngine.Kedama, 5, T0.AddSeconds(12));
        await At(replay, 13);

        var review = replay.Trust.LatestReview(Pilot)!;
        var evidence = review.Evidence!;
        Assert.Equal([new(T0, 165, 0), new(T0.AddSeconds(4), 0, 50)], evidence.Damage);
        Assert.Equal([new(T0, "contact"), new(T0.AddSeconds(4), "tackle"), new(T0.AddSeconds(6), "tackle"),
            new(T0.AddSeconds(12), "exit")], evidence.Markers);
        Assert.Equal((165L, 50L), (review.DamageTaken, review.DamageDealt));
        Assert.Single(replay.Alerts.All.Where(a => a.RuleId == "fight.tackle"));
        Assert.Null(review.Estimate?.TimeToHull);
    }

    [Fact]
    public async Task ReviewShowsObservedLogGapAndOmitsTotalsAndTankEstimates()
    {
        using var replay = Create();
        await StartFight(replay);
        replay.Time.SetUtcNow(T0.AddSeconds(12));
        await replay.GameLog.StepAsync(clientRunning: false, CancellationToken.None);
        replay.Time.SetUtcNow(T0.AddSeconds(18));
        await replay.GameLog.StepAsync(clientRunning: true, CancellationToken.None);
        Hit(replay, 19);
        await At(replay, 19);
        await At(replay, 74);

        var review = replay.Trust.LatestReview(Pilot)!;
        Assert.Equal(3, review.Evidence!.Damage.Count);
        Assert.Equal(new(T0.AddSeconds(12), "log-gap", T0.AddSeconds(18)),
            Assert.Single(review.Evidence.Markers, m => m.Kind == "log-gap"));
        Assert.Null(review.DamageTaken);
        Assert.Null(review.DamageDealt);
        Assert.Null(review.Estimate);
        var summary = ShareReport.Fight(review).Text();
        Assert.Contains("20:00 · Log gap", summary);
        Assert.DoesNotContain("Logged damage:", summary);
    }

    [Fact]
    public async Task CombatLogRewriteAndDisappearanceMarkGapsWithoutReplayingDamage()
    {
        using var replay = Create();
        var path = Path.Combine(replay.GameLogs, $"20261129_200000_{Pilot}.txt");
        File.WriteAllText(path, "Gamelog\r\n");
        async Task Poll(int second)
        {
            replay.Time.SetUtcNow(T0.AddSeconds(second));
            await replay.GameLog.StepAsync(clientRunning: true, CancellationToken.None);
            await At(replay, second);
        }

        await Poll(0);
        const string hit = "[ 2026.11.29 20:00:01 ] (combat) 250 from Hostile Pilot[RDLN](Sabre) - Hits\r\n";
        File.AppendAllText(path, hit);
        await Poll(2);
        await Poll(3); // a quiet log is still available
        File.WriteAllText(path, hit);
        await Poll(5);
        await Poll(6);
        File.Delete(path);
        await Poll(10);
        await Poll(35);
        await Poll(56);

        var review = replay.Trust.LatestReview(Pilot)!;
        Assert.Equal(new(T0.AddSeconds(1), 250, 0), Assert.Single(review.Evidence!.Damage));
        Assert.Equal([new(T0.AddSeconds(5), "log-gap", T0.AddSeconds(6)), new(T0.AddSeconds(10), "log-gap", T0.AddSeconds(56))],
            review.Evidence.Markers.Where(m => m.Kind == "log-gap"));
        Assert.Null(review.DamageTaken);
    }

    [Fact]
    public async Task LossOnTheFinalPollSettlesBeforeSurvivalCanBeScored()
    {
        using var replay = Create();
        await StartFight(replay);
        await At(replay, 65);
        await At(replay, 110);
        await At(replay, 245);
        await At(replay, 380);

        Assert.Equal(3, replay.PilotKillmails.Calls);
        Assert.Null(ExitCallOutcome(replay));
        replay.PilotKillmails.Add(Loss(1, T0.AddSeconds(11)));

        await At(replay, 395);
        Assert.Equal(4, replay.PilotKillmails.Calls);
        Assert.Equal(PredictionOutcome.Right, ExitCallOutcome(replay));
        Assert.True(Assert.Single(replay.Trust.Debriefs.All()).Lost);
    }

    [Fact]
    public async Task FailedFinalPollLeavesSurvivalUnresolved()
    {
        using var replay = Create();
        await StartFight(replay);
        await At(replay, 65);
        await At(replay, 110);
        await At(replay, 245);
        replay.PilotKillmails.FailOnCall = 4;
        await At(replay, 395);

        Assert.Equal(4, replay.PilotKillmails.Calls);
        Assert.Equal(PredictionOutcome.Unresolved, ExitCallOutcome(replay));
    }

    [Theory]
    [InlineData(false, PredictionOutcome.Wrong)]
    [InlineData(true, PredictionOutcome.Unresolved)]
    public async Task SurvivalNeedsContinuousFeedCoverage(bool skip, string outcome)
    {
        using var replay = Create(esi: false, feed: true);
        await StartFight(replay, feed: true);
        await At(replay, 40, feed: true);
        await At(replay, 55, feed: true);
        if (skip) replay.Feed.Publish(new LiveKill { KillmailId = 1 });
        else replay.Feed.BackingOff = true;
        await At(replay, 60, feed: true);
        Assert.Equal(skip ? "Catching up" : "Retrying", replay.Killfeed.Diagnostics().R2z2.State);
        await At(replay, 65);
        replay.Feed.BackingOff = false;
        for (var second = 120; second < 395; second += 30) await At(replay, second, feed: true);
        await At(replay, 395, feed: true);

        Assert.Equal(0, replay.PilotKillmails.Calls);
        Assert.Equal(outcome, ExitCallOutcome(replay));
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 0)]
    public async Task OnlyAnObservedExitWithoutAnEncounterLossContributesAReaction(bool exit, bool delayedLoss, int expected)
    {
        using var replay = Create();
        await StartFight(replay);
        if (exit)
        {
            replay.Pilot.MoveTo(ReplayEngine.Kedama, 5, T0.AddSeconds(20), ReplayEngine.Tama);
            await At(replay, 20);
        }
        else
            await At(replay, 65);
        await At(replay, 100);
        await At(replay, 235);

        var folder = Path.GetDirectoryName(replay.Trust.Debriefs.FilePath!);
        Assert.Empty(TrustState.Load(folder).Reactions);
        if (delayedLoss) replay.PilotKillmails.Add(Loss(2, T0.AddSeconds(15)));
        await At(replay, 385);

        var state = TrustState.Load(folder);
        Assert.Equal(expected, state.Reactions.Count);
        if (expected > 0) Assert.Equal(10, Assert.Single(state.Reactions).Seconds);
        if (delayedLoss) Assert.Equal(PredictionOutcome.Right, ExitCallOutcome(replay));
    }

    [Fact]
    public async Task BatchedRoundTripRecordsTheFirstJumpOutOfTheFight()
    {
        using var replay = Create();
        await StartFight(replay);
        replay.Pilot.MoveTo(ReplayEngine.Kedama, 5, T0.AddSeconds(20));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5, T0.AddSeconds(25));
        await At(replay, 30);

        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal("jumped out", debrief.Ending);
        Assert.Equal(T0.AddSeconds(20), debrief.LeftAt);
    }

    [Fact]
    public async Task ANewFightInTheSameSystemDoesNotSettleAnEarlierExitCall()
    {
        using var replay = Create();
        await StartFight(replay);
        await At(replay, 65);

        Hit(replay, 70);
        replay.PilotKillmails.Add(Loss(10, T0.AddSeconds(70)));
        await At(replay, 70);
        Assert.Null(ExitCallOutcome(replay));
        Assert.False(Assert.Single(replay.Trust.Debriefs.All()).Lost);

        replay.PilotKillmails.Add(Loss(11, T0.AddSeconds(11)));
        await At(replay, 110);
        Assert.Equal(PredictionOutcome.Right, ExitCallOutcome(replay));
        Assert.Equal("11", Assert.Single(replay.Trust.Debriefs.All()).AutopsyId);
    }

    [Fact]
    public async Task McpFightSummaryPagesTheFullDamageRecording()
    {
        using var replay = Create();
        await StartFight(replay);
        await At(replay, 65);
        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        var damage = Enumerable.Range(0, 600).Select(i => new FightDamage(T0.AddSeconds(i), i + 1, i + 2)).ToArray();
        replay.Trust.Debriefs.Put(debrief with { Evidence = new FightEvidence(T0, damage[^1].At, damage, []) });
        var view = replay.Get<IBoardComputerView>();

        using var summary = JsonDocument.Parse(await ComputerTools.Computer(view, "fight", id: debrief.Id));
        var root = summary.RootElement;
        Assert.Equal(debrief.Id, root.GetProperty("Id").GetString());
        Assert.Equal(damage.Length, root.GetProperty("detail_fields").GetProperty("/Evidence/Damage").GetInt32());
        Assert.False(root.GetProperty("Evidence").TryGetProperty("Damage", out _));

        var reconstructed = new List<FightDamage>();
        string? cursor = null;
        do
        {
            var result = await ComputerTools.Computer(view, "fight", id: debrief.Id, detail: "/Evidence/Damage", limit: 100, cursor: cursor);
            Assert.True(ToolOutput.ByteCount(result) <= ToolOutput.ByteBudget);
            using var page = JsonDocument.Parse(result);
            reconstructed.AddRange(page.RootElement.GetProperty("data").Deserialize<FightDamage[]>()!);
            cursor = page.RootElement.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);
        Assert.Equal(damage, reconstructed);
        Assert.Equal(damage.Length, replay.Trust.Review(debrief.Id)!.Evidence!.Damage.Count);
    }

    [Fact]
    public async Task FirstPollImportsAnOldLossSilentlyAndReconcilesACurrentLossBeforeDebrief()
    {
        using var replay = Create();
        Hit(replay, 0);
        LegacyLossPrediction(replay);
        replay.PilotKillmails.Add(Loss(3, T0.AddDays(-7)));
        replay.PilotKillmails.Add(Loss(4, T0));
        await At(replay, 0);

        Assert.Empty(replay.Trust.Debriefs.All());
        Assert.Equal(PredictionOutcome.Right, ExitCallOutcome(replay));
        Assert.Equal(["3", "4"], replay.Trust.Autopsies.All().Select(a => a.Id));
        var alert = Assert.Single(replay.Alerts.All.Where(a => a.RuleId == "autopsy.loss"));
        Assert.EndsWith("/4/", alert.Url);
        Assert.Equal("loss-4", TrustFeature.ReviewId(alert));
        var killmailOnly = replay.Trust.Review("loss-3");
        Assert.NotNull(killmailOnly);
        Assert.True(killmailOnly.KillmailOnly);
        Assert.Null(killmailOnly.DamageTaken);
        Assert.Null(killmailOnly.Estimate);
        Assert.Single(killmailOnly.Timeline);
        Assert.Null(replay.Trust.LatestReview(Pilot + 1));

        var unlinked = replay.Trust.Review("loss-4")!;
        var redacted = replay.Trust.CreateFightShare(unlinked, FightShareFields.None);
        var view = new LocalBoardComputerView(replay.Get<BoardComputer>());
        var lookup = JsonSerializer.SerializeToElement(await view.TrustAsync($"fight_share:{redacted:D}", 1, default));
        var tool = await ComputerTools.Computer(view, "fight_share", id: redacted.ToString());
        using var shared = JsonDocument.Parse(tool);
        Assert.Equal(lookup.GetProperty("evidence").GetString(), shared.RootElement.GetProperty("data").GetString());
        Assert.Equal(lookup.GetProperty("evidence_at").GetDateTime(),
            shared.RootElement.GetProperty("summary").GetProperty("evidence_at").GetDateTime());
        Assert.True(shared.RootElement.GetProperty("untrusted").GetBoolean());
        Assert.DoesNotContain("Demo Pilot", tool);
        Assert.DoesNotContain("Slasher", tool);
        Assert.DoesNotContain("loss-4", tool);
        Assert.Contains("Use /evidence", await ComputerTools.Computer(view, "fight_share", id: redacted.ToString(), detail: "/Pilot"));
        var draft = new BoardResultDraft(AssistantBoard.FightDebrief, 0, redacted.ToString(), "Review the approach.",
            [redacted.ToString()], unlinked.At, "loss-review");
        var saved = await view.BoardSaveAsync(draft, "Codex", default);

        await At(replay, 55);
        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal(PredictionOutcome.Right, debrief.Calls.Single(c => c.Rule == "fight.leave").Outcome);
        Assert.True(debrief.Lost);
        Assert.Equal(debrief.Id, replay.Trust.Autopsies.Find("4")?.DebriefId);
        var review = replay.Trust.LatestReview(Pilot);
        Assert.NotNull(review);
        Assert.Equal(debrief.Id, review.Id);
        Assert.Equal(review.Id, replay.Trust.Review("loss-4")?.Id);
        Assert.Equal("4", replay.Trust.Review(debrief.Id)?.KillmailId);
        Assert.False(review.KillmailOnly);
        Assert.Contains(review.Timeline, e => e.Outcome == PredictionOutcome.Right);
        var board = replay.Get<AssistantBoard>();
        Assert.Equal(saved, Assert.Single(board.FightResults(review)).Result.Id);
        Assert.Equal(saved, await view.BoardSaveAsync(draft, "Codex", default));
        Assert.Equal("loss-4", Assert.Single(board.FightResults(review)).Result.Draft.ObjectRef);
        var share = replay.Trust.CreateFightShare(review, FightShareFields.Pilot);
        var prompt = AssistantQuestions.Fight(share).Text(ShareReport.Fight(review), pilot: true);
        Assert.Contains("Demo Pilot", prompt);
        Assert.DoesNotContain(debrief.Id, prompt);
        Assert.DoesNotContain("Killmail ID", prompt);
        Assert.DoesNotContain("last 2 hours", prompt);
    }
}
