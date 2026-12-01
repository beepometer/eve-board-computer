using System.Diagnostics.Metrics;

namespace EveBoardComputer.Services.Abyss;

internal enum AbyssPlan { Fresh, Repeat, Mixed }

internal sealed record AbyssScenario(int Roll, AbyssSimulation.Policy Policy, AbyssPlan Plan, AbyssSimulation.RunResult Run,
    AbyssEncounter[] Sequence);

internal sealed record AbyssWarning(AbyssScenario Scenario, int FailedCases, int TestedCases)
{
    public AbyssSimulation.RoomResult Room => Scenario.Run.Rooms[^1];
    public int Pocket => Scenario.Run.Rooms.Count;
}

internal static class AbyssAssessment
{
    private static readonly Meter Metrics = new("EveBoardComputer.Abyss");
    private static readonly Counter<long> Assessments = Metrics.CreateCounter<long>("abyss.assessments");

    public static AbyssScenario[] Assess(AbyssWeather weather, AbyssFit fit, AbyssEncounter[] encounters, bool stress,
        CancellationToken ct)
    {
        Assessments.Add(1);
        var scenarios = new List<AbyssScenario>();
        var policies = AbyssSimulation.Policies.Append(AbyssSimulation.Policies[0] with { DamageFirst = true });
        if (fit.Hot.Count > 0) policies = policies.Append(AbyssSimulation.Policies[0] with { BurstHeat = true });
        foreach (var policy in policies)
        {
            foreach (var encounter in encounters)
                scenarios.Add(Simulate(AbyssPlan.Fresh, policy, [encounter]));
            if (!stress) continue;

            var repeats = encounters.Select(e => Simulate(AbyssPlan.Repeat, policy, [e, e, e])).ToArray();
            scenarios.AddRange(repeats);
            var distinct = WorstFirst(repeats).Select(s => s.Sequence[0]).DistinctBy(e => e.Room.Family).Take(3).ToArray();
            if (distinct.Length == 3)
                scenarios.Add(Simulate(AbyssPlan.Mixed, policy, distinct));
        }
        return [.. scenarios];

        AbyssScenario Simulate(AbyssPlan plan, AbyssSimulation.Policy policy, AbyssEncounter[] sequence)
            => new(weather.Roll, policy, plan, AbyssSimulation.Run(fit, sequence, policy, ct), sequence);
    }

    public static IEnumerable<AbyssWarning> Warnings(IEnumerable<AbyssScenario> scenarios)
    {
        var cases = scenarios.ToLookup(s => (s.Plan, Key(s)));
        return WorstFirst(scenarios.Where(s => s.Run.Outcome != "cleared"))
            .DistinctBy(s => (s.Plan, Key(s), s.Run.Rooms[^1].Encounter.Room.Id, s.Run.Rooms.Count, s.Run.Rooms[^1].Outcome))
            .Select(s =>
            {
                var group = cases[(s.Plan, Key(s))];
                return new AbyssWarning(s, group.Count(c => c.Run.Outcome != "cleared" &&
                    c.Run.Rooms.Count == s.Run.Rooms.Count && c.Run.Rooms[^1].Outcome == s.Run.Rooms[^1].Outcome &&
                    c.Run.Rooms[^1].Encounter.Room.Id == s.Run.Rooms[^1].Encounter.Room.Id), group.Count());
            });

        static string Key(AbyssScenario s) => string.Join("|", s.Sequence.Select(e => e.Room.Id));
    }

    private static IOrderedEnumerable<AbyssScenario> WorstFirst(IEnumerable<AbyssScenario> scenarios) => scenarios
        .OrderBy(s => s.Run.Outcome switch { "ship_lost" => 0, "timeout" => 1, _ => 2 })
        .ThenBy(s => s.Run.Outcome == "ship_lost" ? s.Run.Elapsed : -s.Run.Elapsed);
}
