using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

/// <summary>The Trust page's numbers and the self-demotion of spoken wording.</summary>
public sealed class CalibrationTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);

    private static IEnumerable<PredictionOutcome> Outcomes(string rule, double? confidence, int right, int wrong, string? source = null, int untested = 0)
    {
        var band = PredictionRules.BandOf(confidence);
        var claim = rule.StartsWith("fight.", StringComparison.Ordinal) ? "lose_if_stay" : rule == "threat.gang" ? "gang_closing" : "camp";
        PredictionOutcome One(int i, string outcome, bool? happened) => new(
            new Prediction($"{rule}-{outcome}-{i}", T0.AddMinutes(i), rule, claim, confidence, band, 1, "the gate", T0.AddMinutes(i + 30), "text", Source: source),
            outcome, T0.AddMinutes(i + 5), "evidence", happened);
        return Enumerable.Range(0, right).Select(i => One(i, PredictionOutcome.Right, true))
            .Concat(Enumerable.Range(0, wrong).Select(i => One(i, PredictionOutcome.Wrong, false)))
            .Concat(Enumerable.Range(0, untested).Select(i => One(i, PredictionOutcome.Untested, null)));
    }

    [Fact]
    public void Wilson_IsNarrowWithManyCallsAndWideWithFew()
    {
        var few = Calibration.Wilson(4, 5);
        var many = Calibration.Wilson(80, 100);
        Assert.InRange(many.Low, 0.75, 0.8);
        Assert.InRange(many.High, 0.8, 0.85);
        Assert.True(few.High - few.Low > many.High - many.Low);
        Assert.Equal((0.0, 1.0), Calibration.Wilson(0, 0));
    }

    [Theory]
    [InlineData("likely", 9, 3, 0)]     // too few scored
    [InlineData("likely", 20, 16, 0)]   // 80%: as said
    [InlineData("likely", 20, 15, 0)]   // 75%: within the margin
    [InlineData("likely", 40, 28, 1)]   // 70%: probably
    [InlineData("likely", 20, 10, 2)]   // 50%: maybe
    [InlineData("likely", 20, 2, 2)]    // never more than two steps
    [InlineData("probably", 20, 9, 1)]  // 45%: maybe
    [InlineData("unrated", 50, 5, 0)]   // says no number: nothing to demote
    public void Demotion_StepsDownByTheHitRate(string band, int scored, int right, int steps)
        => Assert.Equal(steps, Calibration.Demotion(band, scored, right));

    [Fact]
    public void Build_PerBandPerRulePerReporter()
    {
        var all = Outcomes("threat.camp", 0.9, 8, 2)
            .Concat(Outcomes("fight.losing", 0.7, 5, 7, untested: 4))
            .Concat(Outcomes("intel.report", null, 6, 2, source: "Scout Alpha"))
            .Concat(Outcomes("fight.leave", 0.85, 3, 9));
        var r = Calibration.Build(all, T0);

        Assert.Equal(["likely", "probably"], r.Bands.Select(b => b.Band));
        Assert.Equal("When I said 'likely', I was right 50% of the time (22 calls).", r.Bands[0].Line);
        var losing = r.Rules.Single(x => x.RuleId == "fight.losing");
        Assert.Equal((16, 12, 5, 4, "probably", 1, true, "maybe"), (losing.Said, losing.Scored, losing.Right, losing.Untested, losing.StatedBand, losing.Demotion, losing.Applied, losing.SpokenAs));
        Assert.NotNull(losing.Brier);
        // The historical urgent call kept a fixed wording band.
        var leave = r.Rules.Single(x => x.RuleId == "fight.leave");
        Assert.Equal((2, false), (leave.Demotion, leave.Applied));
        Assert.Contains("never softened", leave.Note);
        Assert.Equal(1, r.WordingSteps[("fight.losing", "probably")]);
        Assert.Single(r.WordingSteps);
        var scout = Assert.Single(r.Reporters);
        Assert.Equal(("Scout Alpha", 8, 6), (scout.Source, scout.Scored, scout.Right));
    }

    [Fact]
    public void WordingUsesScoredCallsFromTheSameBand()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        var unresolved = Outcomes("threat.camp", 0.9, 0, 0, untested: 30)
            .Select(o => o with { Outcome = PredictionOutcome.Unresolved });
        replay.Trust.Ledger.ReplaceOutcomes(unresolved.Concat(Outcomes("threat.camp", 0.4, 0, 20)));
        var bus = replay.Get<AlertBus>();
        var likely = bus.Raise(2, "intel", "Camp", "Likely camp.", facts: new AlertFacts("threat.camp", 0.9));
        Assert.Equal("Likely camp.", likely!.Speech);
        var rule = Assert.Single(replay.Trust.Report.Rules);
        Assert.Equal(("likely", 0), (rule.StatedBand, rule.Demotion));
        Assert.False(replay.Trust.Report.WordingSteps.ContainsKey(("threat.camp", "likely")));
    }

    [Fact]
    public void ActiveRoamProbabilityIsNotScoredAgainstGangArrival()
    {
        var alert = new Alert(T0, 1, "intel", "Gang closing", RuleId: "threat.gang", Confidence: 0.9,
            SystemId: 1, Subject: "a1", Payload: System.Text.Json.JsonSerializer.SerializeToElement(new { closing = true, attacker_ids = new long[] { 1 } }));
        var p = PredictionRules.Open(alert)!;
        Assert.Null(p.Confidence);
        var evidence = new Evidence.Kill(T0.AddMinutes(5), 2, null, false, false, false, false, null, [1], 1);
        var outcome = PredictionRules.Resolve(p, evidence).Done!;
        Assert.Equal(PredictionOutcome.Right, outcome.Outcome);
        var stats = Assert.Single(Calibration.Build([outcome], T0).Rules);
        Assert.Null(stats.Brier);
    }

    [Theory]
    [InlineData("fight.hull_soon")]
    [InlineData("fight.tank_thinning")]
    [InlineData("fight.tank_fading_tackled")]
    public void TankEstimatesAreListedWithoutOpeningALossPrediction(string rule)
    {
        Assert.Contains(rule, PredictionRules.NotScored.Keys);
        Assert.Null(PredictionRules.Open(new Alert(T0, 2, "combat", "Tank estimate.", RuleId: rule)));
    }

    [Theory]
    [InlineData("Probable camp on the Nourvukaiken gate.", 1, "Possible camp on the Nourvukaiken gate.")]
    [InlineData("Holding. Armor near sixty, likely.", 1, "Holding. Armor near sixty, probably.")]
    [InlineData("Holding. Armor near sixty, likely.", 2, "Holding. Armor near sixty, maybe.")]
    [InlineData("Likely camp, probably smartbombs.", 1, "Probably camp, probably smartbombs.")]
    [InlineData("Tank thinning.", 1, "Rough guess. Tank thinning.")]
    [InlineData("Tank thinning.", 0, "Tank thinning.")]
    public void Soften_StepsTheFirstHedgeWordDown(string speech, int steps, string expected)
        => Assert.Equal(expected, Calibration.Soften(speech, steps));

    [Fact]
    public async Task ADemotedRule_KeepsQualifiedSpeechAndTheOriginalText()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false, Voice = true });
        // Camps said "likely" twenty times and were right half of them
        replay.Trust.Ledger.ReplaceOutcomes(Outcomes("threat.camp", 0.9, 10, 10));
        var bus = replay.Get<AlertBus>();
        var camp = bus.Raise(2, "intel", "Probable gate camp on the Nourvukaiken gate in Tama (90%).", "Probable camp on the Nourvukaiken gate in Tama.",
            facts: new AlertFacts("threat.camp", 0.9, 30002813, "the Nourvukaiken gate", new { gate_id = 50001248 }),
            delivery: new("sample", 1, "Likely gate camp", 1, "Demo Pilot", "Tama", T0, T0.AddSeconds(30), T0.AddMinutes(5)))!;
        var other = bus.Raise(1, "intel", "Intel: Tama.", "Intel. Tama, likely hostile.", facts: new AlertFacts("intel.report", null, 30002813, "Tama"))!;

        Assert.Equal("Probable gate camp on the Nourvukaiken gate in Tama (90%).", camp.Text);
        Assert.Equal("Possible camp on the Nourvukaiken gate in Tama.", camp.Speech);
        Assert.Equal("Intel. Tama, likely hostile.", other.Speech); // another rule: unchanged
        Assert.Contains(replay.Speech.All, s => s.Text == "Possible camp on the Nourvukaiken gate in Tama.");
        await Task.CompletedTask;
    }
}
