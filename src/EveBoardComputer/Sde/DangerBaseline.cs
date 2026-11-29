using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace EveBoardComputer.Sde;

/// <summary>
/// How dangerous a system normally is at each hour of the day, from the kill dump in CCP's
/// Monthly Economic Report (every ship loss in New Eden that month: ~765,000 rows). Lets the
/// board computer say "three times hotter than usual for this hour" instead of a bare count.
/// Stored compactly as ship losses per system per UTC hour (capsules excluded, as ESI's
/// hourly ship_kills counts them separately).
/// </summary>
public sealed class DangerBaseline
{
    public const long CapsuleTypeId = 670;

    public string Month { get; init; } = "";
    public int Days { get; init; }
    /// <summary>System → ship losses per UTC hour of day (24 values) over the month.</summary>
    public Dictionary<long, int[]> Systems { get; init; } = [];

    public static string FilePath => Path.Combine(DataPaths.Root, "danger-baseline.json");

    /// <summary>Expected ship losses in this system during one hour starting at <paramref name="hourUtc"/>.</summary>
    public double Expected(long systemId, int hourUtc)
        => Days > 0 && Systems.TryGetValue(systemId, out var h) ? (double)h[Math.Clamp(hourUtc, 0, 23)] / Days : 0;

    public int MonthTotal(long systemId) => Systems.TryGetValue(systemId, out var h) ? h.Sum() : 0;

    /// <summary>
    /// A short judgement of the live hourly count against the norm, or null when unremarkable.
    /// Needs at least 3 live kills so one stray loss in a quiet system doesn't raise alarms.
    /// </summary>
    public string? Compare(long systemId, long liveShipKills, int hourUtc)
    {
        if (liveShipKills < 3) return null;
        var expected = Expected(systemId, hourUtc);
        var ratio = liveShipKills / Math.Max(expected, 0.34);
        return ratio >= 3 ? $"{Math.Round(ratio):0} times its usual for this hour"
            : ratio >= 1.8 ? "busier than usual for this hour"
            : null;
    }

    /// <summary>Quietest and busiest UTC hours (for planning a trip or a ratting session).</summary>
    public (int Quietest, int Busiest)? Hours(long systemId)
    {
        if (!Systems.TryGetValue(systemId, out var h) || h.Sum() == 0) return null;
        var quiet = Enumerable.Range(0, 24).MinBy(i => h[i] + h[(i + 1) % 24]);
        var busy = Enumerable.Range(0, 24).MaxBy(i => h[i] + h[(i + 1) % 24]);
        return (quiet, busy);
    }

    private static DangerBaseline? _cached;
    private static DateTime _stamp;
    private static readonly object Gate = new();

    public static DangerBaseline? Load()
    {
        var path = FilePath;
        if (!File.Exists(path)) return null;
        var stamp = File.GetLastWriteTimeUtc(path);
        lock (Gate)
        {
            if (_cached is not null && _stamp == stamp) return _cached;
            try
            {
                _cached = JsonSerializer.Deserialize<DangerBaseline>(File.ReadAllBytes(path));
                _stamp = stamp;
            }
            catch (JsonException) { _cached = null; }
            return _cached;
        }
    }

    /// <summary>Build from a MER zip (streams the kill dump; nothing large is kept in memory).</summary>
    public static DangerBaseline FromMerZip(string zipPath, string month)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("kill_dump.csv", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("The economic report has no kill_dump.csv.");
        using var reader = new StreamReader(entry.Open());
        return FromCsv(reader, month);
    }

    internal static DangerBaseline FromCsv(TextReader reader, string month)
    {
        var header = reader.ReadLine()?.Split(',') ?? throw new InvalidDataException("Empty kill dump.");
        int Col(string name) => Array.FindIndex(header, h => h.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) is var i and >= 0
            ? i : throw new InvalidDataException($"Kill dump has no {name} column.");
        int time = Col("kill_datetime"), system = Col("kill_solarsystem_id"), victim = Col("victim_ship_type_id");
        var systems = new Dictionary<long, int[]>();
        var days = new HashSet<DateOnly>();
        while (reader.ReadLine() is { } line)
        {
            var c = line.Split(',');
            if (c.Length <= Math.Max(time, Math.Max(system, victim))) continue;
            if (!DateTime.TryParse(c[time], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) continue;
            days.Add(DateOnly.FromDateTime(t));
            if (!long.TryParse(c[system], out var sys) || long.TryParse(c[victim], out var ship) && ship == CapsuleTypeId) continue;
            if (!systems.TryGetValue(sys, out var hours)) systems[sys] = hours = new int[24];
            hours[t.Hour]++;
        }
        return new DangerBaseline { Month = month, Days = Math.Max(days.Count, 1), Systems = systems };
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
