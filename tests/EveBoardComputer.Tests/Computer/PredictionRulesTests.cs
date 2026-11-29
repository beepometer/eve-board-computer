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
        bool pod = false, string? ship = "Rifter", long[]? attackerIds = null, int? jumps = 0)
        => new(T0.AddSeconds(sec), system, gate, npc, mine, attacker, pod, ship, attackerIds ?? [], jumps);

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
        var p = PredictionRules.Open(A("threat.gang", system: Kedama, subject: "a99000777", payload: new { closing = true, attacker_ids = new long[] { 1, 2 } }))!;
        Assert.Null(Run(p, Kill(60, Kedama, attackerIds: [1, 2], jumps: 2)));
        Assert.Null(Run(p, Kill(120, Tama, attackerIds: [3, 4], jumps: 1)));
        Assert.Equal(PredictionOutcome.Right, Run(p, Kill(120, Tama, attackerIds: [2, 3], jumps: 1))!.Outcome);
        var unobserved = Run(p, Kill(120, Tama, attackerIds: [3, 4], jumps: 0), new Evidence.Clock(T0.AddMinutes(40)))!;
        Assert.Equal(PredictionOutcome.Unresolved, unobserved.Outcome);
        Assert.False(unobserved.Scored);
    }

    private static readonly FightEncounter Encounter = new(100, Tama, T0);
    private const long Opponent = 200;

    [Fact]
    public void DuelRequiresTheSameEncounterAndTheNamedOpponent()
    {
        var low = PredictionRules.Open(A("fight.duel", 0.3, Tama, "Hostile Pilot", new { ship = "Sabre", opponent_id = Opponent }))!
            with { Encounter = Encounter };
        var win = Kill(40, Tama, attacker: true, ship: "Sabre") with { CharacterId = 100, VictimId = Opponent, Encounter = Encounter };
        var sameHull = win with { VictimId = 300 };
        var wrongSystem = win with { SystemId = Kedama };
        var laterFight = Kill(60, Tama, attacker: true, ship: "Sabre") with { CharacterId = 100, VictimId = Opponent, Encounter = Encounter with { Start = T0.AddMinutes(1) } };
        var wrongCharacter = win with { CharacterId = 101 };
        var loss = Kill(40, Tama, mine: true) with { CharacterId = 100, AttackerIds = [Opponent], Encounter = Encounter };
        var unrelatedLoss = loss with { AttackerIds = [300] };
        Assert.Null(Run(low, sameHull, wrongSystem, laterFight, wrongCharacter, unrelatedLoss));
        var won = Run(low, sameHull, wrongSystem, laterFight, wrongCharacter, unrelatedLoss, win)!;
        Assert.Equal((PredictionOutcome.Wrong, true), (won.Outcome, won.Happened));
        var lost = Run(low, unrelatedLoss, loss)!;
        Assert.Equal((PredictionOutcome.Right, false), (lost.Outcome, lost.Happened));
        Assert.Null(Run(low, win with { VictimShip = "Atron" }));
        var apart = Run(low, new Evidence.FightEnded(T0.AddSeconds(50), Encounter, "combat ended", null),
            new Evidence.FightChecked(T0.AddMinutes(7), Encounter, true))!;
        Assert.Equal(PredictionOutcome.Unresolved, apart.Outcome);
    }

    [Fact]
    public void ExitCallChecksOnlyTheOriginalEncounterAndWaitsForCompletedLossChecks()
    {
        var p = PredictionRules.Open(A("fight.leave", system: Tama))! with { Encounter = Encounter };
        var end = T0.AddSeconds(30);
        var ended = new Evidence.FightEnded(end, Encounter, "combat ended", null);
        var check = new Evidence.FightChecked(end.AddMinutes(6).AddSeconds(15), Encounter, true);
        var loss = Kill(25, Tama, mine: true) with { CharacterId = 100, Encounter = Encounter };
        var wrongSystem = loss with { SystemId = Kedama };
        var wrongCharacter = loss with { CharacterId = 101 };
        var laterFight = Kill(50, Tama, mine: true) with
        {
            CharacterId = 100, Encounter = Encounter with { Start = T0.AddSeconds(45) }
        };
        var afterExit = Kill(40, Tama, mine: true) with { CharacterId = 100, Encounter = Encounter };
        var left = ended with { How = "jumped out", LeftAt = end };
        Assert.Null(Run(p, wrongSystem, wrongCharacter, laterFight, left, afterExit));
        var lost = Run(p, wrongSystem, wrongCharacter, laterFight, ended, new Evidence.Clock(end.AddMinutes(6)), loss, check)!;
        Assert.Equal(PredictionOutcome.Right, lost.Outcome);
        Assert.Contains("you lost", lost.Evidence);

        Assert.Null(Run(p, ended, new Evidence.Clock(end.AddMinutes(6))));
        Assert.Equal(PredictionOutcome.Wrong, Run(p, ended, check)!.Outcome);
        var heeded = Run(p, left, check)!;
        Assert.Equal(PredictionOutcome.Untested, heeded.Outcome);
        Assert.Contains("jumped out 30 s after the call", heeded.Evidence);
        Assert.Equal(PredictionOutcome.Unresolved, Run(p, ended, check with { Covered = false })!.Outcome);
        Assert.Null(Run(p, ended, loss with { Pod = true }));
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
