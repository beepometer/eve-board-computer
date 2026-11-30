using System.Globalization;

namespace EveBoardComputer.Computer;

internal static class EveTime
{
    internal static DateTime Utc(DateTime at) => at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at;

    internal static string Clock(DateTime at) => Utc(at).ToString("HH:mm", CultureInfo.InvariantCulture);
    internal static string Stamp(DateTime at) => Utc(at).ToString("MMM d, HH:mm", CultureInfo.CurrentCulture);

    internal static string Age(DateTime at, DateTime now)
    {
        var elapsed = Utc(now) - Utc(at);
        return elapsed.TotalMinutes < 1 ? "just now"
            : elapsed.TotalHours < 1 ? $"{(int)elapsed.TotalMinutes:N0} min ago"
            : elapsed.TotalDays < 1 ? $"{(int)elapsed.TotalHours:N0} h ago"
            : $"{(int)elapsed.TotalDays:N0} d ago";
    }
}
