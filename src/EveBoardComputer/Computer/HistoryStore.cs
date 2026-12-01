using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Services;
using static EveBoardComputer.Services.CharacterDataService;

namespace EveBoardComputer.Computer;

/// <summary>One point in a character's history.</summary>
public sealed record Snapshot(DateTime Time, long CharacterId, double? Wallet, long? TotalSp, long? UnallocatedSp,
    double? AssetValue, long? SystemId, long? ShipTypeId,
    double? BuyEscrow = null, double? SellStock = null)
{
    [JsonIgnore]
    public double? NetWorth => Wallet + AssetValue + BuyEscrow + SellStock;
}

internal sealed record LedgerSpan(DateTime From, DateTime Until)
{
    internal static List<LedgerSpan> Add(List<LedgerSpan> spans, LedgerSpan? added)
    {
        if (added is null) return spans;
        var merged = new List<LedgerSpan>();
        foreach (var span in spans.Append(added).OrderBy(s => s.From))
        {
            if (merged.Count == 0 || merged[^1].Until < span.From)
                merged.Add(span);
            else if (merged[^1].Until < span.Until)
                merged[^1] = merged[^1] with { Until = span.Until };
        }
        return merged;
    }
}

internal sealed record TradingArchive(Dictionary<long, WalletTransaction> Transactions,
    List<LedgerSpan> Fills, List<LedgerSpan> Journal, List<TradingBasisLot> BasisLots,
    DateTime? OldestPersonalFill = null, bool? FillAnchor = null, List<WalletTransaction>? FeeFills = null);

internal sealed record RestingFill(DateTimeOffset From, DateTimeOffset Until, long Units);
internal sealed record RestingOrder(DateTime Issued, double Price, long Remaining, DateTimeOffset FirstSeen, List<RestingFill> Fills);
internal sealed record RestingOrderHistory(DateTimeOffset At, Dictionary<long, RestingOrder> Orders);

/// <summary>
/// Long-term memory: hourly snapshots (wallet, SP, net worth, location, ship)
/// and every wallet journal entry ever seen, kept beyond ESI's ~30 days.
/// Session and snapshot history use separate append-only files. Wallet history has its own database per pilot.
/// </summary>
public sealed class HistoryStore
{
    private readonly ComputerOptions _options;
    private readonly object _lock = new();

    // Per character: last snapshot time, and the file length it was read at.
    private readonly Dictionary<long, (DateTime? Time, long Length)> _lastSnapshot = [];

    public HistoryStore(ComputerOptions options) => _options = options;

    private string Dir => Path.Combine(_options.Folder, "history");
    private string SnapshotPath(long id) => Path.Combine(Dir, $"{id}-snapshots.jsonl");
    private string RestingPath(long id) => Path.Combine(Dir, $"{id}-resting-orders.json");
    internal TradingHistoryStorage Wallet(long id) => new(Path.Combine(Dir, $"{id}-wallet.db"));
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, SemaphoreSlim> _tradeSync = new();
    internal SemaphoreSlim TradeSync(long id) => _tradeSync.GetOrAdd(id, _ => new(1));

    internal RestingOrderHistory? ReadRestingOrders(long id)
        => WithFileLock(RestingPath(id), ReadLedger<RestingOrderHistory>);

    internal RestingOrderHistory ObserveRestingOrders(long id, IReadOnlyList<CharOrder> orders, DateTimeOffset at)
        => WithFileLock(RestingPath(id), path =>
        {
            var history = ReadLedger<RestingOrderHistory>(path) ?? new(default, []);
            if (at <= history.At) return history;
            var current = new Dictionary<long, RestingOrder>();
            foreach (var order in orders.Where(o => !o.IsCorporation && o.VolumeRemain > 0))
            {
                if (history.Orders.GetValueOrDefault(order.OrderId) is not { } prior
                    || !TradingLedger.SameRestingOrder(prior, order) || order.VolumeRemain > prior.Remaining)
                {
                    current.Add(order.OrderId, new(order.Issued, order.Price, order.VolumeRemain, at, []));
                    continue;
                }

                var fills = prior.Fills.Where(f => f.Until > at.AddDays(-TradingFillPace.Days)).ToList();
                if (order.VolumeRemain < prior.Remaining)
                    fills.Add(new(history.At, at, prior.Remaining - order.VolumeRemain));
                current.Add(order.OrderId, prior with { Remaining = order.VolumeRemain, Fills = fills });
            }
            var observed = new RestingOrderHistory(at, current);
            WriteLedger(path, observed);
            return observed;
        });

    internal void AddTradingBasis(TradingBasisGap gap, TradingBasisLot lot) => Wallet(gap.PilotId).AddBasis(gap, lot);

    private void WriteLedger<T>(string path, T value)
    {
        Directory.CreateDirectory(Dir);
        var temp = path + ".tmp";
        try
        {
            using (var file = File.Create(temp))
            {
                JsonSerializer.Serialize(file, value);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static T? ReadLedger<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(file) ?? throw new IOException("Trading history is unreadable.");
    }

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

    /// <summary>Store journal entries by ID. Returns how many were new.</summary>
    public int MergeJournal(long characterId, IEnumerable<WalletJournalEntry> entries) => Wallet(characterId).MergeJournal(entries);

    public List<WalletJournalEntry> Journal(long characterId, DateTime? since = null) => Wallet(characterId).Journal(since);

    private T WithFileLock<T>(string path, Func<string, T> action)
    {
        path = Path.GetFullPath(path);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, $"EveBoardComputerHistory-{key}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
                throw new IOException("Wallet history is busy.");
        }
        catch (AbandonedMutexException) { }
        try { return action(path); }
        finally { mutex.ReleaseMutex(); }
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

    private static string Decode(byte[] data, int start, int length)
    {
        if (length > 0 && data[start + length - 1] == (byte)'\r') length--;
        return Encoding.UTF8.GetString(data, start, length);
    }

    /// <summary>Capture character history and retain the wallet data available from ESI.</summary>
    public static async Task<Snapshot> CaptureAsync(HistoryStore store, CharacterDataService me, Auth.StoredCharacter who, CancellationToken ct)
    {
        var wallet = await TryReadAsync(() => me.GetPageAsync<double?>(who, "wallet", ct), ct);
        var skills = await TryReadAsync(() => me.GetAsync<CharSkills>(who, "skills", ct), ct);
        var location = await TryReadAsync(() => me.GetAsync<CharLocation>(who, "location", ct), ct);
        var ship = await TryReadAsync(() => me.GetAsync<CharShip>(who, "ship", ct), ct);
        var assets = await TryReadAsync(() => me.GetCompletePagesAsync<CharAsset>(who, "assets", a => a.ItemId, ct), ct);
        var orders = who.Scopes.Contains(TradingOrderService.OrdersScope)
            ? await TryReadAsync(() => me.GetOpenOrdersPageAsync(who, ct), ct) : null;
        var active = orders?.Data;
        if (active is not null && orders?.ObservedAt is { } at)
            await TryReadAsync(() => Task.FromResult(store.ObserveRestingOrders(who.CharacterId, active, at)), ct);
        var holdings = assets?.Data?.Where(a => a.IsBlueprintCopy != true).ToArray();
        var sellOrders = active?.Where(o => o.IsBuyOrder != true && !o.IsCorporation && o.VolumeRemain > 0).ToArray();
        var buys = active?.Where(o => o.IsBuyOrder == true && !o.IsCorporation && o.VolumeRemain > 0).ToArray();
        double? escrow = buys is not null && buys.All(o => o.Escrow >= 0) ? buys.Sum(o => o.Escrow) : null;

        var prices = holdings?.Length > 0 || sellOrders?.Length > 0
            ? await TryReadAsync(() => me.GetReferencePricesAsync(ct), ct) : null;
        var assetValue = holdings is null ? null : Value(holdings.Select(a => (a.TypeId, a.Quantity)), prices);
        // Listed stock is held by the market. ESI assets enumerate the character's inventory.
        var sellStock = sellOrders is null ? null : Value(sellOrders.Select(o => (o.TypeId, o.VolumeRemain)), prices);
        var snapshot = new Snapshot(DateTime.UtcNow, who.CharacterId, wallet is not null && IsFresh(wallet) ? wallet.Data : null,
            skills?.TotalSp, skills?.UnallocatedSp, assetValue, location?.SolarSystemId, ship?.ShipTypeId,
            BuyEscrow: escrow, SellStock: sellStock);
        store.Add(snapshot);
        await new TradingLedger(me, store).CaptureAsync(who, ct);
        return snapshot;
    }

    private static double? Value(IEnumerable<(long TypeId, long Quantity)> items, Dictionary<long, double>? prices)
    {
        double total = 0;
        foreach (var (type, quantity) in items)
        {
            if (quantity <= 0 || prices?.GetValueOrDefault(type) is not > 0) return null;
            total += prices[type] * quantity;
        }
        return Math.Round(total);
    }
}
