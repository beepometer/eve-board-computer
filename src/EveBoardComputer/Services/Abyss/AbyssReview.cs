using EveBoardComputer.Logs;

namespace EveBoardComputer.Services.Abyss;

public sealed record AbyssReviewInput(string PredictionId, string File, string Listener, DateTimeOffset Entry,
    DateTimeOffset Exit, DateTimeOffset[]? Gates = null, AbyssHpSample[]? Samples = null, string? Room = null,
    int? Roll = null, bool? Adverse = null, bool BurstHeat = false, bool DamageFirst = false,
    AbyssRosterSample[][]? Rosters = null);

public sealed record AbyssRosterSample(long TypeId, int Count);

public sealed record AbyssHpSample(DateTimeOffset Time, double? ArmorPct = null, double? HullPct = null);

internal static class AbyssReview
{
    public static object Compare(EveLogService logs, string fingerprint, AbyssReviewInput input, IReadOnlyList<AbyssScenario> scenarios,
        string? resolvedListener, AbyssHistory? history = null, long? pilot = null)
    {
        if (!string.Equals(input.PredictionId, fingerprint, StringComparison.Ordinal))
            return new { status = "prediction_mismatch" };
        if (string.IsNullOrWhiteSpace(input.File) || string.IsNullOrWhiteSpace(input.Listener)
            || resolvedListener is not null && !string.Equals(resolvedListener, input.Listener, StringComparison.OrdinalIgnoreCase)
            || input.Exit <= input.Entry || input.Exit - input.Entry > TimeSpan.FromMinutes(30))
            return new { status = "invalid_markers" };
        var gates = input.Gates ?? [];
        var times = new[] { input.Entry }.Concat(gates).Append(input.Exit).ToArray();
        if (gates.Length is not (0 or 2) || times.Zip(times.Skip(1)).Any(pair => pair.First >= pair.Second))
            return new { status = "invalid_markers" };
        if (!logs.Exists) return new { status = "logs_unavailable" };
        try
        {
            var full = logs.GameLines(input.File, 1, input.Listener)
                .Select(l => l.Line).Where(l => l.Time >= input.Entry.UtcDateTime && l.Time <= input.Exit.UtcDateTime).ToArray();
            if (full.Length == 0) return new { status = "no_matching_log_evidence" };
            var hud = history?.HudReviewSamples(pilot, input) ?? [];
            var supplied = (input.Samples ?? []).Where(s => s.Time >= input.Entry && s.Time <= input.Exit &&
                (s.ArmorPct is >= 0 and <= 100 || s.HullPct is >= 0 and <= 100)).ToArray();
            var expectedPlan = gates.Length == 2 ? AbyssPlan.Repeat : AbyssPlan.Fresh;
            var available = scenarios.Where(s => s.Plan == expectedPlan && s.Sequence[0].Room.Id == input.Room
                && s.Roll == input.Roll && s.Run.Adverse == input.Adverse && s.Policy.BurstHeat == input.BurstHeat
                && s.Policy.DamageFirst == input.DamageFirst).ToArray();
            var plan = available.Length == 1 ? available[0] : null;
            var comparisons = new List<object>();
            var matched = 0;
            for (var i = 0; i < times.Length - 1; i++)
            {
                var seconds = (times[i + 1] - times[i]).TotalSeconds;
                var summary = GamelogAnalyzer.Analyze(full.Where(l => l.Time >= times[i].UtcDateTime &&
                    (i == times.Length - 2 ? l.Time <= times[i + 1].UtcDateTime : l.Time < times[i + 1].UtcDateTime)));
                var predicted = plan?.Run.Rooms.Count > i ? plan.Run.Rooms[i] : null;
                var names = predicted?.Encounter.Members.Select(m => m.Npc.Name.Split(" (")[0])
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var actors = summary.DamageTaken.ByCounterparty.Keys.Concat(summary.DamageDealt.ByCounterparty.Keys).Distinct().ToArray();
                var namesMatch = names is not null && actors.Length > 0 && actors.All(names.Contains) && names.All(n =>
                    actors.Contains(n, StringComparer.OrdinalIgnoreCase));
                var recorded = input.Rosters is { } rosters && rosters.Length == times.Length - 1 ? rosters[i] : null;
                var expectedRoster = predicted?.Encounter.Members.GroupBy(m => m.Npc.Id).OrderBy(g => g.Key)
                    .Select(g => new AbyssRosterSample(g.Key, g.Sum(m => m.Member.Count)));
                var match = recorded is not null && expectedRoster is not null &&
                    expectedRoster.SequenceEqual(recorded.OrderBy(r => r.TypeId));
                if (match) matched++;
                var actual = Math.Round(summary.DamageTaken.Total / seconds, 2);
                var expected = match ? Math.Round(predicted!.DamageReceived / Math.Max(.5, predicted.Elapsed), 2) : (double?)null;
                var roomHud = hud.Where(s => s.Time >= times[i] &&
                    (i == times.Length - 2 ? s.Time <= times[i + 1] : s.Time < times[i + 1])).ToArray();
                comparisons.Add(new { room = gates.Length == 2 ? i + 1 : (int?)null, elapsed_s = seconds,
                    observed_in_hp_s = actual, predicted_in_hp_s = expected, delta_hp_s = actual - expected,
                    predicted_s = match ? predicted!.Elapsed : (double?)null,
                    hud_coverage = hud.Length == 0 ? null : new
                    {
                        armor_samples = roomHud.Count(s => s.ArmorPct.HasValue), hull_samples = roomHud.Count(s => s.HullPct.HasValue),
                        observed_min_armor_pct = Minimum(roomHud.Select(s => s.ArmorPct)),
                        observed_min_hull_pct = Minimum(roomHud.Select(s => s.HullPct))
                    },
                    roster_match = match ? "ids_and_counts" : recorded is not null ? "unverified" : namesMatch ? "names_only" : "unverified" });
            }

            var samples = supplied.Concat(hud);
            static double? Minimum(IEnumerable<double?> values) => values.Where(v => v is >= 0 and <= 100).Min();
            var armor = Minimum(samples.Select(s => s.ArmorPct));
            var hull = Minimum(samples.Select(s => s.HullPct));
            return new { status = "reviewed", matched_rooms = matched, elapsed_s = (input.Exit - input.Entry).TotalSeconds,
                comparisons, observed_min_armor_pct = armor, observed_min_hull_pct = hull,
                hp_source = hud.Length > 0 ? supplied.Length > 0 ? "pilot_samples_and_abyss_hud" : AbyssHudJournal.Source
                    : supplied.Length > 0 ? "pilot_samples" : "unknown",
                gaps = gates.Length == 0 ? new[] { "room_markers", "roster_counts", "log_continuity" } :
                    ["roster_counts", "log_continuity"] };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new { status = "logs_unavailable" };
        }
    }
}
