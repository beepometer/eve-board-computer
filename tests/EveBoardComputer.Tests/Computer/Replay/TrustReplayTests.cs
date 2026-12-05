using System.Net;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EveBoardComputer.Tests.Computer.Replay;

/// <summary>
/// Phase E end to end: the evening near Tama replayed through the engine, and what the trust
/// feature makes of it: the claims scored in the ledger, the fight's debrief.
/// </summary>
public sealed class TrustReplayTests(ITestOutputHelper output)
{
    private static readonly DateTime Start = new(2026, 11, 28, 20, 58, 0, DateTimeKind.Utc);
    private static DateTime At(int h, int m, int s) => new(2026, 11, 28, h, m, s, DateTimeKind.Utc);

    internal static ReplayEngine Evening()
    {
        var config = new ComputerConfig { Radius = 5, IntelChannels = ["intel"], SystemReports = false, Watchers = false, Voice = true, Killfeed = true };
        var replay = new ReplayEngine(Start, config);
        replay.Pilot.MoveTo(ReplayEngine.Tama, config.Radius);
        replay.Pilot.SetOnline(true);
        replay.Pilot.SetWho(new EveBoardComputer.Auth.StoredCharacter(90000001, "Demo Pilot", "", ["esi-killmails.read_killmails.v1"], DateTimeOffset.UtcNow));
        replay.GameLog.Fight.Ship = new FightState.ShipProfile("Rifter", 450, 400, 500, 0, 0, 4.5);
        replay.Killmails("killfeed.json");
        replay.ChatLogFile("chatlog-intel.txt", "Tama_Intel_20261128_204520_90000001.txt");
        replay.ChatLogFile("chatlog-corp.txt", "Corp_20261128_204520_90000001.txt");
        replay.GameLogFile("gamelog.txt", "20261128_204512_90000001.txt");
        return replay;
    }

    [Fact]
    public async Task Evening_ScoresTheClaims()
    {
        using var replay = Evening();
        await replay.RunAsync(until: At(21, 40, 0));
        var outcomes = replay.Trust.Ledger.Outcomes();
        foreach (var o in outcomes)
            output.WriteLine($"{o.Prediction.At:HH:mm:ss} {o.Prediction.RuleId} {o.Prediction.Band} → {o.Outcome} at {o.ResolvedAt:HH:mm:ss}: {o.Evidence}");

        string Of(string rule, int nth = 0) => outcomes.Where(o => o.Prediction.RuleId == rule).ElementAt(nth).Outcome;
        // The camp: the Rifter killed on the same gate three minutes later
        Assert.Equal(PredictionOutcome.Right, Of("threat.camp"));
        // "Tama +4": the killfeed had the gate kill five seconds before the scout's report
        Assert.Equal(PredictionOutcome.Right, Of("intel.report"));
        // The feed cannot verify a clear.
        Assert.Equal(PredictionOutcome.Unresolved, Of("intel.clear"));
        // Tank estimates have no verifiable HP outcome in the logs.
        Assert.DoesNotContain(outcomes, o => o.Prediction.RuleId.StartsWith("fight."));
        Assert.DoesNotContain(replay.Trust.Ledger.Pending(), p => p.RuleId.StartsWith("fight."));
        // The ambiguous "sabre left tama, now kedama" remains raw intel.
        Assert.Single(outcomes, o => o.Prediction.RuleId == "intel.report");
        // The Atron gang is still being watched through the delivery grace.
        Assert.Contains(replay.Trust.Ledger.Pending(), p => p.RuleId == "threat.gang");
        Assert.Equal("Your ESI killmails", replay.Trust.LossSource);
    }

    [Fact]
    public async Task Evening_DebriefsTheSabreFight()
    {
        using var replay = Evening();
        await replay.RunAsync(until: At(21, 30, 0));
        var d = Assert.Single(replay.Trust.Debriefs.All());
        output.WriteLine(DebriefBuilder.Text(d));
        foreach (var c in d.Calls) output.WriteLine($"  {c.At:HH:mm:ss} {c.Rule} \"{c.Said}\" → {c.Outcome}: {c.Why}");

        Assert.Equal((At(21, 6, 31), At(21, 6, 40), "Rifter", "Nourvukaiken"), (d.Start, d.End, d.Ship, d.System));
        // Damage both ways from combat log entries in the fight
        Assert.Equal((1166L, 275L), (d.DamageIn, d.DamageOut));
        // 1,166 into 450 shield and 400 armor: the hull at about 37% (no repairer fitted)
        Assert.Equal("hull about 37%", d.ClosestCall);
        Assert.Equal(("combat ended", false), (d.Ending, d.Left));
        Assert.Equal(["fight.under_fire", "fight.hull_soon", "fight.tackle"], d.Calls.Select(c => c.Rule));
        Assert.Equal("estimate", d.Calls.Single(c => c.Rule == "fight.hull_soon").Outcome);
        Assert.Equal("fact", d.Calls.Single(c => c.Rule == "fight.tackle").Outcome);

        // The completed review is stored in the data folder.
        Assert.True(File.Exists(replay.Trust.Debriefs.FilePath));
        Assert.Contains("\"outcome\":\"estimate\"", File.ReadAllText(replay.Trust.Debriefs.FilePath!));
        var alert = replay.Alerts.All.Single(a => a.RuleId == "debrief.fight");
        Assert.Null(alert.Speech);
        Assert.False(alert.Spoken);
        Assert.DoesNotContain(replay.Alerts.All, a => a.RuleId == "instructor.why");
        Assert.DoesNotContain(EventRule.Kinds, k => k.Kind == "instructor");
        Assert.DoesNotContain("\"instructor\"", System.Text.Json.JsonSerializer.Serialize(replay.Trust.Snapshot("trust")));
        var state = Path.Combine(Path.GetDirectoryName(replay.Trust.Debriefs.FilePath!)!, TrustState.FileName);
        Assert.False(File.Exists(state));
    }

    [Fact]
    public async Task Evening_WhenTheRifterDies_TheAutopsyExplainsIt()
    {
        using var replay = Evening();
        // The loss reaches ESI's killmails after the fight.
        replay.At(At(21, 6, 50), () =>
        {
            replay.PilotKillmails.Add(new EveBoardComputer.Models.Killmail
            {
                KillmailId = 131009999, KillmailTime = At(21, 6, 41), SolarSystemId = ReplayEngine.Nourvukaiken,
                Victim = new EveBoardComputer.Models.KillmailVictim { CharacterId = 90000001, ShipTypeId = 587 },
                Attackers = [new EveBoardComputer.Models.KillmailAttacker { CharacterId = 2120000009, CorporationId = 98000123, ShipTypeId = 22456 }]
            });
        });
        await replay.RunAsync(until: At(21, 30, 0));

        var a = Assert.Single(replay.Trust.Autopsies.All());
        foreach (var e in a.Timeline) output.WriteLine($"{e.At:HH:mm:ss} {e.Text}");
        output.WriteLine(string.Join(" ", a.Verdict) + " " + a.Counterfactual);
        Assert.Equal(("131009999", "Rifter", "Nourvukaiken", "1 attacker (Sabre)"), (a.Id, a.Ship, a.System, a.Attackers));
        Assert.Equal("Lost 10 s into the fight to 1 attacker (Sabre).", a.Verdict[0]);
        Assert.Equal("“Under fire · Hull gone in 19 s” came 9 s before the loss.", a.Verdict[1]);
        // The tackle attempt was still recent when the warning went out.
        Assert.StartsWith("Estimate: At “Under fire · Hull gone in 19 s” a tackle attempt from Hostile Pilot was still recent.", a.Counterfactual);
        Assert.Null(a.PointOfNoReturn);
        Assert.Contains(a.Timeline, e => e.Text == "Tackle attempt · Hostile Pilot");
        Assert.Contains(a.Timeline, e => e.Text == "Call: Under fire · Hull gone in 19 s");
        Assert.Contains(a.Timeline, e => e.Text.StartsWith("Intel: "));  // the journal before the fight
        Assert.Equal("Rifter destroyed", a.Timeline[^1].Text);
        Assert.True(File.Exists(replay.Trust.Autopsies.FilePath));

        // The loss updates the fight outcome independently of the hull estimate.
        var d = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal((true, "131009999"), (d.Lost, d.AutopsyId));
        Assert.Equal("estimate", d.Calls.Single(c => c.Rule == "fight.hull_soon").Outcome);
        Assert.Contains(replay.Alerts.All, x => x.RuleId == "autopsy.loss" && x.Url == "https://zkillboard.com/kill/131009999/");
        Assert.Equal("Your ESI killmails", replay.Trust.LossSource);
    }

    [Fact]
    public async Task TackleExpiryDoesNotChangeTheRecordedLastEvent()
    {
        var config = new ComputerConfig { SystemReports = false, Watchers = false };
        using var replay = new ReplayEngine(Start, config);
        replay.Pilot.MoveTo(ReplayEngine.Tama, config.Radius);
        replay.Pilot.SetWho(new EveBoardComputer.Auth.StoredCharacter(90000001, "Demo Pilot", "", ["esi-killmails.read_killmails.v1"], DateTimeOffset.UtcNow));
        replay.Pilot.SetOnline(true);
        var last = Start.AddSeconds(10);
        void Advance(DateTime at) => replay.Time.SetUtcNow(new DateTimeOffset(at));
        var stop = CancellationToken.None;
        replay.GameLog.HandleCombat("[ 2026.11.28 20:58:00 ] (combat) 100 from Hostile Pilot[RDLN](Sabre) - Hits");
        await replay.Trust.StepAsync(stop);
        Advance(last);
        replay.GameLog.HandleCombat("[ 2026.11.28 20:58:10 ] (combat) Warp scramble attempt from Hostile Pilot[RDLN](Sabre) to you!");
        replay.GameLog.HandleCombat("[ 2026.11.28 20:58:10 ] (combat) 100 from Hostile Pilot[RDLN](Sabre) - Hits");
        replay.Get<AlertBus>().Raise(2, "combat", "Tank fading.", facts: new AlertFacts("fight.tank_fading_tackled"));
        await replay.Trust.StepAsync(stop);
        Advance(last.AddSeconds(25));
        await replay.Trust.StepAsync(stop);

        replay.PilotKillmails.Add(new EveBoardComputer.Models.Killmail
        {
            KillmailId = 99001, KillmailTime = last, SolarSystemId = ReplayEngine.Tama,
            Victim = new EveBoardComputer.Models.KillmailVictim { CharacterId = 90000001, ShipTypeId = 587 }
        });
        Advance(last.AddSeconds(56));
        await replay.Trust.StepAsync(stop);
        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Contains("Tank fading after a tackle attempt from Hostile Pilot.", debrief.Change);
        Advance(last.AddMinutes(2));
        await replay.Trust.StepAsync(stop);
        var autopsy = Assert.Single(replay.Trust.Autopsies.All());
        Assert.Contains(autopsy.Timeline, e => e.At == last && e.Text == "Tackle attempt · Hostile Pilot");
        Assert.Equal(last, autopsy.PointOfNoReturn);
    }

    [Fact]
    public async Task DelayedHitExtendsTheSameFightBeforeDebrief()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.SetWho(new StoredCharacter(90000001, "Demo Pilot", "", [], Start));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.GameLog.HandleCombat("[ 2026.11.28 20:58:00 ] (combat) 100 from Hostile Pilot[RDLN](Sabre) - Hits");
        await replay.Trust.StepAsync(default);

        replay.Time.SetUtcNow(Start.AddSeconds(45));
        await replay.Trust.StepAsync(default);
        Assert.Empty(replay.Trust.Debriefs.All());

        var recording = replay.GameLog.Fight.Recording;
        replay.Time.SetUtcNow(Start.AddSeconds(46));
        replay.GameLog.HandleCombat("[ 2026.11.28 20:58:43 ] (combat) 50 from Hostile Pilot[RDLN](Sabre) - Hits");
        Assert.Same(recording, replay.GameLog.Fight.Recording);
        await replay.Trust.StepAsync(default);
        replay.Time.SetUtcNow(Start.AddSeconds(98));
        await replay.Trust.StepAsync(default);

        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal((Start, Start.AddSeconds(43), (long?)150), (debrief.Start, debrief.End, debrief.DamageIn));
    }

    [Theory]
    [InlineData("Tama +3", "intel.report", PredictionOutcome.Right)]
    [InlineData("Tama clear", "intel.clear", PredictionOutcome.Wrong)]
    public void NpcOnlyPublicKillDoesNotSettleIntel(string message, string rule, string outcome)
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var ledger = replay.Trust.Ledger;
        replay.Chat.HandleIntel("Tama Intel", $"[ 2026.11.28 20:58:00 ] Scout > {message}");
        Assert.Contains(ledger.Pending(), p => p.RuleId == rule);

        replay.Time.Advance(TimeSpan.FromSeconds(10));
        PublicKill(replay, 1, ReplayEngine.Tama, new ZkillAttacker { CorporationId = 1000125 });
        Assert.Empty(ledger.Outcomes());
        Assert.Contains(ledger.Pending(), p => p.RuleId == rule);

        PublicKill(replay, 2, ReplayEngine.Tama, new ZkillAttacker { CharacterId = 2120000009 });
        Assert.Contains(ledger.Outcomes(), o => o.Prediction.RuleId == rule && o.Outcome == outcome);
    }

    [Fact]
    public void GangDistanceUsesThePilotWhoReceivedTheWarning()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        var first = new StoredCharacter(90000001, "First Pilot", "", [], Start);
        var second = new StoredCharacter(90000002, "Second Pilot", "", [], Start);
        replay.Pilot.SetRoster([first, second], first);
        replay.Pilot.MoveTo(ReplayEngine.Tama, () => 5, characterId: first.CharacterId);
        replay.Pilot.MoveTo(ReplayEngine.Jita, () => 5, characterId: second.CharacterId);
        var ledger = replay.Trust.Ledger;
        const long attacker = 2120000009;
        replay.Get<AlertBus>().Raise(2, "killfeed", "Gang closing", facts: new AlertFacts("threat.gang",
            Payload: new { closing = true, attacker_ids = new[] { attacker } }));
        Assert.Equal(first.CharacterId, Assert.Single(ledger.Pending()).CharacterId);

        replay.Time.Advance(TimeSpan.FromSeconds(10));
        replay.Pilot.SetRoster([first, second], second);
        PublicKill(replay, 1, ReplayEngine.Jita, new ZkillAttacker { CharacterId = attacker });
        Assert.Empty(ledger.Outcomes());
        Assert.Single(ledger.Pending());

        replay.Pilot.SetRoster([first, second], first);
        PublicKill(replay, 2, ReplayEngine.Kedama, new ZkillAttacker { CharacterId = attacker });
        Assert.Equal(PredictionOutcome.Right, Assert.Single(ledger.Outcomes()).Outcome);
    }

    private static void PublicKill(ReplayEngine replay, long id, long system, ZkillAttacker attacker)
        => replay.Killfeed.ProcessKill(new LiveKill
        {
            KillmailId = id,
            Esi = new LiveKillEsi { KillmailTime = replay.Time.GetUtcNow().UtcDateTime, SolarSystemId = system, Attackers = [attacker] }
        }, notify: false);

    [Fact]
    public async Task FailedKillmailDetailKeepsSuccessfulLossAndRetries()
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        using var client = esi;
        using var replay = new ReplayEngine(Start, new ComputerConfig(), esi,
            configure: b => b.Services.AddSingleton<IPilotKillmails, EsiPilotKillmails>());
        var pilot = new StoredCharacter(90000001, "Demo Pilot", "refresh", ["esi-killmails.read_killmails.v1"], Start);
        replay.Get<TokenStore>().Upsert(pilot);
        replay.Get<EveSsoService>().SeedAccessToken(pilot.CharacterId, "test-pilot", TimeSpan.FromHours(1));
        replay.Pilot.SetWho(pilot);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        const string hash = "0123456789abcdef0123456789abcdef01234567";
        var refs = new[] { new { killmail_id = 111, killmail_hash = hash }, new { killmail_id = 222, killmail_hash = hash } };
        handler.QueueJsonResponse(refs)
            .QueueJsonResponse(new { killmail_id = 111, killmail_time = Start, solar_system_id = ReplayEngine.Tama,
                victim = new { character_id = pilot.CharacterId, ship_type_id = 587 } })
            .QueueResponse(HttpStatusCode.BadGateway);

        replay.GameLog.HandleCombat("[ 2026.11.28 20:58:00 ] (combat) 100 from Hostile Pilot[RDLN](Sabre) - Hits");
        await replay.Trust.StepAsync(default);
        Assert.Equal("111", Assert.Single(replay.Trust.Autopsies.All()).Id);
        Assert.Equal("ESI killmail check incomplete", replay.Trust.LossSource);

        replay.Time.SetUtcNow(Start.AddSeconds(55));
        await replay.Trust.StepAsync(default);
        replay.Time.Advance(TimeSpan.FromSeconds(45));
        handler.QueueJsonResponse(refs)
            .QueueJsonResponse(new { killmail_id = 222, killmail_time = Start, solar_system_id = ReplayEngine.Tama });
        await replay.Trust.StepAsync(default);
        var paths = handler.Requests.Select(r => r.RequestUri!.AbsolutePath).ToList();
        Assert.Single(paths, path => path.Contains("/killmails/111/"));
        Assert.Equal(2, paths.Count(path => path.Contains("/killmails/222/")));
        Assert.Equal("Your ESI killmails", replay.Trust.LossSource);
    }

    [Fact]
    public async Task RestartDuringLossChecksReconcilesOrphanedCalls()
    {
        using var replay = Evening();
        await replay.RunAsync(until: At(21, 10, 0));
        var original = Assert.Single(replay.Trust.Debriefs.All());
        var legacy = new DebriefCall(original.Start, "fight.leave", "Hull approaching (estimate).", "pending", null, "missing");
        replay.Trust.Debriefs.Put(original with { Calls = [.. original.Calls, legacy] });

        var restarted = new TrustFeature(replay.Get<AlertBus>(), replay.GameLog, replay.Killfeed, replay.Pilot,
            replay.Get<SettingsStore>(), replay.Get<ComputerOptions>(), replay.PilotKillmails, NullLogger<TrustFeature>.Instance, replay.Time);
        using var stop = new CancellationTokenSource();
        var run = restarted.RunAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        var debrief = Assert.Single(restarted.Debriefs.All());
        Assert.Equal(PredictionOutcome.Unresolved, debrief.Calls.Single(c => c.Rule == "fight.leave").Outcome);
        Assert.DoesNotContain(debrief.Calls, c => c.Outcome == "pending");
    }

    [Fact]
    public async Task McpDebriefReadLeavesTheHistoryFileUnchanged()
    {
        using var replay = Evening();
        await replay.RunAsync(until: At(21, 10, 0));
        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        var orphan = new DebriefCall(debrief.Start, "fight.leave", "Hull approaching (estimate).", "pending", null, "missing");
        replay.Trust.Debriefs.Put(debrief with { Calls = [orphan] });
        var path = replay.Trust.Debriefs.FilePath!;
        var before = File.ReadAllBytes(path);

        var response = await EveBoardComputer.Tools.ComputerTools.Computer(replay.Get<IBoardComputerView>(), action: "debrief");

        Assert.Contains("\"outcome\":\"pending\"", response);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Debrief_IsOnTheTrustSnapshot()
    {
        using var replay = Evening();
        await replay.RunAsync(until: At(21, 10, 0));
        var json = System.Text.Json.JsonSerializer.Serialize(replay.Trust.Snapshot("all"));
        Assert.Contains("\"duration\":\"9 s\"", json);
        Assert.Contains("\"outcome\":\"estimate\"", json);
        Assert.Contains("\"summary\":", json);
    }
}
