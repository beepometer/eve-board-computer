using System.Globalization;
using System.Text.Json;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>
/// How busy one system usually is at each hour of the week (flight assistant phase B): kills per
/// hour in 168 buckets (Sunday 00:00 UTC first), smoothed from zKillboard's activity heatmap for
/// the system. It is the prior the threat field starts from ("a camp is likelier where people
/// usually die at this hour") and what route danger means by "usually busy at this hour".
/// </summary>
public sealed class HazardProfile
{
    public const int Buckets = 168;

    /// <summary>
    /// The span zKillboard's heatmap covers. Not stated by the API: in November 2026 the heatmap
    /// totals matched the last three monthly kill counts (Amamake: 31,494 against 32,173), so about 90 days.
    /// </summary>
    public const double WindowWeeks = 90 / 7.0;

    /// <summary>Kills per hour that count as an ordinary low-sec hour: the prior's neutral point.</summary>
    public const double Reference = 0.3;

    public long SystemId { get; set; }
    public DateTime FetchedAt { get; set; }
    /// <summary>Kills in the heatmap (the raw total over the window).</summary>
    public int Kills { get; set; }
    /// <summary>Smoothed kills per hour, index <see cref="HourOfWeek"/>.</summary>
    public double[] PerHour { get; set; } = new double[Buckets];

    /// <summary>0 = Sunday 00:00-01:00 UTC … 167 = Saturday 23:00-24:00 UTC (zKillboard's day order).</summary>
    public static int HourOfWeek(DateTime utc) => (int)utc.DayOfWeek * 24 + utc.Hour;

    /// <summary>Expected kills during the hour that contains <paramref name="utc"/>.</summary>
    public double At(DateTime utc) => PerHour.Length == Buckets ? PerHour[HourOfWeek(utc)] : 0;

    /// <summary>The week's average kills per hour.</summary>
    public double Mean => PerHour.Length == 0 ? 0 : PerHour.Average();

    /// <summary>
    /// The prior as a shift of a log-odds score: busier than an ordinary low-sec hour raises it, a
    /// quiet hour lowers it, by at most one (a factor of about 2.7 on the odds).
    /// </summary>
    public double LogitShift(DateTime utc) => Math.Clamp(0.6 * Math.Log((At(utc) + 0.05) / (Reference + 0.05)), -1, 1);

    /// <summary>"usually busy at this hour", "usually quiet at this hour", or null for an ordinary hour.</summary>
    public string? Usually(DateTime utc)
    {
        var rate = At(utc);
        if (rate >= 1.0 || (rate >= Reference && rate >= 1.5 * Mean)) return "usually busy at this hour";
        if (rate < 0.05) return "usually quiet at this hour";
        return null;
    }

    /// <summary>The 168 raw counts of a heatmap: {"0":[24 counts] or {"hour":count}, …, "6":…}; missing days and hours are 0.</summary>
    public static double[] Counts(JsonElement activity)
    {
        var counts = new double[Buckets];
        if (activity.ValueKind != JsonValueKind.Object) return counts;
        for (var day = 0; day < 7; day++)
        {
            if (!activity.TryGetProperty(day.ToString(CultureInfo.InvariantCulture), out var d)) continue;
            if (d.ValueKind == JsonValueKind.Array)
            {
                var hour = 0;
                foreach (var v in d.EnumerateArray())
                {
                    if (hour >= 24) break;
                    if (v.TryGetDouble(out var n) && n > 0) counts[day * 24 + hour] = n;
                    hour++;
                }
            }
            else if (d.ValueKind == JsonValueKind.Object)
                foreach (var p in d.EnumerateObject())
                    if (int.TryParse(p.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour) && hour is >= 0 and < 24
                        && p.Value.TryGetDouble(out var n) && n > 0)
                        counts[day * 24 + hour] = n;
        }
        return counts;
    }

    /// <summary>
    /// Raw counts to kills per hour: (1) each hour shares a quarter with each neighbour (circular
    /// over the week), (2) each bucket shrinks toward the same hour's mean over the seven days, the
    /// more the fewer kills it has (weight 2 / (2 + mean)), (3) divided by the weeks covered.
    /// </summary>
    public static double[] Smooth(double[] counts, double weeks = WindowWeeks)
    {
        var s = new double[Buckets];
        for (var i = 0; i < Buckets; i++)
            s[i] = 0.25 * counts[(i + Buckets - 1) % Buckets] + 0.5 * counts[i] + 0.25 * counts[(i + 1) % Buckets];
        var result = new double[Buckets];
        for (var h = 0; h < 24; h++)
        {
            var mean = Enumerable.Range(0, 7).Average(d => s[d * 24 + h]);
            var k = 2 / (2 + mean);
            for (var d = 0; d < 7; d++)
                result[d * 24 + h] = Math.Round((s[d * 24 + h] + k * mean) / (1 + k) / Math.Max(weeks, 1e-6), 4);
        }
        return result;
    }

    /// <summary>A profile from zKillboard's heatmap (null: the system has none, which is a quiet system).</summary>
    public static HazardProfile FromActivity(long systemId, JsonElement? activity, DateTime fetchedAt)
    {
        var counts = activity is { } a ? Counts(a) : new double[Buckets];
        return new HazardProfile { SystemId = systemId, FetchedAt = fetchedAt, Kills = (int)counts.Sum(), PerHour = Smooth(counts) };
    }
}

/// <summary>Where hazard heatmaps come from (zKillboard in the app, a fixture in tests).</summary>
public interface IHazardSource
{
    /// <summary>The system's activity heatmap, or null when it has none. Throws <see cref="ZkillBusyException"/> when told to back off.</summary>
    Task<JsonElement?> ActivityAsync(long systemId, CancellationToken ct);
}

public sealed class ZkillHazardSource(ZkillClient zkill) : IHazardSource
{
    public Task<JsonElement?> ActivityAsync(long systemId, CancellationToken ct) => zkill.SystemActivityAsync(systemId, ct);
}

/// <summary>
/// The hazard profiles on disk (hazard-prior.json in the data folder), with how often the pilot
/// has been in each system (only on this PC; it decides which systems are worth a lookup).
/// Shared by the engine and Claude's process: a save merges with what is on disk (newest profile
/// wins), and a change on disk is picked up within half a minute.
/// </summary>
public sealed class HazardPriorStore
{
    public const string FileName = "hazard-prior.json";

    /// <summary>Profiles are looked up again after a week at the earliest.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private const int KeepProfiles = 400, KeepVisits = 1500;

    public sealed class Visit
    {
        public int Count { get; set; }
        public DateTime Last { get; set; }
    }

    private sealed class Shape
    {
        public Dictionary<long, HazardProfile> Systems { get; set; } = [];
        public Dictionary<long, Visit> Visits { get; set; } = [];
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private readonly object _lock = new();
    private Shape _data = new();
    private string? _stamp;
    private DateTime _checked = DateTime.MinValue;
    private bool _dirty;

    /// <param name="folder">The data folder (the engine's <c>ComputerOptions.Folder</c>).</param>
    public HazardPriorStore(string folder) => FilePath = Path.Combine(folder, FileName);

    public string FilePath { get; }

    /// <summary>The profile for a system, or null before its first lookup.</summary>
    public HazardProfile? Get(long systemId)
    {
        lock (_lock)
        {
            Reload();
            return _data.Systems.GetValueOrDefault(systemId);
        }
    }

    /// <summary>The prior's log-odds shift for a system at a time (0 without a profile).</summary>
    public double LogitShift(long systemId, DateTime utc) => Get(systemId)?.LogitShift(utc) ?? 0;

    /// <summary>No profile yet, or one older than <see cref="MaxAge"/>.</summary>
    public bool NeedsRefresh(long systemId, DateTime now) => Get(systemId) is not { } p || now - p.FetchedAt >= MaxAge;

    public int Visits(long systemId)
    {
        lock (_lock)
        {
            Reload();
            return _data.Visits.GetValueOrDefault(systemId)?.Count ?? 0;
        }
    }

    /// <summary>The pilot entered this system (kept in memory; <see cref="Flush"/> writes it).</summary>
    public int NoteVisit(long systemId, DateTime now)
    {
        lock (_lock)
        {
            Reload();
            if (!_data.Visits.TryGetValue(systemId, out var v)) _data.Visits[systemId] = v = new Visit();
            v.Count++;
            v.Last = now;
            _dirty = true;
            return v.Count;
        }
    }

    /// <summary>Keep a fresh profile and write the file.</summary>
    public void Put(HazardProfile profile)
    {
        lock (_lock)
        {
            Reload();
            _data.Systems[profile.SystemId] = profile;
            _dirty = true;
            Flush();
        }
    }

    /// <summary>Write pending changes, merged with what another process may have written meanwhile (best effort).</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (!_dirty) return;
            var disk = Read();
            if (disk is not null)
            {
                foreach (var (id, p) in disk.Systems)
                    if (!_data.Systems.TryGetValue(id, out var mine) || mine.FetchedAt < p.FetchedAt)
                        _data.Systems[id] = p;
                foreach (var (id, v) in disk.Visits)
                    if (!_data.Visits.TryGetValue(id, out var mine) || mine.Count < v.Count)
                        _data.Visits[id] = v;
            }
            foreach (var old in _data.Systems.OrderByDescending(kv => kv.Value.FetchedAt).Skip(KeepProfiles).Select(kv => kv.Key).ToList())
                _data.Systems.Remove(old);
            foreach (var old in _data.Visits.OrderByDescending(kv => kv.Value.Last).Skip(KeepVisits).Select(kv => kv.Key).ToList())
                _data.Visits.Remove(old);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var tmp = $"{FilePath}.{Environment.ProcessId}.tmp";
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(_data, Json));
                File.Move(tmp, FilePath, overwrite: true);
                _stamp = FileStamp.Of(FilePath);
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* kept in memory; written next time */ }
        }
    }

    private Shape? Read()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<Shape>(File.ReadAllBytes(FilePath), Json) : null; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Pick up the file when another process replaced it (looked at every 30 s at most; unsaved visits are kept).</summary>
    private void Reload()
    {
        var now = DateTime.UtcNow;
        if (now - _checked < TimeSpan.FromSeconds(30)) return;
        _checked = now;
        var stamp = FileStamp.Of(FilePath);
        if (stamp is null || stamp == _stamp) return;
        _stamp = stamp;
        if (Read() is not { } disk) return;
        foreach (var (id, p) in _data.Systems)
            if (!disk.Systems.TryGetValue(id, out var theirs) || theirs.FetchedAt < p.FetchedAt)
                disk.Systems[id] = p;
        foreach (var (id, v) in _data.Visits)
            if (!disk.Visits.TryGetValue(id, out var theirs) || theirs.Count < v.Count)
                disk.Visits[id] = v;
        _data = disk;
    }
}

/// <summary>
/// Looks up hazard profiles politely: only the systems it is asked for (the ones the pilot is in,
/// keeps coming back to, or routes through; never a crawl), each at most once a week, at most
/// <see cref="DailyBudget"/> lookups a day per process, one at a time through <see cref="ZkillClient"/>'s pacing.
/// </summary>
public sealed class HazardPriorService
{
    public const int DailyBudget = 40;

    private readonly HazardPriorStore _store;
    private readonly IHazardSource _source;
    private readonly TimeProvider _time;
    private readonly Queue<DateTime> _recent = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    public HazardPriorService(HazardPriorStore store, IHazardSource source, TimeProvider? time = null)
    {
        _store = store;
        _source = source;
        _time = time ?? TimeProvider.System;
    }

    public HazardPriorStore Store => _store;

    /// <summary>Lookups left in the current 24 hours.</summary>
    public int Budget
    {
        get
        {
            lock (_recent)
            {
                var now = _time.GetUtcNow().UtcDateTime;
                while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromDays(1)) _recent.Dequeue();
                return DailyBudget - _recent.Count;
            }
        }
    }

    /// <summary>
    /// Fetch the profiles these systems lack (or have older than a week), at most <paramref name="max"/>.
    /// Returns how many were fetched. A busy zKillboard (<see cref="ZkillBusyException"/>) or a network
    /// error stops the round and is thrown to the caller, which backs off.
    /// </summary>
    public async Task<int> EnsureAsync(IEnumerable<long> systems, int max, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var fetched = 0;
            foreach (var id in systems.Where(id => id > 0).Distinct())
            {
                if (fetched >= max || Budget <= 0) break;
                var now = _time.GetUtcNow().UtcDateTime;
                if (!_store.NeedsRefresh(id, now)) continue;
                lock (_recent) _recent.Enqueue(now);
                JsonElement? activity;
                try { activity = await _source.ActivityAsync(id, ct); }
                catch (JsonException) { activity = null; } // an unreadable answer: treat as no heatmap, ask again next week
                _store.Put(HazardProfile.FromActivity(id, activity, now));
                fetched++;
            }
            return fetched;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The engine's policy: a low- or null-sec system once the pilot has been there; a high-sec one after three visits.</summary>
    public static bool Frequented(SdeLite sde, long systemId, int visits) => visits >= (Galaxy.IsHighSec(sde, systemId) ? 3 : 1);
}
