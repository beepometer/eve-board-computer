using EveBoardComputer.Dogma;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssScenario(int Roll, AbyssSimulation.RunResult Run, bool Mixed = false)
{
    public double RankTime => Run.Outcome == "ship_lost" ? -Run.Elapsed : Run.Elapsed;
    public int Severity => Run.Outcome switch { "ship_lost" => 3, "timeout" => 2, _ => Run.Verdict == "risky" ? 1 : 0 };
}

internal sealed record AbyssTier(int Tier, string Verdict, string? Reason, string? CoveredVerdict,
    string[] Families, AbyssGap[] Pending, string[] Gaps, AbyssScenario[] Scenarios)
{
    public AbyssScenario? Limiting => Scenarios.OrderByDescending(s => s.Severity)
        .ThenByDescending(s => s.RankTime).FirstOrDefault();
}

internal static class AbyssAssessment
{
    public static AbyssTier Assess(int tier, AbyssRoomPack pack, IEnumerable<(AbyssWeather Weather, AbyssFit Fit,
            AbyssEncounter[] Encounters)> cases, CancellationToken ct)
    {
        var simulations = new List<AbyssScenario>();
        var families = new HashSet<string>();
        var gaps = new HashSet<string>();
        if (pack.HazardScope != "verified") gaps.Add("pylon_cloud_boundary");
        if (pack.SequenceScope != "verified") gaps.Add("room_sequence_unverified");
        foreach (var (weather, fit, encounters) in cases)
        {
            gaps.UnionWith(fit.Gaps);
            foreach (var encounter in encounters)
            {
                families.Add(encounter.Room.Family);
                gaps.UnionWith(encounter.Members.SelectMany(m => m.Npc.Gaps));
            }
            foreach (var policy in AbyssSimulation.Policies)
            {
                var repeats = new List<AbyssScenario>();
                foreach (var encounter in encounters)
                {
                    ct.ThrowIfCancellationRequested();
                    var run = AbyssSimulation.Run(fit, [encounter, encounter, encounter], policy, ct);
                    repeats.Add(new(weather.Roll, run));
                }
                simulations.AddRange(repeats);
                var distinctFamilies = repeats.OrderByDescending(s => s.Severity).ThenByDescending(s => s.RankTime)
                    .Select(s => s.Run.Rooms[0].Encounter).DistinctBy(e => e.Room.Family).Take(3).ToArray();
                if (distinctFamilies.Length == 3)
                    simulations.Add(new(weather.Roll, AbyssSimulation.Run(fit, distinctFamilies, policy, ct), Mixed: true));
            }
        }
        var pending = pack.Pending.Where(g => g.Tier == tier).ToArray();
        var verdict = simulations.Count == 0 ? null : simulations.All(s => s.Run.Verdict == "pass") ? "pass"
            : simulations.All(s => s.Run.Verdict == "fail") ? "fail" : "risky";
        // The published room tables give conditional examples without class, weather or sequence coverage.
        var complete = pack.ClassScope == "verified" && pack.WeatherScope == "verified"
            && pending.Length == 0 && gaps.Count == 0 && verdict is not null;
        return new(tier, complete ? verdict! : "unknown", complete ? null : "room_coverage", verdict,
            [.. families.Order()], pending, [.. gaps.Order()], [.. simulations]);
    }

    public static AbyssTier OutOfScope(int tier, string reason = "out_of_scope") =>
        new(tier, "unknown", reason, null, [], [], [], []);
}

internal static class AbyssUpgrade
{
    internal sealed record Candidate(string Change, long TypeId, long Quantity, AbyssTier Before, AbyssTier After);
    internal sealed record Price(double Cost, DateTimeOffset Time);

    internal static object Choose(int tier, AbyssTier from, AbyssTier to, IReadOnlyList<Candidate> candidates,
        IReadOnlyDictionary<(long TypeId, long Quantity), Price> prices, string hub, int searched)
    {
        if (tier == 6) return new { status = "max_tier" };
        if (to.Verdict == "pass") return new { status = "already_passes" };
        if (from.Verdict == "unknown" || to.Verdict == "unknown") return new { status = "next_tier_unassessed", searched };
        var passing = candidates.Where(c => c.Before.Verdict == "pass" && c.After.Verdict == "pass").ToArray();
        if (passing.Length == 0) return new { status = "none_in_search", searched };
        if (!passing.Any(c => c.Quantity == 0) && passing.Any(c => !prices.ContainsKey((c.TypeId, c.Quantity))))
            return new { status = "incomplete_prices", searched };
        var best = passing.Where(c => c.Quantity == 0 || prices.ContainsKey((c.TypeId, c.Quantity)))
            .OrderBy(c => c.Quantity == 0 ? 0 : prices[(c.TypeId, c.Quantity)].Cost).ThenBy(c => c.Change, StringComparer.Ordinal).First();
        var quote = best.Quantity == 0 ? null : prices[(best.TypeId, best.Quantity)];
        return new
        {
            status = "found", from_tier = tier, to_tier = tier + 1, change = best.Change, qty = best.Quantity,
            cost_isk = quote?.Cost ?? 0, hub, quoted_at = quote?.Time, searched,
            before = to.Limiting?.Run.Margin, after = best.After.Limiting?.Run.Margin
        };
    }
}
