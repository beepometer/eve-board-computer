using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EveBoardComputer.Computer;

/// <summary>
/// The structured event journal: every alert as one JSON line in events.jsonl, next to the
/// human-readable alerts.log. The recent list the tools, the tray, the web page and the MCP
/// resource read comes from here (the last <see cref="Keep"/> entries, loaded from the file at
/// start, so a restart does not forget them). <see cref="AlertBus"/> is the one writer and tells
/// the listeners (web stream, tray) about each entry once it is in.
/// </summary>
public sealed class AlertJournal
{
    public const string FileName = "events.jsonl";
    private const string RotatedFileName = "events.1.jsonl";

    /// <summary>Entries kept in memory (and read back from the file at start).</summary>
    public const int Keep = 300;

    /// <summary>Past this size the journal moves to events.1.jsonl (one older generation is kept).</summary>
    public const long RotateAt = 16 * 1024 * 1024;

    /// <summary>One line per alert: snake_case names, nulls left out, times in UTC.</summary>
    public static readonly JsonSerializerOptions LineJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string? _folder;
    private readonly object _lock = new();
    private readonly LinkedList<Alert> _recent = new();
    private bool _loaded;

    /// <param name="folder">The data folder; null keeps the journal in memory only (tests, demo).</param>
    public AlertJournal(string? folder) => _folder = folder;

    public string? Path => _folder is null ? null : System.IO.Path.Combine(_folder, FileName);

    /// <summary>Add an entry to memory, then write it to the file.</summary>
    public void Append(Alert alert)
    {
        lock (_lock)
        {
            EnsureLoaded();
            Remember(alert);
            Write(alert);
        }
    }

    /// <summary>The latest entries, oldest first.</summary>
    public List<Alert> Recent(int count, DateTime? since = null)
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _recent.Where(a => since is null || a.Time >= since).TakeLast(count).ToList();
        }
    }

    internal Alert? Find(Guid id)
    {
        if (Recent(Keep).Find(a => a.Id == id) is { } recent) return recent;
        if (_folder is null || Path is not { } path) return null;
        foreach (var file in new[] { path, System.IO.Path.Combine(_folder, RotatedFileName) })
        {
            try
            {
                if (ReadFile(file).FirstOrDefault(a => a.Id == id) is { } found) return found;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>Screenshots only: replace what is in memory (nothing is written).</summary>
    internal void ReplaceRecent(IEnumerable<Alert> alerts)
    {
        lock (_lock)
        {
            _loaded = true;
            _recent.Clear();
            foreach (var a in alerts) Remember(a);
        }
    }

    public static string ToLine(Alert alert) => JsonSerializer.Serialize(alert, LineJson);

    public static Alert? FromLine(string line)
    {
        try { return JsonSerializer.Deserialize<Alert>(line, LineJson); }
        catch (JsonException) { return null; }
    }

    /// <summary>Every entry in a journal file, oldest first (unreadable lines skipped).</summary>
    public static IEnumerable<Alert> ReadFile(string path)
    {
        if (!File.Exists(path)) yield break;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
            if (line.Length > 0 && FromLine(line) is { } a)
                yield return a;
    }

    private void Remember(Alert alert)
    {
        _recent.AddLast(alert);
        while (_recent.Count > Keep)
            _recent.RemoveFirst();
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        if (_folder is null || Path is not { } path) return;
        var active = ReadRecent(path, Keep);
        if (active.Count < Keep)
            foreach (var a in ReadRecent(System.IO.Path.Combine(_folder, RotatedFileName), Keep - active.Count))
                Remember(a);
        foreach (var a in active)
            Remember(a);
    }

    private static List<Alert> ReadRecent(string path, int count)
    {
        try
        {
            // Only the end matters: read the last part of a long journal
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const long tail = 512 * 1024;
            var skipFirst = stream.Length > tail;
            if (skipFirst) stream.Seek(-tail, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            if (skipFirst) reader.ReadLine(); // most likely cut in the middle
            var lines = new List<Alert>();
            while (reader.ReadLine() is { } line)
                if (line.Length > 0 && FromLine(line) is { } a)
                    lines.Add(a);
            if (skipFirst && lines.Count < count)
                return ReadFile(path).TakeLast(count).ToList();
            return lines.TakeLast(count).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private void Write(Alert alert)
    {
        if (_folder is null || Path is not { } path) return;
        Directory.CreateDirectory(_folder);
        var info = new FileInfo(path);
        if (info.Exists && info.Length > RotateAt)
            File.Move(path, System.IO.Path.Combine(_folder, RotatedFileName), overwrite: true);
        JsonLineAppend.Write(path, ToLine(alert));
    }
}
