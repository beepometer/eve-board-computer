using System.Text.Json;
using Xunit.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class AbyssHoldoutTests(ITestOutputHelper output)
{
    private static readonly string[] Classes = ["frigate", "destroyer", "cruiser"];
    private const int MinimumPerOutcome = 5;
    private const double Threshold = .8;

    private sealed record Counts(int ClearCandidates, int ClearSoloEstablished, int LossCandidates, int LossSoloEstablished);
    private sealed record ScoredCase(string Trace, string PilotKey, bool Cleared, bool? PredictedClear);
    private sealed record Audit(Dictionary<string, Counts> Counts, ScoredCase[] ScoredCases);

    [Fact]
    public void PublicEvidenceHoldoutReportsSeparateClearAndLossDiscrimination()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "abyss-holdout-audit.json");
        var audit = JsonSerializer.Deserialize<Audit>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        })!;
        Assert.Equal(Classes.Order(), audit.Counts.Keys.Order());
        Assert.All(audit.ScoredCases, r => Assert.Contains(r.Trace, Classes));
        foreach (var trace in Classes)
        {
            var counts = audit.Counts[trace];
            Assert.InRange(counts.ClearSoloEstablished, 0, counts.ClearCandidates);
            Assert.InRange(counts.LossSoloEstablished, 0, counts.LossCandidates);
            var clear = Results(audit.ScoredCases, trace, true);
            var loss = Results(audit.ScoredCases, trace, false);
            output.WriteLine($"HOLDOUT {trace} | clear candidates {counts.ClearCandidates}, solo {counts.ClearSoloEstablished}, correct {Format(clear)}"
                + $" | loss candidates {counts.LossCandidates}, solo {counts.LossSoloEstablished}, correct {Format(loss)}");
        }

        var passed = MeetsGate(audit.ScoredCases);
        output.WriteLine($"HOLDOUT GATE | {(passed ? "met" : "blocked")}");
        if (Environment.GetEnvironmentVariable("ABYSS_REQUIRE_HOLDOUT") == "1")
            Assert.True(passed, "Solo verdict gate requires five distinct pilots and 80% correct for each outcome in every hull class.");
    }

    [Fact]
    public void GateRejectsAlwaysClearAbstentionsAndRepeatedPilotStarts()
    {
        var balanced = Classes.SelectMany(trace => Enumerable.Range(0, 10)
            .Select(i => new ScoredCase(trace, i.ToString(), i < 5, i < 5))).ToArray();
        Assert.True(MeetsGate(balanced));
        Assert.False(MeetsGate(balanced.Select(c => c with { PredictedClear = true }).ToArray()));
        Assert.False(MeetsGate(balanced.Select(c => c.Trace == "frigate" && !c.Cleared && c.PilotKey is "8" or "9"
            ? c with { PredictedClear = null } : c).ToArray()));
        Assert.False(MeetsGate(balanced.Select(c => c with { PilotKey = "same" }).ToArray()));
    }

    private static string Format((int Correct, int N) result) =>
        result.N == 0 ? "unscored (n=0)" : $"{result.Correct}/{result.N}";

    private static bool MeetsGate(IReadOnlyList<ScoredCase> cases) =>
        Classes.All(trace => new[] { true, false }.All(cleared =>
        {
            var score = Results(cases, trace, cleared);
            return score.N >= MinimumPerOutcome && (double)score.Correct / score.N >= Threshold;
        }));

    private static (int Correct, int N) Results(IEnumerable<ScoredCase> cases, string trace, bool cleared)
    {
        var cohort = cases.Where(c => c.Trace == trace && c.Cleared == cleared)
            .GroupBy(c => c.PilotKey, StringComparer.Ordinal).ToArray();
        return (cohort.Count(g => g.All(c => c.PredictedClear == cleared)), cohort.Length);
    }
}
