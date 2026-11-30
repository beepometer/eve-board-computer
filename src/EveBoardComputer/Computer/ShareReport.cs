using System.Globalization;

namespace EveBoardComputer.Computer;

internal sealed record ShareReport(string Title, string Utc, string? Pilot, string? Ship, string? Location, IReadOnlyList<string> Lines)
{
    internal static string Stamp(DateTime at) => UtcTime(at).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
    private static DateTime UtcTime(DateTime at) => at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at;

    internal string Text(bool pilot = false, bool ship = false, bool location = false) => string.Join('\n',
        new[] { $"{Title} · {Utc}", pilot && Pilot is not null ? $"Pilot: {Pilot}" : null,
            ship && Ship is not null ? $"Ship: {Ship}" : null, location && Location is not null ? $"Location: {Location}" : null }
            .OfType<string>().Concat(Lines));

    internal string ScanPrompt() => "Review this EVE Online scan. Summarize the copied evidence and the main threat. Flag missing context.\n\n"
        + Text(pilot: true, ship: true, location: true);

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
                var stamp = first.Until is { } end && end > first.At ? $"{Moment(first.At)}–{Moment(end)}" : Moment(first.At);
                lines.Add($"{stamp} · {first.Label}{(group.Count() > 1 ? $" (+{group.Count() - 1} more)" : "")}");
            }
        }
        return new("Fight", Stamp(review.At), Clean(review.Pilot), Clean(review.Ship), Clean(review.System), lines);

        string Moment(DateTime at) => UtcTime(at).Date != UtcTime(review.At).Date ? Stamp(at)
            : UtcTime(at).ToString("HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
    }

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null
        : string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
}
