using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    public required double[] PerHour { get; set; }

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
    public double LogitShift(DateTime utc) => ShiftForRate(At(utc));

    internal static double ShiftForRate(double rate) => Math.Clamp(0.6 * Math.Log((rate + 0.05) / (Reference + 0.05)), -1, 1);

    /// <summary>"usually busy at this hour", "usually quiet at this hour", or null for an ordinary hour.</summary>
    public string? Usually(DateTime utc)
    {
        var rate = At(utc);
        if (rate >= 1.0 || (rate >= Reference && rate >= 1.5 * Mean)) return "usually busy at this hour";
        if (rate < 0.05) return "usually quiet at this hour";
        return null;
    }

    internal bool IsValid(long id) => SystemId == id && FetchedAt != default && Kills >= 0
        && PerHour is { Length: Buckets } && PerHour.All(n => double.IsFinite(n) && n >= 0);

    /// <summary>Read a full dense heatmap or a sparse heatmap with omitted zero buckets.</summary>
    public static double[] Counts(JsonElement activity)
    {
        if (activity.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid activity heatmap.");
        var counts = new double[Buckets];
        var seenDays = new HashSet<int>();
        var denseDays = 0;
        foreach (var day in activity.EnumerateObject())
        {
            if (day.Name is "days" or "max") continue;
            if (!int.TryParse(day.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var d)
                || d is < 0 or >= 7 || !seenDays.Add(d))
                throw new JsonException("Invalid heatmap day.");

            if (day.Value.ValueKind == JsonValueKind.Array && day.Value.GetArrayLength() == 24)
            {
                denseDays++;
                var h = 0;
                foreach (var value in day.Value.EnumerateArray()) counts[d * 24 + h++] = Count(value);
            }
            else if (day.Value.ValueKind == JsonValueKind.Object)
            {
                var seenHours = new HashSet<int>();
                foreach (var hour in day.Value.EnumerateObject())
                {
                    if (!int.TryParse(hour.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                        || h is < 0 or >= 24 || !seenHours.Add(h))
                        throw new JsonException("Invalid heatmap hour.");
                    counts[d * 24 + h] = Count(hour.Value);
                }
            }
            else throw new JsonException("Incomplete heatmap day.");
        }

        if (denseDays != 0)
        {
            if (denseDays != 7) throw new JsonException("Incomplete dense heatmap.");
        }
        else if (seenDays.Count != 7 &&
                 (!activity.TryGetProperty("days", out var days) || days.ValueKind != JsonValueKind.Array
                  || days.GetArrayLength() != 7 || days.EnumerateArray().Any(d => d.ValueKind != JsonValueKind.String)
                  || !activity.TryGetProperty("max", out var max) || Count(max) != counts.Max()))
            throw new JsonException("Incomplete sparse heatmap.");
        if (counts.Sum() > int.MaxValue) throw new JsonException("Heatmap kill total out of range.");
        return counts;
    }

    private static double Count(JsonElement bucket)
    {
        if (bucket.ValueKind != JsonValueKind.Number || !bucket.TryGetDouble(out var n) || !double.IsFinite(n) || n < 0)
            throw new JsonException("Invalid heatmap count.");
        return n;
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

    /// <summary>A profile from a valid zKillboard heatmap.</summary>
    public static HazardProfile FromActivity(long systemId, JsonElement activity, DateTime fetchedAt)
    {
        var counts = Counts(activity);
        return new HazardProfile { SystemId = systemId, FetchedAt = fetchedAt, Kills = (int)counts.Sum(), PerHour = Smooth(counts) };
    }
}

/// <summary>Where hazard heatmaps come from (zKillboard in the app, a fixture in tests).</summary>
public interface IHazardSource
{
    /// <summary>The system's activity heatmap. Throws <see cref="ZkillBusyException"/> when told to back off.</summary>
    Task<JsonElement> ActivityAsync(long systemId, CancellationToken ct);
}

public sealed class ZkillHazardSource(ZkillClient zkill) : IHazardSource
{
    public Task<JsonElement> ActivityAsync(long systemId, CancellationToken ct) => zkill.SystemActivityAsync(systemId, ct);
}

/// <summary>
/// The hazard profiles on disk (hazard-prior.json in the data folder), with how often the pilot
/// has been in each system (only on this PC; it decides which systems are worth a lookup).
/// Shared by the engine and the MCP process: a save merges with what is on disk (newest profile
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
    private readonly string _mutexName;
    private Shape _data = new();
    private string? _stamp;
    private DateTime _checked = DateTime.MinValue;
    private bool _dirty;

    /// <param name="folder">The data folder (the engine's <c>ComputerOptions.Folder</c>).</param>
    public HazardPriorStore(string folder)
    {
        FilePath = Path.GetFullPath(Path.Combine(folder, FileName));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FilePath.ToUpperInvariant())))[..16];
        _mutexName = ProcessMutex.LocalName($"EveBoardComputerHazard-{hash}");
    }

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
        if (!profile.IsValid(profile.SystemId)) throw new ArgumentException("Invalid hazard profile.", nameof(profile));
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
            try
            {
                using var mutex = ProcessMutex.Open(_mutexName);
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(10))) return;
                }
                catch (AbandonedMutexException) { /* previous writer died before releasing the mutex */ }

                try { MergeAndSave(); }
                finally { mutex.ReleaseMutex(); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* kept in memory; written next time */ }
        }
    }

    private void MergeAndSave()
    {
        if (Read() is { } disk)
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

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = $"{FilePath}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(_data, Json));
        File.Move(tmp, FilePath, overwrite: true);
        _stamp = FileStamp.Of(FilePath);
        _dirty = false;
    }

    private Shape? Read()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (JsonSerializer.Deserialize<Shape>(stream, Json) is not { } saved)
                return null;
            saved.Systems = (saved.Systems ?? []).Where(kv => kv.Value?.IsValid(kv.Key) == true).ToDictionary();
            saved.Visits = (saved.Visits ?? []).Where(kv => kv.Value is not null).ToDictionary();
            return saved;
        }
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
    private static readonly TimeSpan InvalidRetry = TimeSpan.FromMinutes(5);
    private readonly Dictionary<long, DateTime> _invalidUntil = [];
    private readonly Queue<DateTime> _recent = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    public HazardPriorService(HazardPriorStore store, IHazardSource source, TimeProvider? time = null)
    {
        _store = store;
        _source = source;
        _time = time ?? TimeProvider.System;
    }

    public HazardPriorStore Store => _store;

    internal static HashSet<long> Constellations(SdeLite map, IEnumerable<long> systems)
        => systems.Select(id => map.Systems.GetValueOrDefault(id)?.ConstellationId ?? 0)
            .Where(id => id > 0).ToHashSet();

    internal static long[] SampleSystems(SdeLite map, IEnumerable<long> constellations, int count)
    {
        var nearby = constellations.SelectMany(area => map.SystemsByConstellation[area]).ToArray();
        Random.Shared.Shuffle(nearby);
        return nearby.Take(count).ToArray();
    }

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
    /// Returns how many were fetched. Invalid heatmaps are retried after a delay. A busy zKillboard (<see cref="ZkillBusyException"/>) or a network
    /// error stops the round and is thrown to the caller, which backs off.
    /// </summary>
    public async Task<int> EnsureAsync(IEnumerable<long> systems, int max, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var fetched = 0;
            var attempts = 0;
            var started = _time.GetUtcNow().UtcDateTime;
            foreach (var id in _invalidUntil.Where(kv => kv.Value <= started).Select(kv => kv.Key).ToList())
                _invalidUntil.Remove(id);
            foreach (var id in systems.Where(id => id > 0).Distinct())
            {
                if (attempts >= max || Budget <= 0) break;
                var now = _time.GetUtcNow().UtcDateTime;
                if (_invalidUntil.ContainsKey(id) || !_store.NeedsRefresh(id, now)) continue;
                lock (_recent) _recent.Enqueue(now);
                attempts++;
                try
                {
                    var activity = await _source.ActivityAsync(id, ct);
                    _store.Put(HazardProfile.FromActivity(id, activity, now));
                    fetched++;
                }
                catch (JsonException)
                {
                    _invalidUntil[id] = _time.GetUtcNow().UtcDateTime + InvalidRetry;
                }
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
