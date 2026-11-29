using EveBoardComputer.Computer;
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
        var config = new ComputerConfig { Radius = 5, IntelChannels = ["intel"], SystemReports = false, Watchers = false };
        var replay = new ReplayEngine(Start, config);
        replay.Pilot.MoveTo(ReplayEngine.Tama, config.Radius);
        replay.Pilot.SetOnline(true);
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
        await replay.RunAsync(until: At(21, 30, 0));
        var outcomes = replay.Trust.Ledger.Outcomes();
        foreach (var o in outcomes)
            output.WriteLine($"{o.Prediction.At:HH:mm:ss} {o.Prediction.RuleId} {o.Prediction.Band} → {o.Outcome} at {o.ResolvedAt:HH:mm:ss}: {o.Evidence}");

        string Of(string rule, int nth = 0) => outcomes.Where(o => o.Prediction.RuleId == rule).ElementAt(nth).Outcome;
        // The camp: the Rifter killed on the same gate three minutes later
        Assert.Equal(PredictionOutcome.Right, Of("threat.camp"));
        // "Tama +4": the killfeed had the gate kill five seconds before the scout's report
        Assert.Equal(PredictionOutcome.Right, Of("intel.report"));
        // "Okkamon clr" right after the kill there: nothing more in 15 minutes
        Assert.Equal(PredictionOutcome.Right, Of("intel.clear"));
        // The Sabre fight: "Warp out now" and "Tank fading", but the Rifter held and nobody died
        Assert.Equal(PredictionOutcome.Wrong, Of("fight.leave"));
        Assert.Equal(PredictionOutcome.Wrong, Of("fight.tackled_fading"));
        Assert.Contains("the tank held", outcomes.First(o => o.Prediction.RuleId == "fight.leave").Evidence);
        // "sabre left tama": nothing seen there, and the pilot never went back
        Assert.Equal(PredictionOutcome.Unresolved, Of("intel.report", 1));
        // The Atron gang is still being watched (30 minutes)
        Assert.Contains(replay.Trust.Ledger.Pending(), p => p.RuleId == "threat.gang");
        // ESI was asked (no character logged in: the killfeed alone checks for losses)
        Assert.Contains("killfeed only", replay.Trust.LossSource);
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
        // Damage both ways from the session meter, over the fight only
        Assert.Equal((1166L, 275L), (d.DamageIn, d.DamageOut));
        // 1,166 into 450 shield and 400 armor: the hull at about 37% (no repairer fitted)
        Assert.Equal("hull about 37%", d.ClosestCall);
        Assert.Equal(("stayed (tackled)", false), (d.Ending, d.Left));
        // The calls, and what became of them once the ledger settled them
        Assert.Equal(["fight.player", "fight.leave", "fight.tackle", "fight.tackled_fading"], d.Calls.Select(c => c.Rule));
        Assert.Equal("wrong", d.Calls.Single(c => c.Rule == "fight.leave").Outcome);
        Assert.Contains("the tank held", d.Calls.Single(c => c.Rule == "fight.leave").Why);
        Assert.Equal("fact", d.Calls.Single(c => c.Rule == "fight.tackle").Outcome);
        Assert.StartsWith("Tackled with the tank fading: next time kill the tackler (Hostile Pilot) first", d.Change[0]);

        // Stored in the data folder, spoken briefly
        Assert.True(File.Exists(replay.Trust.Debriefs.FilePath));
        Assert.Contains("\"outcome\":\"wrong\"", File.ReadAllText(replay.Trust.Debriefs.FilePath!));
        var alert = replay.Alerts.All.Single(a => a.RuleId == "debrief.fight");
        Assert.Equal("Debrief. 9 seconds. Took 1,200, dealt 280. Closest call: hull about 37 percent. Details on the phone.", alert.Speech);
        Assert.Contains(replay.Speech.All, s => s.Text == alert.Speech);
    }

    [Fact]
    public async Task Debrief_IsOnTheTrustSnapshot()
    {
        using var replay = Evening();
        await replay.RunAsync(until: At(21, 10, 0));
        var json = System.Text.Json.JsonSerializer.Serialize(replay.Trust.Snapshot("all"));
        Assert.Contains("\"duration\":\"9 s\"", json);
        Assert.Contains("\"outcome\":\"pending\"", json); // the loss check runs six minutes after the fight
        Assert.Contains("\"summary\":", json);
    }
}
