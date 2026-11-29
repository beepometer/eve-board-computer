using System.Collections.Concurrent;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using static EveBoardComputer.Services.CharacterDataService;

namespace EveBoardComputer.Services;

public enum TradingOrderStatus { Unknown, Undercut, Outbid, Tied, Best, OnlyOrder }
public enum TradingBookCoverage { Unchecked, Unavailable, Partial, Complete, Stale }

public sealed record TradingSuggestion(decimal? Price, decimal? RelistFee, bool Hold = false);

public sealed record TradingOrderReview(
    long OrderId, long TypeId, long PilotId, string Pilot, long LocationId, string Station, string Item,
    bool Buy, decimal Price, long Remaining, DateTimeOffset ExpiresAt,
    TradingOrderStatus Status, TradingBookCoverage Coverage, decimal? RivalPrice = null,
    DateTimeOffset? BookAt = null, DateTimeOffset? BookUntil = null,
    TradingFees? Fees = null, decimal? SellBasis = null)
{
    public bool Beaten => Status is TradingOrderStatus.Undercut or TradingOrderStatus.Outbid;
    public decimal RemainingValue => Price * Remaining;

    public TradingOrderReview At(DateTimeOffset now) =>
        BookUntil is { } until && until <= now && Coverage is TradingBookCoverage.Complete or TradingBookCoverage.Partial
            ? this with { Coverage = TradingBookCoverage.Stale, Status = TradingOrderStatus.Unknown, RivalPrice = null }
            : this;

    public TradingSuggestion Suggest(decimal? exitPrice = null)
    {
        if (Coverage != TradingBookCoverage.Complete || !Beaten || Fees is not { } fees || RivalPrice is not { } rival
            || Remaining <= 0 || (Buy ? exitPrice is not > 0 || exitPrice > decimal.MaxValue / Remaining : SellBasis is null))
            return new(null, null);

        var price = TradingOrderService.NextPrice(rival, Buy);
        if (price is null) return new(null, null, Hold: true);

        var newValue = price.Value * Remaining;
        var fee = fees.RelistFee(RemainingValue, newValue);
        // Break-even on the remaining units. A buy uses a pilot-supplied gross, immediate resale price.
        var profit = Buy
            ? exitPrice!.Value * Remaining * (1 - fees.SalesTax) - newValue - fee
            : newValue * (1 - fees.SalesTax) - SellBasis!.Value - fee;
        return profit < 0 ? new(null, fee, Hold: true) : new(price, fee);
    }
}

public sealed record TradingSummary(decimal? Wallet, decimal? BuyEscrow, TradingPerformance Performance,
    IReadOnlyDictionary<long, string> ItemNames, double? NetWorth, DateTime? WorthAt, IReadOnlyList<double?> WorthByDay);

public sealed record ClosedOrderPerformance(long TypeId, bool Buy, long Closed, long Volume, long Unfilled,
    long Expired, long Cancelled)
{
    public decimal? FillPercent => Volume > 0 ? 100m * (Volume - Unfilled) / Volume : null;
}

public sealed record ClosedTradingOrders(IReadOnlyList<ClosedOrderPerformance> Items, IReadOnlyDictionary<long, string> ItemNames);

public sealed record TradingReview(IReadOnlyList<TradingOrderReview> Orders, decimal? BuyEscrow,
    IReadOnlyList<long> UnavailablePilots, TradingSummary? Summary = null);

/// <summary>Station order review for the desktop, MCP and the Inbox watcher.</summary>
public sealed class TradingOrderService(CharacterDataService me, EveSsoService sso, HistoryStore history, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    internal const string OrdersScope = "esi-markets.read_character_orders.v1";
    private const int BookLimit = 25;
    private const int MaxBookPages = 3;
    private readonly TradingLedger _ledger = new(me, history);
    private readonly TradingFeeService _feeService = new(me);

    internal sealed record PilotOrders(StoredCharacter Pilot, List<CharOrder>? Orders);

    public IReadOnlyList<StoredCharacter> TradingCharacters =>
        sso.Characters.Where(c => c.Scopes.Contains(OrdersScope)).ToArray();

    public async Task<TradingReview> ReviewAsync(IReadOnlyList<StoredCharacter> pilots, CancellationToken ct,
        bool includeSummary = false, bool includePricing = true, long? focusOrderId = null, int days = 30)
    {
        if (pilots.Count == 0) return new([], null, []);
        var roster = TradingCharacters.Concat(pilots).DistinctBy(c => c.CharacterId).ToArray();
        var all = await Task.WhenAll(roster.Select(pilot => ReadOrdersAsync(pilot, ct)));
        return await ReviewOrdersAsync(pilots, all, ct, includeSummary, includePricing, focusOrderId, days);
    }

    internal async Task<PilotOrders> ReadOrdersAsync(StoredCharacter pilot, CancellationToken ct)
        => new(pilot, await TryReadAsync(() => me.GetOpenOrdersAsync(pilot, ct), ct));

    internal async Task<TradingReview> ReviewOrdersAsync(IReadOnlyList<StoredCharacter> pilots,
        IReadOnlyList<PilotOrders> all, CancellationToken ct, bool includeSummary = false,
        bool includePricing = true, long? focusOrderId = null, int days = 30)
    {
        var selectedIds = pilots.Select(p => p.CharacterId).ToHashSet();
        var selected = all.Where(p => selectedIds.Contains(p.Pilot.CharacterId)).ToArray();
        var missing = selected.Where(p => p.Orders is null).Select(p => p.Pilot.CharacterId).ToArray();
        var ownOrders = all.SelectMany(p => p.Orders ?? []).Select(o => o.OrderId).ToHashSet();

        var now = _clock.GetUtcNow();
        var keys = selected.SelectMany(p => p.Orders ?? [])
            .Where(o => CanCheck(o) && o.VolumeRemain > 0 && Expires(o) > now)
            .OrderByDescending(o => o.OrderId == focusOrderId)
            .ThenByDescending(o => (decimal)o.Price * o.VolumeRemain)
            .Select(o => (o.RegionId, o.TypeId)).Distinct().Take(BookLimit);
        var books = new ConcurrentDictionary<(long, long), MarketService.OrderBook>();
        if (all.All(p => p.Orders is not null))
        {
            await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (key, token) =>
                {
                    var book = await TryReadAsync(() => me.Market.GetOrderBookAsync(key.RegionId, key.TypeId, MaxBookPages, token), token);
                    books[key] = book ?? new([], 0, false, null, null);
                });
        }

        var rows = new List<TradingOrderReview>();
        var until = now.UtcDateTime.Date;
        var from = until.AddDays(-Math.Clamp(days, 1, 3650));
        var performance = new List<TradingLedger.PilotPerformance>();
        var wallets = new List<decimal?>();
        foreach (var (pilot, orders) in selected)
        {
            var active = orders?.Where(o => o.VolumeRemain > 0 && Expires(o) > now).ToList() ?? [];
            var reviews = active.Select(o =>
            {
                books.TryGetValue((o.RegionId, o.TypeId), out var book);
                return Compare(pilot, o, book, ownOrders, now);
            }).ToArray();
            var needsQuotes = includePricing && reviews.Any(r => r.Beaten && r.Coverage == TradingBookCoverage.Complete);
            var needsBasis = needsQuotes && reviews.Any(r => !r.Buy && r.Beaten && r.Coverage == TradingBookCoverage.Complete);
            var archive = includeSummary || needsBasis ? await TryReadAsync(() => _ledger.RefreshAsync(pilot, ct), ct) : null;
            var pricing = needsQuotes ? await _feeService.ForPilotAsync(pilot, ct) : null;
            var bases = needsBasis ? TradingLedger.SellBases(archive, active, now.UtcDateTime) : null;
            var names = active.Count == 0 ? null : await TryReadAsync(() => me.LookupNamesAsync(pilot,
                active.Select(o => o.TypeId).Concat(active.Select(o => o.LocationId)), ct), ct);
            foreach (var (row, order) in reviews.Zip(active))
            {
                var fees = pricing is not null && row.Beaten && row.Coverage == TradingBookCoverage.Complete && !order.IsCorporation
                    ? await pricing.AtAsync(row.LocationId, null, ct) : null;
                rows.Add(row with
                {
                    Item = names?.Name(row.TypeId) ?? $"Type {row.TypeId}",
                    Station = names?.Name(row.LocationId) ?? $"Location {row.LocationId}",
                    Fees = fees, SellBasis = bases is not null && bases.TryGetValue(row.OrderId, out var basis) ? basis : null
                });
            }
            if (includeSummary)
            {
                performance.Add(_ledger.ReadPerformance(pilot.CharacterId, archive, from, until));
                var wallet = await TryReadAsync(() => me.GetPageAsync<decimal?>(pilot, "wallet", ct), ct);
                wallets.Add(wallet is not null && IsFresh(wallet) ? wallet.Data : null);
            }
        }

        var buys = selected.SelectMany(p => p.Orders ?? []).Where(o => o.IsBuyOrder == true && !o.IsCorporation
            && o.VolumeRemain > 0 && Expires(o) > now).ToArray();
        decimal? escrow = selected.Length > 0 && missing.Length == 0 && buys.All(o => o.Escrow >= 0)
            ? buys.Sum(o => (decimal)o.Escrow!.Value) : null;
        var summary = includeSummary
            ? await BuildSummaryAsync(pilots, wallets, escrow, TradingLedger.Combine(performance, from, until), now, ct) : null;
        return new(Sort(rows, _clock.GetUtcNow()).ToArray(), escrow, missing, summary);
    }

    private static bool CanCheck(CharOrder order) => order.LocationId is > 0 and < SearchService.FirstPlayerItemId
        && !MarketService.TradesGlobally(order.TypeId) && (order.IsBuyOrder != true || order.Range == "station");

    private static DateTimeOffset Expires(CharOrder order) => new(order.Issued.ToUniversalTime().AddDays(order.Duration));

    internal static TradingOrderReview Compare(StoredCharacter pilot, CharOrder order, MarketService.OrderBook? book,
        IReadOnlySet<long> ownIds, DateTimeOffset now)
    {
        var buy = order.IsBuyOrder == true;
        var row = new TradingOrderReview(order.OrderId, order.TypeId, pilot.CharacterId, pilot.Name, order.LocationId, "", "",
            buy, (decimal)order.Price, order.VolumeRemain, Expires(order), TradingOrderStatus.Unknown, TradingBookCoverage.Unchecked);
        if (!CanCheck(order) || book is null) return row;
        if (book.TotalPages == 0) return row with { Coverage = TradingBookCoverage.Unavailable };
        row = row with { BookAt = book.ObservedAt, BookUntil = book.FreshUntil };
        if (book.FreshUntil is { } expiry && expiry <= now) return row with { Coverage = TradingBookCoverage.Stale };

        // For a complete comparison the public snapshot must include this version of our order.
        var atStation = book.Orders.Where(o => o.LocationId == order.LocationId && o.IsBuyOrder == buy).ToArray();
        var complete = !book.Partial && atStation.Any(o => o.OrderId == order.OrderId
            && (decimal)o.Price == row.Price && o.VolumeRemain == row.Remaining);
        decimal? rival = atStation.Where(o => !ownIds.Contains(o.OrderId) && o.OrderId != order.OrderId
                && o.VolumeRemain > 0 && o.Issued.ToUniversalTime().AddDays(o.Duration) > now.UtcDateTime)
            .Select(o => (decimal?)o.Price).OrderBy(p => buy ? -p : p).FirstOrDefault();
        var beaten = rival is { } price && (buy ? price > row.Price : price < row.Price);
        var status = beaten ? buy ? TradingOrderStatus.Outbid : TradingOrderStatus.Undercut
            : !complete ? TradingOrderStatus.Unknown : rival is null ? TradingOrderStatus.OnlyOrder
            : rival == row.Price ? TradingOrderStatus.Tied : TradingOrderStatus.Best;
        return row with
        {
            Coverage = complete ? TradingBookCoverage.Complete : TradingBookCoverage.Partial,
            Status = status, RivalPrice = complete ? rival : null
        };
    }

    public static IEnumerable<TradingOrderReview> Sort(IEnumerable<TradingOrderReview> rows, DateTimeOffset now)
        => rows.Where(r => r.ExpiresAt > now).Select(r => r.At(now))
            .OrderBy(r => r.Beaten ? 0 : r.ExpiresAt <= now.AddDays(1) ? 1 : r.Status == TradingOrderStatus.Unknown ? 2 : 3)
            .ThenByDescending(r => r.Beaten ? r.RemainingValue : 0)
            .ThenBy(r => r.ExpiresAt).ThenBy(r => r.OrderId);

    public static bool NeedsReview(TradingOrderReview row, DateTimeOffset now) =>
        row.Beaten || row.Status == TradingOrderStatus.Unknown || row.ExpiresAt <= now.AddDays(1);

    internal static decimal? NextPrice(decimal rival, bool buy)
    {
        if (rival < 0.01m) return null;
        var tick = 0.01m;
        // The legal tick immediately below a power-of-ten boundary belongs to the lower band.
        var band = buy ? rival : rival - 0.01m;
        while (band / tick >= 10000m) tick *= 10;
        var price = (buy ? decimal.Floor(rival / tick) + 1 : decimal.Ceiling(rival / tick) - 1) * tick;
        return price >= 0.01m ? price : null;
    }

    public async Task<ClosedTradingOrders?> GetClosedAsync(IReadOnlyList<StoredCharacter> pilots, CancellationToken ct)
    {
        if (pilots.Count == 0) return null;
        var orders = await Task.WhenAll(pilots.Select(pilot => TryReadAsync(
            () => me.GetCompletePagesAsync<ClosedCharOrder>(pilot, "orders/history", o => o.OrderId, ct), ct)));
        if (orders.Any(page => page?.Data is null)) return null;
        var personal = orders.SelectMany(page => page!.Data!).Where(o => !o.IsCorporation).ToArray();
        if (personal.Any(o => o.VolumeTotal <= 0 || o.VolumeRemain < 0 || o.VolumeRemain > o.VolumeTotal
            || o.State is not ("expired" or "cancelled"))) return null;
        var rows = personal.GroupBy(o => (o.TypeId, Buy: o.IsBuyOrder == true))
            .Select(g => new ClosedOrderPerformance(g.Key.TypeId, g.Key.Buy, g.LongCount(),
                g.Sum(o => o.VolumeTotal), g.Sum(o => o.VolumeRemain),
                g.LongCount(o => o.State == "expired" && o.VolumeRemain > 0), g.LongCount(o => o.State == "cancelled")))
            .OrderByDescending(o => o.Unfilled).ThenBy(o => o.TypeId).ToArray();
        return new(rows, await ItemNamesAsync(rows.Select(r => r.TypeId), ct));
    }

    private async Task<Dictionary<long, string>> ItemNamesAsync(IEnumerable<long> items, CancellationToken ct)
    {
        var ids = items.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var names = await TryReadAsync(() => me.GetTypeMetaAsync(ids, ct), ct);
        return names?.ToDictionary(x => x.Key, x => x.Value.Name) ?? [];
    }

    private async Task<TradingSummary> BuildSummaryAsync(IReadOnlyList<StoredCharacter> pilots, List<decimal?> wallets,
        decimal? escrow, TradingPerformance performance, DateTimeOffset now, CancellationToken ct)
    {
        var firstDay = performance.From;
        var snapshots = pilots.Select(ReadSnapshots).ToArray();
        var latest = snapshots.Select(s => s.MaxBy(x => x.Time)).ToArray();
        var current = latest.Length > 0 && latest.All(s => s?.NetWorth is not null && s.Time.Date == latest[0]!.Time.Date)
            ? latest.Sum(s => s!.NetWorth) : null;
        var byPilotDay = snapshots.Select(s => s.Where(x => x.NetWorth.HasValue).GroupBy(x => x.Time.Date)
            .ToDictionary(g => g.Key, g => g.MaxBy(x => x.Time)!.NetWorth!.Value)).ToArray();
        var trend = Enumerable.Range(0, (now.UtcDateTime.Date - firstDay).Days + 1).Select(day =>
        {
            var date = firstDay.AddDays(day);
            return byPilotDay.Length > 0 && byPilotDay.All(p => p.ContainsKey(date))
                ? byPilotDay.Sum(p => p[date]) : (double?)null;
        }).ToArray();
        return new(wallets.Count > 0 && wallets.All(w => w.HasValue) ? wallets.Sum() : null,
            escrow, performance, await ItemNamesAsync(performance.Items.Select(i => i.TypeId), ct),
            current, current is null ? null : latest.Min(s => s!.Time), trend);

        List<Snapshot> ReadSnapshots(StoredCharacter pilot)
        {
            try { return history.Snapshots(pilot.CharacterId, firstDay); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }
    }
}
