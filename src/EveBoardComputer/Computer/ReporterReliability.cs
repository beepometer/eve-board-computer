using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>Local counts of intel reports, repeats, and nearby-in-time player kills.</summary>
public sealed class ReporterReliability
{
    public const string FileName = "intel-reporters.json";

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan FeedLag = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Before = TimeSpan.FromMinutes(5);

    public sealed class Record
    {
        public int Reports { get; set; }
        public int Repeats { get; set; }
        public int KillMatches { get; set; }
        public int Unverified { get; set; }
        public int NoCoverage { get; set; }
        public DateTime LastReport { get; set; }
    }

    private sealed record Pending(string Reporter, long System, DateTime At, bool FeedEnabled, bool Matched = false);

    public sealed record Row(string Reporter, int Reports, int Repeats, int KillMatches, int Unverified, int NoCoverage, DateTime LastReport);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = false };

    private readonly string? _path;
    private readonly object _lock = new();
    private Dictionary<string, Record> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Pending> _pending = [];
    private readonly Dictionary<long, DateTime> _recentKills = [];
    private bool _loaded;

    /// <param name="folder">The data folder; null keeps everything in memory (tests, demo).</param>
    public ReporterReliability(string? folder) => _path = folder is null ? null : Path.Combine(folder, FileName);

    public string? FilePath => _path;

    /// <summary>Count repeats separately from reports eligible for a kill match.</summary>
    public void Report(string reporter, long systemId, DateTime now, bool feedEnabled)
    {
        reporter = reporter.Trim();
        lock (_lock)
        {
            Load();
            PruneKills(now);
            if (!_records.TryGetValue(reporter, out var record)) _records[reporter] = record = new Record();
            var recent = _pending.Where(p => p.System == systemId && now - p.At < Window).ToList();
            if (recent.Count > 0) record.Repeats++;
            if (!recent.Any(p => p.Reporter.Equals(reporter, StringComparison.OrdinalIgnoreCase)))
            {
                record.Reports++;
                var matched = _recentKills.TryGetValue(systemId, out var kill) && kill >= now - Before && kill <= now;
                if (matched) record.KillMatches++;
                _pending.Add(new Pending(reporter, systemId, now, feedEnabled, matched));
            }
            record.LastReport = now;
            Save(now);
        }
    }

    /// <summary>Match each qualifying report to player-kill evidence at most once.</summary>
    public void Kill(long systemId, DateTime killTime, DateTime now)
    {
        lock (_lock)
        {
            PruneKills(now);
            if (killTime >= now - Before && killTime <= now
                && (!_recentKills.TryGetValue(systemId, out var latest) || killTime > latest))
                _recentKills[systemId] = killTime;
            var changed = false;
            for (var i = 0; i < _pending.Count; i++)
            {
                var p = _pending[i];
                if (p.Matched || p.System != systemId || killTime < p.At - Before || killTime > p.At + Window) continue;
                _records[p.Reporter].KillMatches++;
                _pending[i] = p with { Matched = true };
                changed = true;
            }
            if (changed) Save(now);
        }
    }

    /// <summary>Close reports after the observation window and feed lag.</summary>
    public void Expire(DateTime now, bool feedEnabled, Func<long, DateTime, DateTime, bool> covers)
    {
        lock (_lock)
        {
            var changed = false;
            for (var i = _pending.Count - 1; i >= 0; i--)
            {
                var p = _pending[i];
                var covered = p.FeedEnabled && feedEnabled;
                if (now - p.At <= Window + FeedLag)
                {
                    if (!covered) _pending[i] = p with { FeedEnabled = false };
                    continue;
                }
                _pending.RemoveAt(i);
                if (p.Matched) continue;
                var record = _records[p.Reporter];
                if (covered && covers(p.System, p.At - Before, p.At + Window)) record.Unverified++;
                else record.NoCoverage++;
                changed = true;
            }
            if (changed) Save(now);
        }
    }

    private void PruneKills(DateTime now)
    {
        foreach (var id in _recentKills.Where(kv => kv.Value < now - Before).Select(kv => kv.Key).ToList())
            _recentKills.Remove(id);
    }

    public int Open
    {
        get { lock (_lock) return _pending.Count(p => !p.Matched); }
    }

    public List<Row> Rows(int count = 30)
    {
        lock (_lock)
        {
            Load();
            return _records.OrderByDescending(kv => kv.Value.Reports).ThenByDescending(kv => kv.Value.LastReport).Take(count)
                .Select(kv => new Row(kv.Key, kv.Value.Reports, kv.Value.Repeats, kv.Value.KillMatches,
                    kv.Value.Unverified, kv.Value.NoCoverage, kv.Value.LastReport)).ToList();
        }
    }

    private void Load()
    {
        if (_loaded) return;
        _loaded = true;
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            if (JsonSerializer.Deserialize<Dictionary<string, Record>>(File.ReadAllBytes(_path), Json) is { } saved)
                _records = new Dictionary<string, Record>(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { /* start afresh */ }
    }

    private void Save(DateTime now)
    {
        if (_path is null) return;
        try
        {
            // Names not heard from in a year go
            foreach (var old in _records.Where(kv => kv.Value.LastReport != default && kv.Value.LastReport < now.AddYears(-1)
                && !_pending.Any(p => p.Reporter.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))).Select(kv => kv.Key).ToList())
                _records.Remove(old);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = $"{_path}.{Environment.ProcessId}.tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(_records, Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort, like the journal */ }
    }
}
