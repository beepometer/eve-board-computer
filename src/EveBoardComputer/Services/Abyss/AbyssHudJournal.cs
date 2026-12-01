using System.Globalization;
using System.Text.Json;
using EveBoardComputer.Services.Abyss.Hud;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssHudFrameInfo(int ClientWidth, int ClientHeight, HudRect? Region, uint Dpi);

internal sealed record AbyssHudTick(long Sequence, DateTimeOffset At, double ElapsedMs, string Quality,
    double CaptureMs, double ParseMs, Guid? ProfileRevision, int? ProfileVersion, AbyssHudFrameInfo? Frame,
    HudReading<double>? ShieldPct = null, HudReading<double>? ArmorPct = null, HudReading<double>? HullPct = null,
    HudReading<double>? CapacitorPct = null, HudReading<double>? SpeedMps = null)
{
    public string Kind => "tick";

    internal AbyssReportSample? ReportSample()
        => ShieldPct is null && ArmorPct is null && HullPct is null && CapacitorPct is null && SpeedMps is null
            ? null : new(At, ShieldPct?.Value, ArmorPct?.Value, HullPct?.Value, CapacitorPct?.Value, SpeedMps?.Value,
                Source: AbyssHudJournal.Source);
}

internal sealed class AbyssHudJournal : IDisposable
{
    internal const string Source = "abyss_hud";
    internal const double CadenceMs = 2500;
    private const int MaxBytes = 512 * 1024;
    private const int RetainedPerPilot = 32;
    private static readonly JsonSerializerOptions Wire = new(CompactJson.Options) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly StreamWriter _writer;

    private AbyssHudJournal(FileStream stream, AbyssHudTick[] ticks)
    {
        _writer = new(stream);
        Previous = ticks;
        Sequence = ticks.LastOrDefault()?.Sequence ?? 0;
    }

    internal AbyssHudTick[] Previous { get; }
    internal long Sequence { get; private set; }

    internal static AbyssHudJournal Open(string folder, AbyssHudRunKey key, DateTimeOffset now)
    {
        Directory.CreateDirectory(key.DirectoryIn(folder));
        var path = key.PathIn(folder);
        // Discard only the trailing partial line left by an interrupted write.
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        try
        {
            var lines = Read(stream);
            stream.SetLength(lines.Length);
            stream.Position = lines.Length;
            var ticks = lines.Rows.Select(Tick).OfType<AbyssHudTick>().ToArray();
            var journal = new AbyssHudJournal(stream, ticks);
            if (lines.Length == 0)
                journal.Write(new { kind = "meta", version = 1, pilotId = key.Pilot, runStartUtc = key.Start,
                    cadenceMs = CadenceMs, source = Source, hpUnits = "percent", speedUnits = "m/s",
                    methods = new { health = "classic_arc", capacitor = "classic_cells", speed = "windows_ocr" },
                    stopwatchFrequency = System.Diagnostics.Stopwatch.Frequency });
            else
                journal.Write(new { kind = "resume", at = now, downtimeMs = ticks.LastOrDefault() is { } previous
                    ? Math.Max(0, (now - previous.At).TotalMilliseconds) : (double?)null });
            return journal;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal void Append(AbyssHudTick tick)
    {
        Write(tick);
        Sequence = tick.Sequence;
    }

    internal void End(DateTimeOffset at, string reason) => Write(new { kind = "stop", at, reason });

    internal void Flush() => _writer.Flush();

    private void Write<T>(T item)
    {
        var row = JsonSerializer.Serialize(item, Wire);
        // Leave room for the buffered rows as well as the one being appended.
        if (_writer.BaseStream.Position >= MaxBytes - 16 * 1024)
            throw new IOException("Abyss HUD sidecar is full.");
        _writer.WriteLine(row);
    }

    internal static IEnumerable<AbyssHudRunKey> Retained(string folder)
    {
        var root = AbyssHudRunKey.Root(folder);
        if (!Directory.Exists(root)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!long.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pilot) || pilot <= 0)
                continue;
            foreach (var key in Existing(directory, pilot))
                yield return key;
        }
    }

    internal static AbyssHudRunKey[] Retain(string folder, AbyssHudRunKey active)
    {
        var expired = Existing(active.DirectoryIn(folder), active.Pilot).Where(key => key != active)
            .OrderByDescending(key => key.Start).Skip(RetainedPerPilot - 1).ToArray();
        foreach (var key in expired) File.Delete(key.PathIn(folder));
        return expired;
    }

    private static IEnumerable<AbyssHudRunKey> Existing(string directory, long pilot)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl"))
            if (long.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
                ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
                yield return new(pilot, new(ticks, DateTimeKind.Utc));
    }

    internal static AbyssHudTick[] Clip(string folder, AbyssHudRunKey key, DateTime end)
    {
        var path = key.PathIn(folder);
        if (!File.Exists(path)) return [];
        (int Length, string[] Rows) lines;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            lines = Read(stream);
        var rows = lines.Rows.Select(row => (Row: row, Tick: Tick(row))).ToArray();
        var retained = rows.Where(row => row.Tick is not { } tick || tick.At.UtcDateTime >= key.Start &&
            tick.At.UtcDateTime <= end).ToArray();
        if (retained.Length != rows.Length)
        {
            var temporary = path + ".tmp";
            try
            {
                File.WriteAllLines(temporary, retained.Select(row => row.Row));
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        return retained.Select(row => row.Tick).OfType<AbyssHudTick>().ToArray();
    }

    private static (int Length, string[] Rows) Read(FileStream stream)
    {
        if (stream.Length > MaxBytes) throw new IOException("Abyss HUD sidecar is full.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        int length = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        var rows = System.Text.Encoding.UTF8.GetString(bytes, 0, length)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(row => row.TrimEnd('\r')).ToArray();
        return (length, rows);
    }

    private static AbyssHudTick? Tick(string row)
    {
        try
        {
            using var doc = JsonDocument.Parse(row);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("kind", out var kind) &&
                kind.ValueKind == JsonValueKind.String && kind.GetString() == "tick"
                ? root.Deserialize<AbyssHudTick>(Wire) : null;
        }
        catch (JsonException) { return null; }
    }

    public void Dispose() => _writer.Dispose();
}
