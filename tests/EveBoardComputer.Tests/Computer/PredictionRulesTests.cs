using System.Text.Json;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

/// <summary>The prediction ledger's rules: which alerts are claims, and what settles each one.</summary>
public sealed class PredictionRulesTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);
    private const long Tama = 30002813, Nourvukaiken = 30002806, Kedama = 30002814, Gate = 50001248;

    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o, AlertJournal.LineJson);

    private static Alert A(string rule, double? confidence = null, long? system = null, string? subject = null, object? payload = null, int sec = 0)
        => new(T0.AddSeconds(sec), 1, "x", $"{rule} text", RuleId: rule, Confidence: confidence, SystemId: system, Subject: subject,
            Payload: payload is null ? null : Json(payload));

    private static Evidence.Kill Kill(int sec, long system, long? gate = null, bool npc = false, bool mine = false, bool attacker = false,
        bool pod = false, string? ship = "Rifter", string[]? gangs = null, int? jumps = 0)
        => new(T0.AddSeconds(sec), system, gate, npc, mine, attacker, pod, ship, gangs ?? [], jumps);

    /// <summary>Feed evidence in order until one settles the prediction.</summary>
    private static PredictionOutcome? Run(Prediction p, params Evidence[] evidence)
    {
        foreach (var e in evidence)
        {
            var step = PredictionRules.Resolve(p, e);
            if (step.Done is { } done) return done;
            if (step.Updated is { } u) p = u;
        }
        return null;
    }

    private static Prediction Camp() => PredictionRules.Open(A("threat.camp", 0.95, Tama, "the Nourvukaiken gate", new { gate_id = Gate }),
        g => g == Gate ? Nourvukaiken : null)!;

    [Theory]
    [InlineData(null, "unrated")]
    [InlineData(0.95, "likely")]
    [InlineData(0.7, "probably")]
    [InlineData(0.45, "maybe")]
    [InlineData(0.1, "unlikely")]
    public void BandOf_FollowsTheHedgeWords(double? confidence, string band) => Assert.Equal(band, PredictionRules.BandOf(confidence));

    [Fact]
    public void Open_OnlyCheckableClaims()
    {
        Assert.Null(PredictionRules.Open(A("killfeed.kill", system: Tama)));
        Assert.Null(PredictionRules.Open(A("fight.tackle")));
        Assert.Null(PredictionRules.Open(A("fight.range")));
        Assert.Null(PredictionRules.Open(A("threat.gang", subject: "a1", payload: new { closing = false }))); // passing by claims nothing
        var camp = Camp();
        Assert.Equal(("camp", 0.95, "likely", Gate, (long?)Nourvukaiken), (camp.Claim, camp.Confidence!.Value, camp.Band, camp.GateId!.Value, camp.GateTo));
        var leave = PredictionRules.Open(A("fight.leave"))!;
        Assert.Equal(("lose_if_stay", 0.85, "likely", true), (leave.Claim, leave.Confidence!.Value, leave.Band, leave.Implied));
        var duel = PredictionRules.Open(A("fight.duel", 0.3, subject: "Hostile Pilot", payload: new { ship = "Sabre" }))!;
        Assert.Equal(("duel_win", "probably", "Sabre"), (duel.Claim, duel.Band, duel.Ship)); // 30% to win = probably lose
        var intel = PredictionRules.Open(A("intel.report", system: Tama, subject: "Tama", payload: new { speaker = "Scout Alpha" }))!;
        Assert.Equal(("hostiles", "unrated", "Scout Alpha"), (intel.Claim, intel.Band, intel.Source));
    }

    [Fact]
    public void Camp_RightOnAnotherKillOnTheGate_NotOnOneBeforeTheCall()
    {
        var p = Camp();
        Assert.Null(Run(p, Kill(-20, Tama, Gate))); // the kill that made the call
        var o = Run(p, Kill(-20, Tama, Gate), Kill(100, Tama, 40000001), Kill(200, Tama, Gate, pod: true))!;
        Assert.Equal((PredictionOutcome.Right, true), (o.Outcome, o.Happened));
        Assert.Contains("pod kill on the Nourvukaiken gate", o.Evidence);
    }

    [Fact]
    public void Camp_QuietPassingDoesNotPreventLaterConfirmation()
    {
        var passed = new Evidence.Arrived(T0.AddMinutes(5), Tama, Nourvukaiken);
        var oldSettlement = new Evidence.Clock(T0.AddMinutes(5).AddSeconds(91));
        Assert.Null(Run(Camp(), passed, oldSettlement));
        var lateKill = Run(Camp(), passed, oldSettlement, new Evidence.Clock(T0.AddMinutes(31)), Kill(600, Tama, Gate))!;
        Assert.Equal(PredictionOutcome.Right, lateKill.Outcome);
        var quiet = Run(Camp(), passed, new Evidence.Clock(T0.AddMinutes(40)))!;
        Assert.Equal(PredictionOutcome.Unresolved, quiet.Outcome);
        Assert.Contains("quiet crossing", quiet.Evidence);

        var right = Run(Camp(), passed, new Evidence.PlayerEngaged(T0.AddMinutes(5).AddSeconds(12), Nourvukaiken, "Hostile Pilot"))!;
        Assert.Equal(PredictionOutcome.Right, right.Outcome);

        // Another gate of the same system does not count as passing the camp
        Assert.Null(Run(Camp(), new Evidence.Arrived(T0.AddMinutes(5), Tama, Kedama), new Evidence.Clock(T0.AddMinutes(8))));
        var expired = Run(Camp(), new Evidence.Clock(T0.AddMinutes(40)))!;
        Assert.Equal(PredictionOutcome.Unresolved, expired.Outcome);
        Assert.False(expired.Scored);
    }

    [Fact]
    public void Intel_ReportAndClear()
    {
        var report = PredictionRules.Open(A("intel.report", system: Tama, subject: "Tama"))!;
        Assert.Equal(PredictionOutcome.Right, Run(report, Kill(-60, Tama))!.Outcome); // the kill the scout saw
        Assert.Null(Run(report, Kill(-60, Kedama), Kill(-300, Tama), Kill(60, Tama, npc: true)));
        var visit = new Evidence.Arrived(T0.AddMinutes(2), Kedama, Tama);
        var oldSettlement = new Evidence.Clock(T0.AddMinutes(4));
        Assert.Null(Run(report, visit, oldSettlement));
        Assert.Equal(PredictionOutcome.Right, Run(report, visit, oldSettlement, new Evidence.Clock(T0.AddMinutes(21)), Kill(600, Tama))!.Outcome);
        Assert.Equal(PredictionOutcome.Unresolved, Run(report, new Evidence.Clock(T0.AddMinutes(30)))!.Outcome);

        var clear = PredictionRules.Open(A("intel.clear", system: Tama, subject: "Tama"))!;
        Assert.Equal(PredictionOutcome.Wrong, Run(clear, Kill(120, Tama))!.Outcome);
        var unobserved = Run(clear, new Evidence.Clock(T0.AddMinutes(25)))!;
        Assert.Equal(PredictionOutcome.Unresolved, unobserved.Outcome);
        Assert.False(unobserved.Scored);
    }

    [Fact]
    public void Gang_RightWhenItKillsNextToYou_UnresolvedWithoutObservation()
    {
        var p = PredictionRules.Open(A("threat.gang", system: Kedama, subject: "a99000777", payload: new { closing = true }))!;
        Assert.Null(Run(p, Kill(60, Kedama, gangs: ["a99000777"], jumps: 2)));
        Assert.Equal(PredictionOutcome.Right, Run(p, Kill(120, Tama, gangs: ["c1", "a99000777"], jumps: 1))!.Outcome);
        var unobserved = Run(p, Kill(120, Tama, gangs: ["a1"], jumps: 0), new Evidence.Clock(T0.AddMinutes(40)))!;
        Assert.Equal(PredictionOutcome.Unresolved, unobserved.Outcome);
        Assert.False(unobserved.Scored);
    }

    [Fact]
    public void Duel_ScoresTheMoreLikelySide()
    {
        var low = PredictionRules.Open(A("fight.duel", 0.3, subject: "Hostile Pilot", payload: new { ship = "Sabre" }))!;
        var lost = Run(low, Kill(40, Tama, mine: true, ship: "Rifter"))!;
        Assert.Equal((PredictionOutcome.Right, false), (lost.Outcome, lost.Happened)); // said 30%, lost: right
        var won = Run(low, Kill(40, Tama, attacker: true, ship: "Sabre"))!;
        Assert.Equal((PredictionOutcome.Wrong, true), (won.Outcome, won.Happened));
        Assert.Null(Run(low, Kill(40, Tama, attacker: true, ship: "Atron"))); // someone else's hull
        var apart = Run(low, new Evidence.FightEnded(T0.AddSeconds(50), false, "stayed", true), new Evidence.Clock(T0.AddMinutes(8)))!;
        Assert.Equal(PredictionOutcome.Unresolved, apart.Outcome);
    }

    [Fact]
    public void LoseIfStay_RightOnALoss_WrongWhenTheTankHeld_UntestedWhenHeeded()
    {
        var p = PredictionRules.Open(A("fight.leave"))!;
        var end = T0.AddSeconds(30);
        var lost = Run(p, Kill(25, Tama, mine: true), new Evidence.FightEnded(end, false, "stayed", true))!;
        Assert.Equal(PredictionOutcome.Right, lost.Outcome);
        Assert.Contains("25 s after the call", lost.Evidence);

        // A loss reported late (ESI) still counts, when it happened during the fight
        Assert.Equal(PredictionOutcome.Right, Run(p, new Evidence.FightEnded(end, false, "stayed", true), Kill(28, Tama, mine: true))!.Outcome);

        var held = Run(p, new Evidence.FightEnded(end, false, "stayed", true), new Evidence.Clock(end.AddMinutes(3)), new Evidence.Clock(end.AddMinutes(6)))!;
        Assert.Equal((PredictionOutcome.Wrong, false), (held.Outcome, held.Happened));

        var heeded = Run(p, new Evidence.FightEnded(end, true, "jumped out", true), new Evidence.Clock(end.AddMinutes(6)))!;
        Assert.Equal(PredictionOutcome.Untested, heeded.Outcome);
        Assert.Contains("jumped out 30 s after the call", heeded.Evidence);

        // Nothing could have shown a loss: no verdict
        Assert.Equal(PredictionOutcome.Unresolved, Run(p, new Evidence.FightEnded(end, false, "stayed", false), new Evidence.Clock(end.AddMinutes(6)))!.Outcome);
        // A pod lost later is not the ship
        Assert.Null(Run(p, new Evidence.FightEnded(end, false, "stayed", true), Kill(40, Tama, mine: true, pod: true)));
    }

    [Fact]
    public void Ledger_WritesSettledPredictions_AndReadsThemBack()
    {
        var folder = Path.Combine(Path.GetTempPath(), "evebc-ledger-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ledger = new PredictionLedger(folder);
            var settled = new List<PredictionOutcome>();
            ledger.Settled += settled.Add;
            ledger.Open(Camp());
            ledger.Open(Camp()); // the same alert twice opens it once
            Assert.Single(ledger.Pending());
            Assert.Empty(ledger.Feed(Kill(-5, Tama, Gate)));
            Assert.Single(ledger.Feed(Kill(300, Tama, Gate)));
            Assert.Empty(ledger.Pending());
            Assert.Single(settled);

            var again = new PredictionLedger(folder).Outcomes();
            var o = Assert.Single(again);
            Assert.Equal(("threat.camp", PredictionOutcome.Right, 0.95), (o.Prediction.RuleId, o.Outcome, o.Prediction.Confidence!.Value));
            Assert.Contains("\"rule_id\":\"threat.camp\"", File.ReadAllText(Path.Combine(folder, PredictionLedger.FileName)));
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
