using System.Globalization;
using System.Text;

namespace EveBoardComputer.Services;

/// <summary>
/// One place for how numbers read in tool output and speech: ISK amounts, durations, Roman
/// numerals (skill levels, planets). Invariant culture, so a German Windows still says "1.5B".
/// </summary>
public static class Format
{
    /// <summary>Numeric ISK at currency precision, without floating point noise.</summary>
    public static double IskAmount(double value) => Math.Round(value, 2);
    public static double? IskAmount(double? value) => value is { } amount ? IskAmount(amount) : null;
    public static decimal? IskAmount(decimal? value) => value is { } amount ? Math.Round(amount, 2) : null;

    /// <summary>Short ISK: 1.25B, 3.4M, 120k, 950.</summary>
    public static string Isk(double v) => Math.Abs(v) switch
    {
        >= 1e9 => (v / 1e9).ToString("0.##", CultureInfo.InvariantCulture) + "B",
        >= 1e6 => (v / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1e3 => (v / 1e3).ToString("0", CultureInfo.InvariantCulture) + "k",
        _ => v.ToString("0", CultureInfo.InvariantCulture)
    };

    /// <summary>ISK for reading aloud: "1.25 billion ISK", "3.4 million ISK", "120 thousand ISK".</summary>
    public static string IskWords(double v) => Math.Abs(v) switch
    {
        >= 1e9 => (v / 1e9).ToString("0.##", CultureInfo.InvariantCulture) + " billion ISK",
        >= 1e6 => (v / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + " million ISK",
        _ => (v / 1e3).ToString("0", CultureInfo.InvariantCulture) + " thousand ISK"
    };

    /// <summary>A whole number with thousands separators: 1,234,567.</summary>
    public static string Number(double v) => v.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>A training or build time in minutes as "3d 4h", "2h 15m" or "7m" (anything above zero is at least 1m).</summary>
    public static string Duration(double minutes)
    {
        if (minutes <= 0)
            return "0m";
        var t = TimeSpan.FromMinutes(minutes);
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
            : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
            : $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))}m";
    }

    /// <summary>A Roman numeral (skill level V, planet VII); zero and negatives stay digits.</summary>
    public static string Roman(long n)
    {
        if (n <= 0)
            return n.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        foreach (var (value, numeral) in Numerals)
            while (n >= value) { sb.Append(numeral); n -= value; }
        return sb.ToString();
    }

    private static readonly (int Value, string Numeral)[] Numerals =
        [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
}
