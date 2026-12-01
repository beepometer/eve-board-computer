using EveBoardComputer.Computer;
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
        Assert.Equal(["fight.player", "fight.hull_soon", "fight.tackle", "fight.tank_fading_tackled"], d.Calls.Select(c => c.Rule));
        Assert.Equal("estimate", d.Calls.Single(c => c.Rule == "fight.hull_soon").Outcome);
        Assert.Equal("fact", d.Calls.Single(c => c.Rule == "fight.tackle").Outcome);
        Assert.Equal("Tank fading after a tackle attempt from Hostile Pilot.", d.Change[0]);

        // Stored in the data folder, spoken briefly
        Assert.True(File.Exists(replay.Trust.Debriefs.FilePath));
        Assert.Contains("\"outcome\":\"estimate\"", File.ReadAllText(replay.Trust.Debriefs.FilePath!));
        var alert = replay.Alerts.All.Single(a => a.RuleId == "debrief.fight");
        Assert.Equal("Debrief. 9 seconds. Logged damage. Took 1,200, dealt 280.", alert.Speech);
        Assert.DoesNotContain(replay.Speech.All, s => s.Text == alert.Speech);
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
        Assert.Equal("“Hull 11 seconds.” came 9 s before the loss.", a.Verdict[1]);
        // The tackle attempt was still recent when the warning went out.
        Assert.StartsWith("Estimate: At “Hull 11 seconds.” a tackle attempt from Hostile Pilot was still recent.", a.Counterfactual);
        Assert.Null(a.PointOfNoReturn);
        Assert.Contains(a.Timeline, e => e.Text == "Tackle attempt · Hostile Pilot");
        Assert.Contains(a.Timeline, e => e.Text == "Call: Hull 11 seconds.");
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
        Advance(last.AddSeconds(46));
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
