namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssDecision(string Verdict, string Basis, string? Room, string? Failure, double? Seconds,
    double? Margin, int? Pocket, int? Roll, string? Scenario, string? Source, double? CapEmpty = null, double? ArmorGone = null, bool? Adverse = null)
{
    public static AbyssDecision For(AbyssTier tier, AbyssPersonal history, double lossLimit)
    {
        if (tier.Limiting is not { } simulated)
            return new("unknown", tier.Reason ?? "room_coverage", null, null, null, null, null, null, null, null);

        var run = simulated.Run;
        var witness = run.Rooms.Last();
        var hazard = run.Outcome != "cleared";
        if (!hazard)
            witness = run.Rooms.MaxBy(r => r.Elapsed)!;
        var pocket = run.Rooms.IndexOf(witness) + 1;
        var scenario = simulated.Mixed ? "mixed_stress" : pocket > 1 ? "repeat_stress" : "first_room";
        if (!hazard && (simulated.Mixed || run.Rooms.Count > 1))
            scenario = simulated.Mixed ? "mixed_stress" : "repeat_stress";
        var failure = run.Outcome switch
        {
            "timeout" => "timer_exceeded",
            "ship_lost" => "ship_lost",
            _ => null
        };
        var verdict = hazard ? "hazard" : history.Upper95 is { } upper && upper <= lossLimit ? "pass" : "limited";
        return new(verdict, verdict == "pass" ? "personal_history" : "documented_stress",
            witness.Encounter.Room.Label ?? witness.Encounter.Room.Id, failure,
            hazard ? run.Elapsed : witness.Elapsed, hazard ? null : run.Margin,
            pocket, simulated.Roll, scenario, witness.Encounter.Room.ObservationSource ?? "EVE University",
            witness.FirstCapEmpty, witness.FirstArmorGone, run.Adverse);
    }

    /// <summary>Exact one-sided 95% Clopper–Pearson bound for a fixed binomial sample.</summary>
    internal static double UpperLoss95(int n, int failures)
    {
        if (n <= 0 || failures < 0 || failures > n) throw new ArgumentOutOfRangeException(nameof(failures));
        if (failures == 0) return 1 - Math.Pow(.05, 1.0 / n);
        if (failures == n) return 1;
        double lo = (double)failures / n, hi = 1;
        for (var i = 0; i < 48; i++)
        {
            var p = (lo + hi) / 2;
            var logTerm = n * Math.Log(1 - p);
            var logOdds = Math.Log(p / (1 - p));
            double logSum = logTerm;
            for (var k = 1; k <= failures; k++)
            {
                logTerm += Math.Log((double)(n - k + 1) / k) + logOdds;
                var higher = Math.Max(logSum, logTerm);
                logSum = higher + Math.Log(1 + Math.Exp(Math.Min(logSum, logTerm) - higher));
            }
            if (logSum > Math.Log(.05)) lo = p;
            else hi = p;
        }
        return hi;
    }
}
