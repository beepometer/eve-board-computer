using System.Globalization;
using System.Text.RegularExpressions;

namespace EveBoardComputer.Services;

/// <summary>
/// Reads a Directional Scanner copy-paste: "Type ID&lt;TAB&gt;Name&lt;TAB&gt;Type&lt;TAB&gt;Distance" (current client)
/// or "Name&lt;TAB&gt;Type&lt;TAB&gt;Distance". Used by eve_dscan and the clipboard watcher's scan memory.
/// </summary>
public static partial class DScanParser
{
    public const double KmPerAu = 149_597_870.7;

    /// <summary>One line of a scan; <see cref="Km"/> is null for "-" (off-grid without distance) or unreadable.</summary>
    public sealed record Entry(string Name, string Type, double? Km, long? TypeId = null);

    public static List<Entry> Parse(string text)
    {
        var entries = new List<Entry>();
        foreach (var line in text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = line.Split('\t');
            long? typeId = cols.Length >= 4 && long.TryParse(cols[0], out var id) ? id : null;
            var off = typeId.HasValue ? 1 : 0;
            if (cols.Length < off + 2) continue;
            entries.Add(new Entry(cols[off].Trim(), cols[off + 1].Trim(),
                cols.Length > off + 2 ? ParseDistance(cols[off + 2]) : null, typeId));
        }
        return entries;
    }

    /// <summary>"1.2 AU", "12,345 km", "800 m" (commas or spaces as thousands separators) → km.</summary>
    public static double? ParseDistance(string text)
    {
        var t = text.Trim().Replace(' ', ' '); // the client groups digits with a no-break space
        if (t is "" or "-") return null;
        var m = Distance().Match(t);
        if (!m.Success) return null;
        if (!double.TryParse(m.Groups[1].Value.Replace(",", "").Replace(" ", ""), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            return null;
        return m.Groups[2].Value.ToUpperInvariant() switch
        {
            "AU" => number * KmPerAu,
            "KM" => number,
            "M" => number / 1000,
            _ => null
        };
    }

    [GeneratedRegex(@"^([\d,\. ]+)\s*(AU|km|m)$", RegexOptions.IgnoreCase)]
    private static partial Regex Distance();
}
