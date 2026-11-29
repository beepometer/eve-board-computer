using System.Text.Json;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>One point in a character's history.</summary>
public sealed record Snapshot(DateTime Time, long CharacterId, double? Wallet, long? TotalSp, long? UnallocatedSp,
    double? AssetValue, long? SystemId, long? ShipTypeId);

/// <summary>
/// Long-term memory: hourly snapshots (wallet, SP, net worth, location, ship)
/// and every wallet journal entry ever seen, kept beyond ESI's ~30 days.
/// Stored as JSON lines under the data folder, one file pair per character.
/// </summary>
public sealed class HistoryStore
{
    private readonly ComputerOptions _options;
    private readonly object _lock = new();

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
        var rates = Sessions(characterId, DateTime.UtcNow.AddDays(-60)).Select(r => r.IskPerHour).OfType<double>().Order().ToList();
        return rates.Count < 3 ? null : rates[rates.Count / 2];
    }

    /// <summary>One record per line; a damaged line (power loss mid-write) is skipped, not fatal.</summary>
    private static IEnumerable<T> ReadLines<T>(string path) where T : class
    {
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0 || line[0] != '{') continue;
            T? item = null;
            try { item = JsonSerializer.Deserialize<T>(line); }
            catch (JsonException) { }
            if (item is not null) yield return item;
        }
    }

    public void Add(Snapshot s)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(SnapshotPath(s.CharacterId), JsonSerializer.Serialize(s) + "\n");
        }
    }

    public List<Snapshot> Snapshots(long characterId, DateTime? since = null)
    {
        lock (_lock)
        {
            var path = SnapshotPath(characterId);
            if (!File.Exists(path)) return [];
            return ReadLines<Snapshot>(path)
                .Where(s => since is null || s.Time >= since).ToList();
        }
    }

    public DateTime? LastSnapshot(long characterId) => Snapshots(characterId).Select(s => (DateTime?)s.Time).LastOrDefault();

    /// <summary>Append journal entries not seen before (by ID). Returns how many were new.</summary>
    public int MergeJournal(long characterId, IEnumerable<WalletJournalEntry> entries)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Dir);
            var known = Journal(characterId).Select(j => j.Id).ToHashSet();
            var fresh = entries.Where(e => known.Add(e.Id)).OrderBy(e => e.Date).ToList();
            if (fresh.Count > 0)
                File.AppendAllLines(JournalPath(characterId), fresh.Select(e => JsonSerializer.Serialize(e)));
            return fresh.Count;
        }
    }

    public List<WalletJournalEntry> Journal(long characterId, DateTime? since = null)
    {
        var path = JournalPath(characterId);
        if (!File.Exists(path)) return [];
        return ReadLines<WalletJournalEntry>(path)
            .Where(j => since is null || j.Date >= since).ToList();
    }

    /// <summary>Take a snapshot now (wallet, skills, assets valued at CCP prices, location, ship) and merge the journal.</summary>
    public static async Task<Snapshot> CaptureAsync(HistoryStore store, CharacterDataService me, Auth.StoredCharacter who, CancellationToken ct)
    {
        async Task<T?> Try<T>(Func<Task<T?>> f)
        {
            try { return await f(); }
            catch (Exception ex) when (ex is Esi.EsiApiException or Auth.SsoException or HttpRequestException) { return default; }
        }
        var wallet = await Try(async () => (double?)await me.GetAsync<double>(who, "wallet", ct));
        var skills = await Try(() => me.GetAsync<CharSkills>(who, "skills", ct));
        var location = await Try(() => me.GetAsync<CharLocation>(who, "location", ct));
        var ship = await Try(() => me.GetAsync<CharShip>(who, "ship", ct));
        var assetValue = await Try(async () =>
        {
            var assets = await me.GetAllPagesAsync<CharAsset>(who, "assets", 20, ct);
            var prices = await me.GetReferencePricesAsync(ct);
            return (double?)Math.Round(assets.Sum(a => prices.GetValueOrDefault(a.TypeId) * Math.Max(1, a.Quantity)));
        });
        var journal = await Try(async () => (List<WalletJournalEntry>?)await me.GetAllPagesAsync<WalletJournalEntry>(who, "wallet/journal", 10, ct));
        if (journal is not null)
            store.MergeJournal(who.CharacterId, journal);

        var snapshot = new Snapshot(DateTime.UtcNow, who.CharacterId, wallet, skills?.TotalSp, skills?.UnallocatedSp, assetValue,
            location?.SolarSystemId, ship?.ShipTypeId);
        store.Add(snapshot);
        return snapshot;
    }
}
