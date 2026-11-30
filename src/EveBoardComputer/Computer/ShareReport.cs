using System.Globalization;

namespace EveBoardComputer.Computer;

[Flags]
internal enum FightShareFields { None = 0, Pilot = 1, Ship = 2, Location = 4 }

internal sealed record ShareReport(string Title, string Utc, string? Pilot, string? Ship, string? Location, IReadOnlyList<string> Lines)
{
    internal static string Stamp(DateTime at) => EveTime.Utc(at).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    internal string Text(bool pilot = false, bool ship = false, bool location = false) => string.Join('\n',
        new[] { $"{Title} · {Utc}", pilot && Pilot is not null ? $"Pilot: {Pilot}" : null,
            ship && Ship is not null ? $"Ship: {Ship}" : null, location && Location is not null ? $"Location: {Location}" : null }
            .OfType<string>().Concat(Lines));

    internal string Text(FightShareFields fields) =>
        Text(fields.HasFlag(FightShareFields.Pilot), fields.HasFlag(FightShareFields.Ship), fields.HasFlag(FightShareFields.Location));

    internal static ShareReport Fight(FightReview review)
    {
        var outcome = review.Outcome.ToLowerInvariant() switch
        {
            "jumped out" => "Jumped out", "docked" => "Docked", "ship lost" => "Ship lost", _ => "Combat ended"
        };
        var lines = new List<string> { review.KillmailOnly ? "Ship lost · Killmail only" : outcome };
        if (review.DamageTaken is { } incoming && review.DamageDealt is { } outgoing)
            lines.Add(FormattableString.Invariant($"Logged damage: {incoming:N0} in / {outgoing:N0} out"));
        if (review.Evidence is { } evidence)
        {
            foreach (var group in evidence.Markers.OrderBy(m => m.At).GroupBy(m => m.Kind))
            {
                var first = group.First();
                var start = Moment(first.At);
                var end = first.Until is { } until && until > first.At ? Moment(until) : start;
                var stamp = start == end ? start : $"{start}–{end}";
                lines.Add($"{stamp} · {first.Label}{(group.Count() > 1 ? $" (+{group.Count() - 1} more)" : "")}");
            }
        }
        return new("Fight", Stamp(review.At), Clean(review.Pilot), Clean(review.Ship), Clean(review.System), lines);

        string Moment(DateTime at) => EveTime.Utc(at).Date != EveTime.Utc(review.At).Date
            ? EveTime.Utc(at).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : EveTime.Clock(at);
    }

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null
        : string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
}
