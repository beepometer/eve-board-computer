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
}
