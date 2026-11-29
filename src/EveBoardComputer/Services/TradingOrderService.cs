using System.Collections.Concurrent;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Services;

public enum TradingOrderStatus { Unknown, Undercut, Outbid, Tied, Best, OnlyOrder }
public enum TradingBookCoverage { Unchecked, Unavailable, Partial, Complete, Stale }

public sealed record TradingFees(decimal BrokerRate, decimal RelistDiscount, decimal SalesTax);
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
        var fee = Math.Max(100m, fees.BrokerRate * (Math.Max(0, newValue - RemainingValue) + (1 - fees.RelistDiscount) * newValue));
        // Break-even on the remaining units. A buy uses a pilot-supplied gross, immediate resale price.
        var profit = Buy
            ? exitPrice!.Value * Remaining * (1 - fees.SalesTax) - newValue - fee
            : newValue * (1 - fees.SalesTax) - SellBasis!.Value - fee;
        return profit < 0 ? new(null, fee, Hold: true) : new(price, fee);
    }
}

public sealed record TradingSummary(decimal? Wallet, decimal? BuyEscrow, double? Gross, double? ProfitPerDay,
    DateTime? ProfitFrom, DateTime? ProfitUntil, double? NetWorth, DateTime? WorthAt, IReadOnlyList<double?> WorthByDay);

public sealed record TradingReview(IReadOnlyList<TradingOrderReview> Orders, decimal? BuyEscrow,
    IReadOnlyList<long> UnavailablePilots, TradingSummary? Summary = null);

/// <summary>Station order review for the desktop, MCP and the Inbox watcher.</summary>
public sealed class TradingOrderService(CharacterDataService me, EveSsoService sso, HistoryStore history, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    internal const string OrdersScope = "esi-markets.read_character_orders.v1";
    private const int BookLimit = 25;
    private const int MaxBookPages = 3;
    private const int SummaryDays = 30;
    private const long Accounting = 16622, BrokerRelations = 3446, AdvancedBrokerRelations = 16597;

    internal sealed record PilotOrders(StoredCharacter Pilot, List<CharOrder>? Orders);
    private sealed record Fills(List<EconomyTools.Transaction> Transactions, DateTime From, DateTime Until);
    private sealed record PilotPricing(Fills? Fills, CharSkills? Skills, List<StrategyTools.Standing>? Standings);

    public IReadOnlyList<StoredCharacter> TradingCharacters =>
        sso.Characters.Where(c => c.Scopes.Contains(OrdersScope)).ToArray();

    public async Task<TradingReview> ReviewAsync(IReadOnlyList<StoredCharacter> pilots, CancellationToken ct,
        bool includeSummary = false, bool includePricing = true, long? focusOrderId = null)
    {
        if (pilots.Count == 0) return new([], null, []);
        var roster = TradingCharacters.Concat(pilots).DistinctBy(c => c.CharacterId).ToArray();
        var all = await Task.WhenAll(roster.Select(pilot => ReadOrdersAsync(pilot, ct)));
        return await ReviewOrdersAsync(pilots, all, ct, includeSummary, includePricing, focusOrderId);
    }

    internal async Task<PilotOrders> ReadOrdersAsync(StoredCharacter pilot, CancellationToken ct)
        => new(pilot, await TryRead(() => me.GetAsync<List<CharOrder>>(pilot, "orders", ct), ct));

    internal async Task<TradingReview> ReviewOrdersAsync(IReadOnlyList<StoredCharacter> pilots,
        IReadOnlyList<PilotOrders> all, CancellationToken ct, bool includeSummary = false,
        bool includePricing = true, long? focusOrderId = null)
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
                    var book = await TryRead(() => me.Market.GetOrderBookAsync(key.RegionId, key.TypeId, MaxBookPages, token), token);
                    books[key] = book ?? new([], 0, false, null, null);
                });
        }

        var needFees = includePricing && books.Values.Any(b => b.TotalPages > 0 && !b.Partial);
        var sde = needFees ? await TryRead(() => me.Universe.LiteAsync(ct), ct) : null;
        var rows = new List<TradingOrderReview>();
        var pilotFills = new List<Fills?>();
        var wallets = new List<decimal?>();
        foreach (var (pilot, orders) in selected)
        {
            var active = orders?.Where(o => o.VolumeRemain > 0 && Expires(o) > now).ToList() ?? [];
            var reviews = active.Select(o =>
            {
                books.TryGetValue((o.RegionId, o.TypeId), out var book);
                return Compare(pilot, o, book, ownOrders, now);
            }).ToArray();
            var pricing = needFees && reviews.Any(r => r.Beaten && r.Coverage == TradingBookCoverage.Complete)
                ? await LoadPricing(pilot, includeSummary || reviews.Any(r => !r.Buy && r.Beaten), now, ct)
                : new(includeSummary ? await LoadFills(pilot, now, ct) : null, null, null);
            var bases = SellBases(active, pricing.Fills);
            var names = active.Count == 0 ? null : await TryRead(() => me.LookupNamesAsync(pilot,
                active.Select(o => o.TypeId).Concat(active.Select(o => o.LocationId)), ct), ct);
            var stations = new Dictionary<long, Station?>();
            foreach (var (row, order) in reviews.Zip(active))
            {
                var fees = row.Beaten && row.Coverage == TradingBookCoverage.Complete && !order.IsCorporation
                    ? await FeesAt(row.LocationId, pricing, sde, stations, ct) : null;
                rows.Add(row with
                {
                    Item = names?.Name(row.TypeId) ?? $"Type {row.TypeId}",
                    Station = names?.Name(row.LocationId) ?? $"Location {row.LocationId}",
                    Fees = fees, SellBasis = bases.GetValueOrDefault(row.OrderId)
                });
            }
            if (includeSummary)
            {
                pilotFills.Add(pricing.Fills);
                wallets.Add(await TryRead(() => me.GetAsync<decimal?>(pilot, "wallet", ct), ct));
            }
        }

        var buys = selected.SelectMany(p => p.Orders ?? []).Where(o => o.IsBuyOrder == true && !o.IsCorporation
            && o.VolumeRemain > 0 && Expires(o) > now).ToArray();
        decimal? escrow = selected.Length > 0 && missing.Length == 0 && buys.All(o => o.Escrow.HasValue)
            ? buys.Sum(o => (decimal)o.Escrow!.Value) : null;
        var summary = includeSummary ? BuildSummary(pilots, wallets, escrow, pilotFills, now) : null;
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

    private async Task<PilotPricing> LoadPricing(StoredCharacter pilot, bool loadFills, DateTimeOffset now, CancellationToken ct)
    {
        var skills = TryRead(() => me.GetAsync<CharSkills>(pilot, "skills", ct), ct);
        var standings = TryRead(() => me.GetAsync<List<StrategyTools.Standing>>(pilot, "standings", ct), ct);
        var fills = loadFills ? await LoadFills(pilot, now, ct) : null;
        return new(fills, await skills, await standings);
    }

    private async Task<TradingFees?> FeesAt(long stationId, PilotPricing pricing, SdeLite? sde,
        Dictionary<long, Station?> stations, CancellationToken ct)
    {
        if (sde is null || pricing.Skills is not { } skills || pricing.Standings is not { } standings) return null;
        if (!stations.TryGetValue(stationId, out var station))
            stations[stationId] = station = await TryRead(() => me.Universe.GetStationAsync(stationId, ct), ct);
        if (station?.Owner is not { } owner || !sde.CorpNames.ContainsKey(owner)) return null;

        int Level(long skillId) => skills.Skills.FirstOrDefault(s => s.SkillId == skillId)?.ActiveLevel ?? 0;
        decimal Standing(long id, string type) => (decimal)(standings.FirstOrDefault(s => s.FromId == id && s.FromType == type)?.Value ?? 0);
        var faction = sde.CorpFaction.GetValueOrDefault(owner);
        var broker = Math.Max(0.01m, 0.03m - 0.003m * Level(BrokerRelations)
            - 0.0003m * Standing(faction, "faction") - 0.0002m * Standing(owner, "npc_corp"));
        return new(broker, 0.5m + 0.06m * Level(AdvancedBrokerRelations), 0.075m * (1 - 0.11m * Level(Accounting)));
    }

    private async Task<Fills?> LoadFills(StoredCharacter pilot, DateTimeOffset now, CancellationToken ct)
    {
        var first = await TryRead(() => me.GetPageAsync<List<EconomyTools.Transaction>>(pilot, "wallet/transactions", ct), ct);
        if (first?.Data is not { } data || first.ObservedAt is not { } observed
            || (first.FreshUntil ?? first.ExpiresAt) <= now) return null;
        var transactions = data.DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var cutoff = now.UtcDateTime.Date.AddDays(-SummaryDays);
        var from = data.MinBy(t => t.Id);
        // ESI's cursor is inclusive. De-duplicate the boundary and stop on a repeated cursor.
        for (var page = 1; page < 4 && from is { } cursor && cursor.Date.UtcDateTime >= cutoff; page++)
        {
            var next = await TryRead(() => me.GetAsync<List<EconomyTools.Transaction>>(
                pilot, $"wallet/transactions?from_id={cursor.Id}", ct), ct);
            if (next is null || !next.Any(t => t.Id == cursor.Id)) break;
            foreach (var t in next) transactions.TryAdd(t.Id, t);
            from = next.MinBy(t => t.Id);
            if (from is null || from.Id >= cursor.Id) break;
        }
        // Bound the reporting window by the oldest observed trade, excluding the first partial UTC day.
        var start = transactions.Count == 0 ? observed.UtcDateTime.Date
            : transactions.Values.Min(t => t.Date).UtcDateTime.Date.AddDays(1);
        var until = observed.UtcDateTime.Date;
        return new(transactions.Values.Where(t => t.IsPersonal).ToList(), start > cutoff ? start : cutoff, until);
    }

    private static Dictionary<long, decimal?> SellBases(IEnumerable<CharOrder> orders, Fills? fills)
    {
        var result = new Dictionary<long, decimal?>();
        if (fills is null) return result;
        var trades = fills.Transactions.ToLookup(t => (t.TypeId, t.LocationId));
        foreach (var group in orders.Where(o => o.IsBuyOrder != true && !o.IsCorporation).GroupBy(o => (o.TypeId, o.LocationId)))
        {
            var lots = EconomyTools.MatchSalesInWindow(trades[group.Key], DateTime.MinValue, DateTime.MaxValue).Remaining;
            foreach (var order in group.OrderBy(o => o.Issued).ThenBy(o => o.OrderId))
            {
                var (filled, basis) = EconomyTools.ConsumeLots(lots, order.VolumeRemain);
                if (filled == order.VolumeRemain) result[order.OrderId] = (decimal)basis;
            }
        }
        return result;
    }

    private TradingSummary BuildSummary(IReadOnlyList<StoredCharacter> pilots, List<decimal?> wallets, decimal? escrow,
        List<Fills?> fills, DateTimeOffset now)
    {
        var covered = fills.Count != 0 && fills.All(f => f is not null);
        var from = covered ? fills.Max(f => f!.From) : (DateTime?)null;
        var until = covered ? fills.Min(f => f!.Until) : (DateTime?)null;
        double? gross = null;
        double? perDay = null;
        if (from is { } start && until is { } end && end > start)
        {
            var results = fills.SelectMany(f => f!.Transactions.GroupBy(t => t.TypeId)
                .Select(g => EconomyTools.MatchSalesInWindow(g, start, end))).ToArray();
            if (results.All(r => r.Unmatched == 0))
            {
                gross = results.Sum(r => r.Profit);
                perDay = gross / (end - start).Days;
            }
        }

        var firstDay = now.UtcDateTime.Date.AddDays(1 - SummaryDays);
        var snapshots = pilots.Select(ReadSnapshots).ToArray();
        var latest = snapshots.Select(s => s.MaxBy(x => x.Time)).ToArray();
        var current = latest.Length > 0 && latest.All(s => s?.NetWorth is not null && s.Time.Date == latest[0]!.Time.Date)
            ? latest.Sum(s => s!.NetWorth) : null;
        var byPilotDay = snapshots.Select(s => s.Where(x => x.NetWorth.HasValue).GroupBy(x => x.Time.Date)
            .ToDictionary(g => g.Key, g => g.MaxBy(x => x.Time)!.NetWorth!.Value)).ToArray();
        var trend = Enumerable.Range(0, SummaryDays).Select(day =>
        {
            var date = firstDay.AddDays(day);
            return byPilotDay.Length > 0 && byPilotDay.All(p => p.ContainsKey(date))
                ? byPilotDay.Sum(p => p[date]) : (double?)null;
        }).ToArray();
        return new(wallets.Count > 0 && wallets.All(w => w.HasValue) ? wallets.Sum() : null,
            escrow, gross, perDay, from, until, current, current is null ? null : latest.Min(s => s!.Time), trend);

        List<Snapshot> ReadSnapshots(StoredCharacter pilot)
        {
            try { return history.Snapshots(pilot.CharacterId, firstDay); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }
    }

    private static async Task<T?> TryRead<T>(Func<Task<T?>> read, CancellationToken ct)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is EsiApiException or SsoException or NotLoggedInException or HttpRequestException
            or JsonException or IOException or UnauthorizedAccessException or ArgumentException || SdeService.IsInvalidArchive(ex)
            || ex is OperationCanceledException && !ct.IsCancellationRequested) { return default; }
    }
}
