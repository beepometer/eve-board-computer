using System.Collections.Concurrent;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using static EveBoardComputer.Services.CharacterDataService;

namespace EveBoardComputer.Services;

public enum TradingOrderStatus { Unknown, Undercut, Outbid, Tied, Best, OnlyOrder }
public enum TradingBookCoverage { Unchecked, Unavailable, Partial, Complete, Stale }
public enum TradingVerdict { Reprice, Wait, Hold, Unchecked }

public sealed record TradingSuggestion(TradingVerdict Verdict, decimal? Price = null, decimal? RelistFee = null,
    decimal? ProfitAfterRelist = null, decimal? ProfitAtCurrentPrice = null);

public sealed record TradingFillPace(long Units, DateTimeOffset? Through = null)
{
    public const int Days = 7;
    public decimal UnitsPerDay => (decimal)Units / Days;
}

public sealed record TradingOrderReview(
    long OrderId, long TypeId, long PilotId, string Pilot, long LocationId, string Station, string Item,
    bool Buy, decimal Price, long Remaining, DateTimeOffset ExpiresAt,
    TradingOrderStatus Status, TradingBookCoverage Coverage, decimal? RivalPrice = null,
    DateTimeOffset? BookAt = null, DateTimeOffset? BookUntil = null,
    TradingFees? Fees = null, decimal? SellBasis = null, long? UnitsAhead = null,
    TradingFillPace? RecentFills = null, TradingBasisGap? BasisGap = null, bool Corporation = false,
    bool OwnershipComplete = true, decimal? PublicPrice = null, bool Comparable = true)
{
    public bool Beaten => Status is TradingOrderStatus.Undercut or TradingOrderStatus.Outbid;
    public decimal RemainingValue => Price * Remaining;

    public TradingOrderReview At(DateTimeOffset now)
    {
        var row = RecentFills?.Through < now - TradingLedger.MaxFillAge ? this with { RecentFills = null } : this;
        return BookUntil <= now && Coverage is TradingBookCoverage.Complete or TradingBookCoverage.Partial
            ? row with { Coverage = TradingBookCoverage.Stale, Status = TradingOrderStatus.Unknown, RivalPrice = null, UnitsAhead = null, PublicPrice = null }
            : row;
    }

    public TradingSuggestion Suggest(DateTimeOffset now, decimal? exitPrice = null)
    {
        var currentRow = At(now);
        if (ExpiresAt <= now || currentRow.Coverage != TradingBookCoverage.Complete || !OwnershipComplete
            || Status == TradingOrderStatus.Unknown)
            return new(TradingVerdict.Unchecked);
        if (!Beaten) return new(TradingVerdict.Wait);
        if (Fees is not { } fees || RivalPrice is not { } rival || Remaining <= 0)
            return new(TradingVerdict.Unchecked);

        var price = TradingOrderService.NextPrice(rival, Buy);
        if (price is null) return new(TradingVerdict.Hold);

        var newValue = price.Value * Remaining;
        var fee = fees.RelistFee(RemainingValue, newValue);
        if (Buy ? exitPrice is not > 0 || exitPrice > decimal.MaxValue / Remaining : SellBasis is null)
            return new(TradingVerdict.Unchecked, RelistFee: fee);

        decimal Profit(decimal value) => Buy
            ? exitPrice!.Value * Remaining * (1 - fees.SalesTax) - value
            : value * (1 - fees.SalesTax) - SellBasis!.Value;

        var profit = Profit(newValue) - fee;
        var current = Profit(RemainingValue);
        var verdict = TradingVerdict.Hold;
        if (UnitsAhead is { } ahead && currentRow.RecentFills is { Units: > 0 } fills)
        {
            var clears = fills.UnitsPerDay * (decimal)(ExpiresAt - now).TotalDays >= (decimal)ahead + Remaining;
            if (current > 0 && clears) verdict = TradingVerdict.Wait;
            else if (profit > 0) verdict = TradingVerdict.Reprice;
        }
        return new(verdict, verdict == TradingVerdict.Reprice ? price : null, fee, profit, current);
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
public sealed class TradingOrderService(CharacterDataService me, EveSsoService sso, HistoryStore history, TimeProvider? clock = null, SettingsStore? settings = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    internal const string OrdersScope = "esi-markets.read_character_orders.v1";
    private const int BookLimit = 25;
    private const int MaxBookPages = 3;
    private readonly TradingLedger _ledger = new(me, history);
    private readonly TradingFeeService _feeService = new(me);

    internal sealed record PilotOrders(StoredCharacter Pilot, List<CharOrder>? Orders, RestingOrderHistory? Resting = null);

    public IReadOnlyList<StoredCharacter> TradingCharacters =>
        sso.Characters.Where(c => c.Scopes.Contains(OrdersScope)).ToArray();

    internal IReadOnlyList<StoredCharacter> OwnershipRoster
        => sso.Characters.Where(c => c.Scopes.Contains(OrdersScope)
            || settings?.Current.TradingAlts.Contains(c.CharacterId) == true).ToArray();

    internal bool CoversOwnership(IEnumerable<PilotOrders> orders)
    {
        var known = orders.Where(p => p.Orders is not null).Select(p => p.Pilot.GrantId).ToHashSet();
        return OwnershipRoster.All(p => known.Contains(p.GrantId));
    }

    public async Task<TradingReview> ReviewAsync(IReadOnlyList<StoredCharacter> pilots, CancellationToken ct,
        bool includeSummary = false, bool includePricing = true, long? focusOrderId = null, int days = 30)
    {
        if (pilots.Count == 0) return new([], null, []);
        var roster = OwnershipRoster.Concat(pilots).DistinctBy(c => c.CharacterId).ToArray();
        var all = await Task.WhenAll(roster.Select(pilot => ReadOrdersAsync(pilot, ct)));
        return await ReviewOrdersAsync(pilots, all, ct, includeSummary, includePricing, focusOrderId, days);
    }

    internal Task<PilotOrders> ReadOrdersAsync(StoredCharacter pilot, CancellationToken ct) => LoadOrdersAsync(pilot, ct, observe: false);

    internal Task<PilotOrders> ObserveOrdersAsync(StoredCharacter pilot, CancellationToken ct) => LoadOrdersAsync(pilot, ct, observe: true);

    private async Task<PilotOrders> LoadOrdersAsync(StoredCharacter pilot, CancellationToken ct, bool observe)
    {
        if (!pilot.Scopes.Contains(OrdersScope)) return new(pilot, null);
        var page = await TryReadAsync(() => me.GetOpenOrdersPageAsync(pilot, ct), ct);
        var orders = page?.Data;
        RestingOrderHistory? resting = null;
        if (orders is not null && page?.ObservedAt is { } at)
            resting = await TryReadAsync(() => Task.FromResult(observe
                ? history.ObserveRestingOrders(pilot.CharacterId, orders, at)
                : history.ReadRestingOrders(pilot.CharacterId)), ct);
        return new(pilot, orders, resting);
    }

    internal async Task<TradingReview> ReviewOrdersAsync(IReadOnlyList<StoredCharacter> pilots,
        IReadOnlyList<PilotOrders> all, CancellationToken ct, bool includeSummary = false,
        bool includePricing = true, long? focusOrderId = null, int days = 30)
    {
        var selectedIds = pilots.Select(p => p.CharacterId).ToHashSet();
        var selected = all.Where(p => selectedIds.Contains(p.Pilot.CharacterId)).ToArray();
        var missing = selected.Where(p => p.Orders is null).Select(p => p.Pilot.CharacterId).ToArray();
        var ownOrders = all.SelectMany(p => p.Orders ?? []).Select(o => o.OrderId).ToHashSet();
        var ownershipComplete = all.All(p => p.Orders is not null) && CoversOwnership(all);

        var now = _clock.GetUtcNow();
        var keys = selected.SelectMany(p => p.Orders ?? [])
            .Where(o => CanCheck(o) && o.VolumeRemain > 0 && Expires(o) > now)
            .OrderByDescending(o => o.OrderId == focusOrderId)
            .ThenByDescending(o => (decimal)o.Price * o.VolumeRemain)
            .Select(o => (o.RegionId, o.TypeId)).Distinct().Take(BookLimit);
        var books = new ConcurrentDictionary<(long, long), MarketService.OrderBook>();
        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (key, token) =>
            {
                var book = await TryReadAsync(() => me.Market.GetOrderBookAsync(key.RegionId, key.TypeId, MaxBookPages, token), token);
                books[key] = book ?? new([], 0, false, null, null);
            });

        var rows = new List<TradingOrderReview>();
        var until = now.UtcDateTime.Date;
        var from = until.AddDays(-Math.Clamp(days, 1, 3650));
        var performance = new List<TradingLedger.PilotPerformance>();
        var wallets = new List<decimal?>();
        foreach (var (pilot, orders, resting) in selected)
        {
            var active = orders?.Where(o => o.VolumeRemain > 0 && Expires(o) > now).ToList() ?? [];
            var reviews = active.Select(o =>
            {
                books.TryGetValue((o.RegionId, o.TypeId), out var book);
                return Compare(pilot, o, book, ownOrders, now, ownershipComplete);
            }).ToArray();
            var needsQuotes = includePricing && reviews.Any(r => r.Beaten && r.Coverage == TradingBookCoverage.Complete);
            var needsBasis = includePricing && active.Any(o => o.IsBuyOrder != true && !o.IsCorporation);
            var archive = needsBasis
                ? await TryReadAsync(() => Task.FromResult(_ledger.ReadSellBasis(pilot, active)), ct) : null;
            var pricing = needsQuotes ? await _feeService.ForPilotAsync(pilot, ct) : null;
            var bases = needsBasis ? TradingLedger.SellBases(pilot, archive, active, now.UtcDateTime) : null;
            var report = includeSummary ? _ledger.ReadPerformance(pilot.CharacterId, from, until) : null;
            var nameIds = active.SelectMany(o => new[] { o.TypeId, o.LocationId })
                .Concat(report?.BasisGaps.Select(g => g.LocationId) ?? []).Distinct().ToArray();
            var names = nameIds.Length == 0 ? null : await TryReadAsync(() => me.LookupNamesAsync(pilot, nameIds, ct), ct);
            foreach (var (row, order) in reviews.Zip(active))
            {
                var fees = pricing is not null && row.Beaten && row.Coverage == TradingBookCoverage.Complete && !order.IsCorporation
                    ? await pricing.AtAsync(row.LocationId, null, ct) : null;
                var basis = bases?.GetValueOrDefault(row.OrderId);
                rows.Add(row with
                {
                    Item = names?.Name(row.TypeId) ?? $"Type {row.TypeId}",
                    Station = names?.Name(row.LocationId) ?? $"Location {row.LocationId}",
                    Fees = fees, SellBasis = basis?.Cost, BasisGap = basis?.Gap is { } gap
                        ? gap with { Station = names?.Name(row.LocationId) ?? $"Location {row.LocationId}" } : null,
                    RecentFills = includePricing ? TradingLedger.RecentRestingFills(resting, order, now) : null
                });
            }
            if (report is not null)
            {
                performance.Add(report with
                {
                    BasisGaps = report.BasisGaps.Select(g => g with
                    {
                        Pilot = pilot.Name,
                        Station = names?.Name(g.LocationId) ?? $"Location {g.LocationId}"
                    }).ToArray()
                });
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
        IReadOnlySet<long> ownIds, DateTimeOffset now, bool ownershipComplete = true)
    {
        var buy = order.IsBuyOrder == true;
        var comparable = CanCheck(order);
        var row = new TradingOrderReview(order.OrderId, order.TypeId, pilot.CharacterId, pilot.Name, order.LocationId, "", "",
            buy, (decimal)order.Price, order.VolumeRemain, Expires(order), TradingOrderStatus.Unknown, TradingBookCoverage.Unchecked,
            Corporation: order.IsCorporation, OwnershipComplete: ownershipComplete, Comparable: comparable);
        if (!comparable || book is null) return row;
        if (book.TotalPages == 0) return row with { Coverage = TradingBookCoverage.Unavailable };
        row = row with { BookAt = book.ObservedAt, BookUntil = book.FreshUntil };
        if (book.FreshUntil is { } expiry && expiry <= now) return row with { Coverage = TradingBookCoverage.Stale };

        // For a complete comparison the public snapshot must include this version of our order.
        var own = book.Orders.FirstOrDefault(o => o.OrderId == order.OrderId && o.LocationId == order.LocationId
            && o.IsBuyOrder == buy && (decimal)o.Price == row.Price && o.VolumeRemain == row.Remaining);
        var complete = !book.Partial && own is not null && book.ObservedAt.HasValue && book.FreshUntil.HasValue;
        if (!ownershipComplete)
        {
            var prices = book.Orders.Where(o => o.LocationId == order.LocationId && o.IsBuyOrder == buy
                && o.VolumeRemain > 0 && o.Issued.ToUniversalTime().AddDays(o.Duration) > now.UtcDateTime)
                .Select(o => (decimal?)o.Price);
            return row with
            {
                Coverage = complete ? TradingBookCoverage.Complete : TradingBookCoverage.Partial,
                PublicPrice = buy ? prices.Max() : prices.Min()
            };
        }
        var rivals = new List<Models.MarketOrder>();
        foreach (var o in book.Orders.Where(o => o.IsBuyOrder == buy && o.OrderId != order.OrderId && !ownIds.Contains(o.OrderId)
                     && o.VolumeRemain > 0 && o.Issued.ToUniversalTime().AddDays(o.Duration) > now.UtcDateTime))
        {
            if (o.LocationId == order.LocationId) rivals.Add(o);
            else if (buy && o.Range != "station")
            {
                if (o.Range == "region" || o.Range == "solarsystem" && own?.SystemId > 0 && own.SystemId == o.SystemId)
                    rivals.Add(o);
                else if (o.Range != "solarsystem" || own?.SystemId is null or <= 0 || o.SystemId <= 0)
                    return row;
            }
        }
        decimal? rival = rivals.Select(o => (decimal?)o.Price).OrderBy(p => buy ? -p : p).FirstOrDefault();
        bool Better(decimal price) => buy ? price > row.Price : price < row.Price;
        var beaten = rival is { } price && Better(price);
        var status = beaten ? buy ? TradingOrderStatus.Outbid : TradingOrderStatus.Undercut
            : !complete ? TradingOrderStatus.Unknown : rival is null ? TradingOrderStatus.OnlyOrder
            : rival == row.Price ? TradingOrderStatus.Tied : TradingOrderStatus.Best;
        return row with
        {
            Coverage = complete ? TradingBookCoverage.Complete : TradingBookCoverage.Partial,
            Status = status, RivalPrice = complete ? rival : null,
            UnitsAhead = complete ? rivals.Where(o => Better((decimal)o.Price)).Sum(o => o.VolumeRemain) : null
        };
    }

    public static IEnumerable<TradingOrderReview> Sort(IEnumerable<TradingOrderReview> rows, DateTimeOffset now)
        => rows.Where(r => r.ExpiresAt > now).Select(r => r.At(now))
            .OrderBy(r => r.Beaten ? 0 : r.ExpiresAt <= now.AddDays(1) ? 1 : r.Status == TradingOrderStatus.Unknown ? 2 : 3)
            .ThenByDescending(r => r.Beaten ? r.RemainingValue : 0)
            .ThenBy(r => r.ExpiresAt).ThenBy(r => r.OrderId);

    public static bool NeedsReview(TradingOrderReview row, DateTimeOffset now) =>
        row.Beaten || row.Status == TradingOrderStatus.Unknown || row.ExpiresAt <= now.AddDays(1);

    internal Task AddBasisAsync(TradingBasisGap gap, long quantity, decimal unitCost, TradingLotSource source, CancellationToken ct)
        => _ledger.AddBasisAsync(gap, quantity, unitCost, source, ct);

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
