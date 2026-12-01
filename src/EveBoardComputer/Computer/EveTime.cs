using System.Globalization;

namespace EveBoardComputer.Computer;

internal static class EveTime
{
    internal static DateTime Utc(DateTime at) => at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at;

    internal static string Clock(DateTime at) => Utc(at).ToString("HH:mm", CultureInfo.InvariantCulture);
    internal static string Stamp(DateTime at) => Utc(at).ToString("MMM d, HH:mm", CultureInfo.CurrentCulture);
    internal static string PreciseStamp(DateTime at) => Utc(at).ToString("MMM d, HH:mm:ss 'UTC'", CultureInfo.CurrentCulture);

    internal static string ElapsedSeconds(DateTime start, DateTime at)
        => (Utc(at) - Utc(start)).TotalSeconds.ToString("+0;-0;+0", CultureInfo.InvariantCulture) + "s";

    internal static string RelativeDeadline(DateTime at, DateTime now)
    {
        var span = Utc(at) - Utc(now);
        if (span == TimeSpan.Zero) return "Now";
        var age = span.Duration();
        var value = age.TotalDays >= 1 ? $"{(int)age.TotalDays}d {age.Hours}h"
            : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h {age.Minutes}m"
            : age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes}m" : "<1m";
        return span > TimeSpan.Zero ? $"in {value}" : $"{value} ago";
    }

    internal static string Age(DateTime at, DateTime now)
    {
        var elapsed = Utc(now) - Utc(at);
        return elapsed.TotalMinutes < 1 ? "just now"
            : elapsed.TotalHours < 1 ? $"{(int)elapsed.TotalMinutes:N0} min ago"
            : elapsed.TotalDays < 1 ? $"{(int)elapsed.TotalHours:N0} h ago"
            : $"{(int)elapsed.TotalDays:N0} d ago";
    }
}
