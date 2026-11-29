using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>One point in a character's history.</summary>
public sealed record Snapshot(DateTime Time, long CharacterId, double? Wallet, long? TotalSp, long? UnallocatedSp,
    double? AssetValue, long? SystemId, long? ShipTypeId, bool AssetsIncomplete = false)
{
    [JsonIgnore]
    public double? NetWorth => !AssetsIncomplete && Wallet is { } wallet && AssetValue is { } assets ? wallet + assets : null;
}

/// <summary>
/// Long-term memory: hourly snapshots (wallet, SP, net worth, location, ship)
/// and every wallet journal entry ever seen, kept beyond ESI's ~30 days.
/// Stored as JSON lines under the data folder, one file pair per character.
/// The files grow forever, so timers never re-read them whole: the last snapshot time and the
/// known journal IDs stay in memory after the first read, and recent records come from the file tail.
/// If another process appends to a file, only the new part is read.
/// </summary>
public sealed class HistoryStore
{
    private readonly ComputerOptions _options;
    private readonly object _lock = new();

    // Per character: last snapshot time, and the file length it was read at.
    private readonly Dictionary<long, (DateTime? Time, long Length)> _lastSnapshot = [];

    // Per character: every journal ID in the file, and the byte offset read up to (end of the last full line).
    private sealed class KnownJournal
    {
        public readonly HashSet<long> Ids = [];
        public long Offset;
    }
    private readonly Dictionary<long, KnownJournal> _journalIds = [];

    public HistoryStore(ComputerOptions options) => _options = options;

    private string Dir => Path.Combine(_options.Folder, "history");
    private string SnapshotPath(long id) => Path.Combine(Dir, $"{id}-snapshots.jsonl");
    private string JournalPath(long id) => Path.Combine(Dir, $"{id}-journal.jsonl");

    private string SessionPath(long id) => Path.Combine(Dir, $"{id}-sessions.jsonl");

    /// <summary>A finished play session (from the game log).</summary>
    public void AddSession(long characterId, PilotSession.Report report)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(SessionPath(characterId), JsonSerializer.Serialize(report) + "\n");
        }
    }

    public List<PilotSession.Report> Sessions(long characterId, DateTime? since = null)
    {
        lock (_lock)
        {
            var path = SessionPath(characterId);
            if (!File.Exists(path)) return [];
            return ReadLines<PilotSession.Report>(path)
                .Where(r => since is null || r.Start >= since).ToList();
        }
    }

    /// <summary>Median bounty ISK/hour over recent sessions that earned bounties (null with fewer than 3).</summary>
    public double? UsualIskPerHour(long characterId)
    {
        var since = DateTime.UtcNow.AddDays(-60);
        List<double> rates;
        lock (_lock)
        {
            var path = SessionPath(characterId);
            if (!File.Exists(path)) return null;
            // Sessions are appended as they end, so the last 60 days are at the end of the file.
            rates = ReadTail<PilotSession.Report>(path, r => r.Start >= since)
                .Select(r => r.IskPerHour).OfType<double>().Order().ToList();
        }
        return rates.Count < 3 ? null : rates[rates.Count / 2];
    }

    public void Add(Snapshot s)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Dir);
            var path = SnapshotPath(s.CharacterId);
            var before = File.Exists(path) ? new FileInfo(path).Length : 0;
            File.AppendAllText(path, JsonSerializer.Serialize(s) + "\n");
            // Keep the remembered time only if the file held nothing we have not seen.
            if (_lastSnapshot.TryGetValue(s.CharacterId, out var known) && known.Length == before)
                _lastSnapshot[s.CharacterId] = (s.Time, new FileInfo(path).Length);
            else
                _lastSnapshot.Remove(s.CharacterId);
        }
    }

    /// <summary>Snapshots in file (time) order; with <paramref name="since"/>, only the file tail is read.</summary>
    public List<Snapshot> Snapshots(long characterId, DateTime? since = null)
    {
        lock (_lock)
        {
            var path = SnapshotPath(characterId);
            if (!File.Exists(path)) return [];
            return since is { } from
                ? ReadTail<Snapshot>(path, s => s.Time >= from)
                : ReadLines<Snapshot>(path).ToList();
        }
    }

    /// <summary>Time of the last snapshot written (remembered; the file is read again only if it changed).</summary>
    public DateTime? LastSnapshot(long characterId)
    {
        lock (_lock)
        {
            var path = SnapshotPath(characterId);
            if (!File.Exists(path))
            {
                _lastSnapshot.Remove(characterId);
                return null;
            }
            var length = new FileInfo(path).Length;
            if (_lastSnapshot.TryGetValue(characterId, out var known) && known.Length == length)
                return known.Time;
            DateTime? time = null;
            foreach (var line in ReadLinesBackward(path))
                if (Parse<Snapshot>(line) is { } s) { time = s.Time; break; }
            _lastSnapshot[characterId] = (time, length);
            return time;
        }
    }

    /// <summary>Append journal entries not seen before (by ID). Returns how many were new.</summary>
    public int MergeJournal(long characterId, IEnumerable<WalletJournalEntry> entries)
    {
        return WithJournalLock(characterId, path =>
        {
            Directory.CreateDirectory(Dir);
            var known = KnownJournalIds(characterId, path);
            var batch = new HashSet<long>();
            var fresh = entries.Where(e => !known.Ids.Contains(e.Id) && batch.Add(e.Id)).OrderBy(e => e.Date).ToList();
            if (fresh.Count > 0)
            {
                var serialized = fresh.Select(e => JsonSerializer.Serialize(e)).ToList();
                using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write);
                // A previous writer may have stopped in the middle of its last line.
                file.SetLength(known.Offset);
                file.Position = known.Offset;
                using (var writer = new StreamWriter(file, leaveOpen: true))
                    foreach (var line in serialized)
                        writer.WriteLine(line);
                known.Ids.UnionWith(batch);
                known.Offset = file.Position;
            }
            return fresh.Count;
        });
    }

    /// <summary>The IDs in the journal file: read whole once, then only what was appended since.</summary>
    private KnownJournal KnownJournalIds(long characterId, string path)
    {
        var length = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (!_journalIds.TryGetValue(characterId, out var known) || length < known.Offset)
            _journalIds[characterId] = known = new KnownJournal(); // first use, or the file was replaced
        if (length > known.Offset)
            known.Offset = ReadLinesFrom(path, known.Offset, line => AddJournalId(known, line));
        return known;
    }

    private static void AddJournalId(KnownJournal known, string line)
    {
        if (Parse<WalletJournalEntry>(line) is { } j) known.Ids.Add(j.Id);
    }

    public List<WalletJournalEntry> Journal(long characterId, DateTime? since = null)
        => WithJournalLock<List<WalletJournalEntry>>(characterId, path => !File.Exists(path) ? [] :
            ReadLines<WalletJournalEntry>(path)
                .Where(j => since is null || j.Date >= since)
                .DistinctBy(j => j.Id).ToList());

    private T WithJournalLock<T>(long characterId, Func<string, T> action)
    {
        var path = Path.GetFullPath(JournalPath(characterId));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        lock (_lock)
        {
            using var mutex = new Mutex(false, $"EveBoardComputerJournal-{key}");
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
                    throw new IOException("Wallet journal is busy.");
            }
            catch (AbandonedMutexException) { }
            try { return action(path); }
            finally { mutex.ReleaseMutex(); }
        }
    }

    /// <summary>One record per line; a damaged line (power loss mid-write) is skipped, not fatal.</summary>
    private static T? Parse<T>(string line) where T : class
    {
        if (line.Length == 0 || line[0] != '{') return null;
        try { return JsonSerializer.Deserialize<T>(line); }
        catch (JsonException) { return null; }
    }

    private static IEnumerable<T> ReadLines<T>(string path) where T : class
    {
        foreach (var line in File.ReadLines(path))
            if (Parse<T>(line) is { } item) yield return item;
    }

    /// <summary>
    /// Records from the end of the file backwards while <paramref name="wanted"/> holds, returned in file order.
    /// For files appended in time order: stops at the first valid record that is too old.
    /// </summary>
    private static List<T> ReadTail<T>(string path, Func<T, bool> wanted) where T : class
    {
        var items = new List<T>();
        foreach (var line in ReadLinesBackward(path))
        {
            if (Parse<T>(line) is not { } item) continue;
            if (!wanted(item)) break;
            items.Add(item);
        }
        items.Reverse();
        return items;
    }

    /// <summary>Non-empty lines from last to first, reading the file in chunks from its end.</summary>
    internal static IEnumerable<string> ReadLinesBackward(string path, int chunkSize = 64 * 1024)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var pos = fs.Length;
        var carry = Array.Empty<byte>(); // start of a line that continues into the chunk read before
        var buf = new byte[chunkSize];
        while (pos > 0)
        {
            var n = (int)Math.Min(chunkSize, pos);
            pos -= n;
            fs.Position = pos;
            fs.ReadExactly(buf, 0, n);
            var data = new byte[n + carry.Length];
            Buffer.BlockCopy(buf, 0, data, 0, n);
            Buffer.BlockCopy(carry, 0, data, n, carry.Length);
            var end = data.Length;
            for (var i = data.Length - 1; i >= 0; i--)
            {
                if (data[i] != (byte)'\n') continue;
                if (end > i + 1 && Decode(data, i + 1, end - i - 1) is { Length: > 0 } line) yield return line;
                end = i;
            }
            carry = data[..end];
        }
        if (carry.Length > 0 && Decode(carry, 0, carry.Length) is { Length: > 0 } first) yield return first;
    }

    /// <summary>
    /// Calls <paramref name="onLine"/> for each complete line from <paramref name="offset"/> on and
    /// returns the offset just past the last complete line (a line still being written is left for later).
    /// </summary>
    internal static long ReadLinesFrom(string path, long offset, Action<string> onLine, int chunkSize = 64 * 1024)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Position = offset;
        var pending = new MemoryStream();
        var buf = new byte[chunkSize];
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            var start = 0;
            for (var i = 0; i < n; i++)
            {
                if (buf[i] != (byte)'\n') continue;
                pending.Write(buf, start, i - start);
                var len = (int)pending.Length;
                offset += len + 1;
                if (Decode(pending.GetBuffer(), 0, len) is { Length: > 0 } line) onLine(line);
                pending.SetLength(0);
                start = i + 1;
            }
            pending.Write(buf, start, n - start);
        }
        return offset;
    }

    private static string Decode(byte[] data, int start, int length)
    {
        if (length > 0 && data[start + length - 1] == (byte)'\r') length--;
        return Encoding.UTF8.GetString(data, start, length);
    }

    /// <summary>Take a snapshot now (wallet, skills, assets valued at CCP prices, location, ship) and merge the journal.</summary>
    public static async Task<Snapshot> CaptureAsync(HistoryStore store, CharacterDataService me, Auth.StoredCharacter who, CancellationToken ct)
    {
        async Task<T?> Try<T>(Func<Task<T?>> f)
        {
            try { return await f(); }
            catch (Exception ex) when (ex is Esi.EsiApiException or Auth.SsoException or HttpRequestException) { return default; }
        }
        var wallet = await Try(() => me.GetAsync<double?>(who, "wallet", ct));
        var skills = await Try(() => me.GetAsync<CharSkills>(who, "skills", ct));
        var location = await Try(() => me.GetAsync<CharLocation>(who, "location", ct));
        var ship = await Try(() => me.GetAsync<CharShip>(who, "ship", ct));
        var assets = await Try<(double? Value, bool Incomplete)?>(async () =>
        {
            const int pageLimit = 20;
            var first = await me.GetPageAsync<List<CharAsset>>(who, "assets?page=1", ct);
            if (first.Data is not { } items) return null;
            var holdings = new List<CharAsset>(items);
            var incomplete = first.TotalPages > pageLimit;
            for (int page = 2; page <= Math.Min(first.TotalPages, pageLimit); page++)
            {
                var next = await Try(() => me.GetAsync<List<CharAsset>>(who, $"assets?page={page}", ct));
                if (next is null) incomplete = true;
                else holdings.AddRange(next);
            }
            if (holdings.Count == 0) return (0, incomplete);
            var prices = await me.GetReferencePricesAsync(ct);
            if (prices.Count == 0) return null;
            incomplete |= holdings.Any(a => prices.GetValueOrDefault(a.TypeId) <= 0);
            return (Math.Round(holdings.Sum(a => prices.GetValueOrDefault(a.TypeId) * Math.Max(1, a.Quantity))), incomplete);
        });
        var journal = await Try(async () => (List<WalletJournalEntry>?)await me.GetAllPagesAsync<WalletJournalEntry>(who, "wallet/journal", 10, ct));
        if (journal is not null)
            store.MergeJournal(who.CharacterId, journal);

        var snapshot = new Snapshot(DateTime.UtcNow, who.CharacterId, wallet, skills?.TotalSp, skills?.UnallocatedSp, assets?.Value,
            location?.SolarSystemId, ship?.ShipTypeId, assets?.Incomplete ?? true);
        store.Add(snapshot);
        return snapshot;
    }
}
