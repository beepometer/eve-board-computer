using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>
/// How often each intel-channel reporter's reports turn out true (flight assistant phase B). A
/// report of hostiles in a system waits <see cref="Window"/>: it is confirmed by a player kill in
/// that system on the killfeed (from five minutes before the report to the end of the window), or
/// by another reporter naming the same system in that time (both are confirmed then); otherwise it
/// counts as half a miss (a hostile can pass through without killing anyone). Per reporter that is
/// a Beta posterior: (confirmed + k·m) / (confirmed + missed + k), with k = <see cref="PriorStrength"/>
/// pseudo-reports at the channel-wide mean m, so a new name starts at the mean and moves away
/// from it only with evidence; old evidence halves every <see cref="HalfLifeDays"/> days.
/// Kept in intel-reporters.json in the data folder: names as written in chat, on this PC only.
/// </summary>
public sealed class ReporterReliability
{
    public const string FileName = "intel-reporters.json";

    /// <summary>How long a report waits for confirmation.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <summary>Kills reach zKillboard's feed late: a report is closed this long after its window.</summary>
    public static readonly TimeSpan FeedLag = TimeSpan.FromMinutes(10);

    /// <summary>A kill this long before the report still confirms it (the report was about the gang that killed).</summary>
    public static readonly TimeSpan Before = TimeSpan.FromMinutes(5);

    public const double PriorStrength = 4, StartMean = 0.6, MissWeight = 0.5, HalfLifeDays = 28;

    public sealed class Record
    {
        public double Confirmed { get; set; }
        public double Missed { get; set; }
        public int Reports { get; set; }
        public DateTime Updated { get; set; }
        public DateTime LastReport { get; set; }
    }

    private sealed record Pending(string Reporter, long System, DateTime At);

    public sealed record Row(string Reporter, int Reports, double Confirmed, double Missed, double Reliability, DateTime LastReport);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = false };

    private readonly string? _path;
    private readonly object _lock = new();
    private Dictionary<string, Record> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Pending> _pending = [];
    private readonly Dictionary<long, DateTime> _recentKills = [];
    private readonly Dictionary<(string Reporter, long System), DateTime> _recentReports = [];
    private bool _loaded;

    /// <param name="folder">The data folder; null keeps everything in memory (tests, demo).</param>
    public ReporterReliability(string? folder) => _path = folder is null ? null : Path.Combine(folder, FileName);

    public string? FilePath => _path;

    private static double Decay(DateTime from, DateTime now) => from == default || now <= from ? 1 : Math.Pow(0.5, (now - from).TotalDays / HalfLifeDays);

    /// <summary>The channel-wide mean (itself pulled toward <see cref="StartMean"/>).</summary>
    public double Mean(DateTime now)
    {
        lock (_lock)
        {
            Load();
            double c = 0, n = 0;
            foreach (var r in _records.Values)
            {
                var f = Decay(r.Updated, now);
                c += r.Confirmed * f;
                n += (r.Confirmed + r.Missed) * f;
            }
            return (c + PriorStrength * StartMean) / (n + PriorStrength);
        }
    }

    /// <summary>The reporter's reliability now, 0-1 (the mean for a name never seen).</summary>
    public double Reliability(string reporter, DateTime now)
    {
        var mean = Mean(now);
        lock (_lock)
        {
            if (!_records.TryGetValue(reporter.Trim(), out var r)) return Math.Round(mean, 2);
            var f = Decay(r.Updated, now);
            return Math.Round((r.Confirmed * f + PriorStrength * mean) / ((r.Confirmed + r.Missed) * f + PriorStrength), 2);
        }
    }

    /// <summary>Resolved reports (confirmed plus missed, decayed) for a reporter.</summary>
    public double Evidence(string reporter, DateTime now)
    {
        lock (_lock)
        {
            Load();
            return _records.TryGetValue(reporter.Trim(), out var r) ? (r.Confirmed + r.Missed) * Decay(r.Updated, now) : 0;
        }
    }

    /// <summary>
    /// A report of hostiles in a system. Returns the reporter's reliability as it stood before this
    /// report (the confidence the alert carries). Another reporter's open report on the same system
    /// is confirmed by it, and so is this one; a repeat by the same reporter adds nothing.
    /// </summary>
    public double Report(string reporter, long systemId, DateTime now)
    {
        reporter = reporter.Trim();
        var confidence = Reliability(reporter, now);
        lock (_lock)
        {
            Load();
            PruneKills(now);
            foreach (var old in _recentReports.Where(kv => now - kv.Value >= Window).Select(kv => kv.Key).ToList())
                _recentReports.Remove(old);
            var key = (reporter.ToUpperInvariant(), systemId);
            if (_recentReports.TryGetValue(key, out var previous) && now - previous < Window)
                return confidence;
            _recentReports[key] = now;
            var record = Get(reporter, now);
            record.Reports++;
            record.LastReport = now;
            var others = _pending.Where(p => p.System == systemId && !p.Reporter.Equals(reporter, StringComparison.OrdinalIgnoreCase) && now - p.At < Window).ToList();
            if (others.Count > 0 || (_recentKills.TryGetValue(systemId, out var kill) && kill >= now - Before && kill <= now))
            {
                foreach (var p in others) Resolve(p, true, now);
                record.Confirmed += 1;
            }
            else
                _pending.Add(new Pending(reporter, systemId, now));
            Save(now);
            return confidence;
        }
    }

    /// <summary>A player kill (from the killfeed): confirms the open reports on its system.</summary>
    public void Kill(long systemId, DateTime killTime, DateTime now)
    {
        lock (_lock)
        {
            PruneKills(now);
            if (killTime >= now - Before && killTime <= now
                && (!_recentKills.TryGetValue(systemId, out var latest) || killTime > latest))
                _recentKills[systemId] = killTime;
            var hits = _pending.Where(p => p.System == systemId && killTime >= p.At - Before && killTime <= p.At + Window).ToList();
            if (hits.Count == 0) return;
            foreach (var p in hits) Resolve(p, true, now);
            Save(now);
        }
    }

    /// <summary>Close the reports whose window (and the feed's lag) is over: half a miss each.</summary>
    public void Expire(DateTime now)
    {
        lock (_lock)
        {
            PruneKills(now);
            var old = _pending.Where(p => now - p.At > Window + FeedLag).ToList();
            if (old.Count == 0) return;
            foreach (var p in old) Resolve(p, false, now);
            Save(now);
        }
    }

    private void PruneKills(DateTime now)
    {
        foreach (var old in _recentKills.Where(kv => kv.Value < now - Before).Select(kv => kv.Key).ToList())
            _recentKills.Remove(old);
    }

    /// <summary>Open reports waiting for confirmation.</summary>
    public int Open
    {
        get { lock (_lock) return _pending.Count; }
    }

    /// <summary>The reporters, most reports first.</summary>
    public List<Row> Rows(DateTime now, int count = 30)
    {
        List<(string Name, Record R)> all;
        lock (_lock)
        {
            Load();
            all = _records.Select(kv => (kv.Key, kv.Value)).ToList();
        }
        return all.OrderByDescending(x => x.R.Reports).ThenByDescending(x => x.R.LastReport).Take(count)
            .Select(x =>
            {
                var f = Decay(x.R.Updated, now);
                return new Row(x.Name, x.R.Reports, Math.Round(x.R.Confirmed * f, 1), Math.Round(x.R.Missed * f, 1), Reliability(x.Name, now), x.R.LastReport);
            }).ToList();
    }

    private void Resolve(Pending p, bool confirmed, DateTime now)
    {
        _pending.Remove(p);
        var r = Get(p.Reporter, now);
        if (confirmed) r.Confirmed += 1;
        else r.Missed += MissWeight;
    }

    /// <summary>The reporter's record with its evidence decayed to now.</summary>
    private Record Get(string reporter, DateTime now)
    {
        if (!_records.TryGetValue(reporter, out var r)) _records[reporter] = r = new Record { Updated = now };
        var f = Decay(r.Updated, now);
        r.Confirmed *= f;
        r.Missed *= f;
        r.Updated = now;
        return r;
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
            foreach (var old in _records.Where(kv => kv.Value.LastReport != default && kv.Value.LastReport < now.AddYears(-1)).Select(kv => kv.Key).ToList())
                _records.Remove(old);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = $"{_path}.{Environment.ProcessId}.tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(_records, Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort, like the journal */ }
    }
}
