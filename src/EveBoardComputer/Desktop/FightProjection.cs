using EveBoardComputer.Auth;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Desktop;

internal sealed record EncounterRow(string Id, string Time, string Pilot, string Ship, string System, string Outcome)
{
    internal static EncounterRow Build(TrustFeature.EncounterSummary row, IReadOnlyList<StoredCharacter> pilots) =>
        new(row.Id, EveTime.Stamp(row.At), PilotName(row.PilotId, row.Pilot, pilots), row.Ship ?? "—", row.System ?? "—", row.Outcome);

    internal static string PilotName(long? id, string? name, IReadOnlyList<StoredCharacter> pilots) =>
        name ?? pilots.FirstOrDefault(p => p.CharacterId == id)?.Name ?? "—";

    internal const int RowHeight = 25;
    internal const int HeaderHeight = 32;
    internal static int VisibleHeight(int count) => Math.Min(count, 3) * RowHeight;
}

internal sealed record FightMomentRow(string Time, string Text, string? Evidence);

internal sealed record FightProjection(string Source, Uri? Killmail, FightMomentRow[] Timeline, string[] Estimates)
{
    internal static FightProjection Build(FightReview fight)
    {
        var first = fight.Evidence?.Start ?? fight.Start;
        var source = Join([fight.KillmailOnly ? "Killmail only" : "Combat log", EveTime.PreciseStamp(first ?? fight.At), fight.Attackers]);
        var killmail = long.TryParse(fight.KillmailId, out var id) && id > 0
            ? new Uri($"https://zkillboard.com/kill/{id}/") : null;
        var timeline = fight.Timeline.Select(moment => new FightMomentRow(Time(moment.At), moment.Text,
            moment.Outcome is null or "fact" ? null : Join([moment.Outcome, moment.Evidence]))).ToArray();
        var estimates = new List<string>();
        if (fight.Estimate is { } est)
        {
            var metrics = new[] { est.Tank, est.IncomingDps is { } inc ? $"{inc:N0} incoming DPS" : null,
                est.OutgoingDps is { } outgoing ? $"{outgoing:N0} outgoing DPS" : null,
                est.TimeToHull is { } hull ? $"{hull:N0} s to hull" : null };
            if (metrics.Any(m => m is not null)) Add([Time(est.At), .. metrics]);
            Add([est.GrazedPercent is { } g ? $"{g}% weak hits" : null, est.MissedPercent is { } m ? $"{m}% missed" : null,
                est.Application == "tracking" ? "Tracking limited" : est.RangeKm is { } km ? $"~{km:0.#} km ({est.Application})" : null]);
            Add([est.CapEmptySeconds is { } cap ? $"{cap:0} s to empty" : null, est.NeutralizedGj is { } gj ? $"{gj:N0} GJ neutralized" : null]);
            Add([est.NpcCounts, est.NpcDamage]);
        }
        if (fight.Counterfactual is { } counter)
            estimates.Add(counter.StartsWith("Estimate: ", StringComparison.Ordinal) ? counter[10..] : counter);
        estimates.AddRange(fight.Duels.Select(duel => duel.Said));
        if (fight.Change is { } change) estimates.Add(change);
        return new(source, killmail, timeline, estimates.ToArray());

        string Time(DateTime at) => first is { } start ? EveTime.ElapsedSeconds(start, at) : EveTime.Clock(at);
        void Add(string?[] parts)
        {
            var text = Join(parts);
            if (text.Length > 0) estimates.Add(text);
        }
    }

    internal static string DebriefMeta(BoardResultView saved) =>
        Join([saved.Result.Actor, EveTime.Stamp(saved.Result.SavedAt.UtcDateTime), saved.Label]);

    private static string Join(IEnumerable<string?> parts) => string.Join(" · ", parts.OfType<string>());
}
