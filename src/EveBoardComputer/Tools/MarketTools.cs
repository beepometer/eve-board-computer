using System.ComponentModel;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools for EVE Online market data. Raw ESI market responses are huge
/// (all prices ≈ 1 MB, one page of Jita orders ≈ 240 KB), so every tool here
/// filters or summarizes server-side before anything reaches the model.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class MarketTools
{
    private const string RegionHint =
        "Common region IDs: 10000002 The Forge (Jita), 10000043 Domain (Amarr), 10000032 Sinq Laison (Dodixie), " +
        "10000042 Metropolis (Hek), 10000030 Heimatar (Rens). PLEX trades ONLY in the global PLEX market, region 19000001.";

    private const int MaxSummaryTypes = 20;

    [McpServerTool(Name = "eve_get_market_prices"), Description("Get CCP's average and adjusted prices for specific item types (the values used for insurance and industry job costs; not live order prices — use eve_get_market_summary for those).")]
    public static Task<string> GetMarketPrices(
        MarketService svc,
        SearchService search,
        [Description("Comma-separated item type IDs (e.g. '34,35,44992'), max 200")] string typeIds,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(typeIds, nameof(typeIds), 200);
            if (ids.Count == 0)
                throw new ArgumentException("typeIds is required (all ~15k prices would be ~1 MB).", nameof(typeIds));
            var wanted = ids.ToHashSet();
            var prices = (await svc.GetPricesAsync(ct) ?? []).Where(p => wanted.Contains(p.TypeId)).ToList();
            var names = await search.TryGetNamesAsync(ids, ct);
            return prices.Select(p => new
            {
                type_id = p.TypeId,
                name = names.GetValueOrDefault(p.TypeId),
                average_price = Format.IskAmount(p.AveragePrice),
                adjusted_price = Format.IskAmount(p.AdjustedPrice)
            }).ToList();
        });

    [McpServerTool(Name = "eve_get_market_summary"), Description("Live order-book summary for one or more items in a region: best sell/buy price, spread, depth near the best price, and where the best order sits. The fastest way to price-check items. " + RegionHint)]
    public static Task<string> GetMarketSummary(
        MarketService svc,
        SearchService search,
        [Description("The region ID")] long regionId,
        [Description("Comma-separated item type IDs, max 20")] string typeIds,
        [Description("Optional: filter by order origin at this station/structure (e.g. 60003760 = Jita IV - Moon 4 - Caldari Navy Assembly Plant, 60008494 = Amarr VIII (Oris) - Emperor Family Academy)")] long? locationId = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(typeIds, nameof(typeIds), MaxSummaryTypes);
            if (ids.Count == 0)
                throw new ArgumentException("typeIds is required.", nameof(typeIds));

            var books = await Task.WhenAll(ids.Select(id => CharacterDataService.TryReadAsync(
                () => svc.GetOrderBookAsync(regionId, id, 5, ct), ct)));
            var summaries = ids.Zip(books, (id, book) =>
            {
                if (book is null || book.TotalPages == 0) return new TypeSummary(id, null, null, false, Unavailable: true);
                IReadOnlyCollection<MarketOrder> orders = locationId is { } loc
                    ? book.Orders.Where(o => o.LocationId == loc).ToList()
                    : book.Orders;
                return BuildSummary(id, orders, book.Partial);
            }).ToList();

            var nameIds = ids.Concat(summaries.SelectMany(s => s.LocationIds))
                .Concat(ids.Select(id => MarketService.RegionFor(id, regionId)));
            if (locationId is { } l)
                nameIds = nameIds.Append(l);
            var names = await search.TryGetNamesAsync(nameIds, ct);

            return new
            {
                order_origin_location_id = locationId,
                order_origin = locationId is { } lid ? names.GetValueOrDefault(lid) : null,
                items = summaries.Select(s => s.ToOutput(names, MarketService.RegionFor(s.TypeId, regionId))).ToList()
            };
        });

    [McpServerTool(Name = "eve_get_market_orders"), Description("Individual market orders in a region, best price first when typeId is given (cheapest sells, then highest buys). Returns at most `limit` orders plus the total page count. Prefer eve_get_market_summary unless you need individual orders. " + RegionHint)]
    public static Task<string> GetMarketOrders(
        MarketService svc,
        [Description("The region ID")] long regionId,
        [Description("Filter by order type: 'buy', 'sell', or 'all' (default: 'all')")] string orderType = "all",
        [Description("Optional (strongly recommended): item type ID")] long? typeId = null,
        [Description("Page number (default: 1). ESI pages hold up to 1000 orders.")] int page = 1,
        [Description("Max orders to return (default 25, max 200)")] int limit = 25,
        [Description("Optional: filter by order origin station/structure ID")] long? locationId = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
            limit = Math.Min(limit, 200);
            var result = await svc.GetOrdersPageAsync(regionId, orderType, typeId, page, ct);
            IEnumerable<MarketOrder> orders = result.Data ?? [];
            if (locationId is { } loc)
                orders = orders.Where(o => o.LocationId == loc);
            if (typeId is not null)
                orders = orders.OrderBy(o => o.IsBuyOrder).ThenBy(o => o.IsBuyOrder ? -o.Price : o.Price);
            var list = orders.ToList();
            var marketRegion = typeId is { } t ? MarketService.RegionFor(t, regionId) : regionId;
            return new
            {
                region_id = marketRegion,
                market = MarketService.MarketScope(marketRegion),
                order_origin_location_id = locationId,
                page,
                status = result.Data is null ? "unavailable" : list.Count == 0 ? "no_orders_on_page" : null,
                total_pages = result.TotalPages,
                matching_on_page = list.Count,
                returned = Math.Min(limit, list.Count),
                orders = list.Take(limit).Select(o => new
                {
                    type_id = o.TypeId,
                    is_buy = o.IsBuyOrder,
                    price = Format.IskAmount(o.Price),
                    volume_remain = o.VolumeRemain,
                    min_volume = o.MinVolume > 1 ? o.MinVolume : (long?)null,
                    location_id = o.LocationId,
                    system_id = o.SystemId,
                    range = o.Range,
                    issued = o.Issued
                }).ToList()
            };
        });

    [McpServerTool(Name = "eve_get_market_history"), Description("Daily market history (average/high/low price, volume, order count) for an item type in a region, newest last. " + RegionHint)]
    public static Task<string> GetMarketHistory(
        MarketService svc,
        [Description("The region ID")] long regionId,
        [Description("The item type ID")] long typeId,
        [Description("How many most recent days to return (default 30, max 400)")] int days = 30,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
            var history = await svc.GetHistoryAsync(regionId, typeId, ct);
            return history switch
            {
                null => new { status = "unavailable" },
                { Count: 0 } => new { status = "no_market_history" },
                _ => history.TakeLast(Math.Min(days, 400)).Select(h => new
                {
                    date = h.Date, order_count = h.OrderCount, volume = h.Volume,
                    highest = Format.IskAmount(h.Highest), lowest = Format.IskAmount(h.Lowest), average = Format.IskAmount(h.Average)
                }).ToList()
            };
        });

    [McpServerTool(Name = "eve_get_market_group"), Description("Get details about a specific market group including its name, description, parent group, and child type IDs.")]
    public static Task<string> GetMarketGroup(
        MarketService svc,
        [Description("The market group ID")] long marketGroupId,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(() => svc.GetMarketGroupAsync(marketGroupId, ct), "Market group not found.");

    [McpServerTool(Name = "eve_get_types_in_region"), Description("Get a page of type IDs that have active market orders in a region, plus the total page count.")]
    public static Task<string> GetTypesInRegion(
        MarketService svc,
        [Description("The region ID")] long regionId,
        [Description("Page number (default: 1)")] int page = 1,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = await svc.GetTypesInRegionPageAsync(regionId, page, ct);
            return new { page, total_pages = ids.TotalPages, type_ids = ids.Data ?? [] };
        });

    // ---- summary helpers ----

    internal sealed record SideSummary(double Best, long BestLocationId, int Orders, long TotalVolume, long VolumeNearBest);

    internal sealed record TypeSummary(long TypeId, SideSummary? Sell, SideSummary? Buy, bool Truncated, bool Unavailable = false)
    {
        public IEnumerable<long> LocationIds =>
            new[] { Sell?.BestLocationId, Buy?.BestLocationId }.OfType<long>();

        public object ToOutput(Dictionary<long, string> names, long marketRegion) => new
        {
            type_id = TypeId,
            region_id = marketRegion,
            market = MarketService.MarketScope(marketRegion),
            region = names.GetValueOrDefault(marketRegion),
            name = names.GetValueOrDefault(TypeId),
            sell = Side(Sell, names),
            buy = Side(Buy, names),
            spread_pct = Sell is not null && Buy is not null && Sell.Best > 0
                ? Math.Round((Sell.Best - Buy.Best) / Sell.Best * 100, 2)
                : (double?)null,
            status = Unavailable ? "unavailable" : Truncated ? "partial" : Sell is null && Buy is null ? "no_orders" : null,
            note = Truncated ? "summary covers part of the order book"
                : !Unavailable && Sell is null && Buy is null ? "no orders"
                : null
        };

        private static object? Side(SideSummary? s, Dictionary<long, string> names) => s is null ? null : new
        {
            best_price = Format.IskAmount(s.Best),
            best_location_id = s.BestLocationId,
            best_location = names.GetValueOrDefault(s.BestLocationId),
            orders = s.Orders,
            total_volume = s.TotalVolume,
            volume_within_5pct_of_best = s.VolumeNearBest
        };
    }

    internal static TypeSummary BuildSummary(long typeId, IReadOnlyCollection<MarketOrder> orders, bool truncated)
    {
        var sells = orders.Where(o => !o.IsBuyOrder).OrderBy(o => o.Price).ToList();
        var buys = orders.Where(o => o.IsBuyOrder).OrderByDescending(o => o.Price).ToList();

        static SideSummary? Summarize(List<MarketOrder> side, bool isBuy)
        {
            if (side.Count == 0)
                return null;
            var best = side[0];
            var bound = isBuy ? best.Price * 0.95 : best.Price * 1.05;
            var near = side.Where(o => isBuy ? o.Price >= bound : o.Price <= bound).Sum(o => o.VolumeRemain);
            return new SideSummary(best.Price, best.LocationId, side.Count, side.Sum(o => o.VolumeRemain), near);
        }

        return new TypeSummary(typeId, Summarize(sells, false), Summarize(buys, true), truncated);
    }
}
