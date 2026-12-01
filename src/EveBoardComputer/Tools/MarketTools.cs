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

    [McpServerTool(Name = "eve_get_market_prices"), Description("Get CCP average and adjusted reference prices.")]
    public static Task<string> GetMarketPrices(
        MarketService svc,
        SearchService search,
        [Description("Comma-separated item type IDs (e.g. '34,35,44992'), max 200")] string typeIds,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(typeIds, nameof(typeIds), 200);
            if (ids.Count == 0)
                throw new ArgumentException("typeIds is required (all ~15k prices would be ~1 MB).", nameof(typeIds));
            var paging = new ReferencePage(new { tool = "eve_get_market_prices", ids }, limit, cursor, ct);
            var wanted = ids.ToHashSet();
            var prices = await svc.GetPricesAsync(ct);
            var names = await search.TryGetNamesAsync(ids, ct);
            var rows = (prices ?? []).Where(p => wanted.Contains(p.TypeId)).OrderBy(p => p.TypeId).Select(p => new
            {
                type_id = p.TypeId,
                name = names.GetValueOrDefault(p.TypeId),
                average_price = Format.IskAmount(p.AveragePrice),
                adjusted_price = Format.IskAmount(p.AdjustedPrice)
            }).ToArray();
            return paging.Rows(rows, new { status = prices is null ? "unavailable" : "available", requested = wanted.Count },
                totalKnown: prices is not null, field: "prices");
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_get_market_summary"), Description("Summarize regional bids, asks, spread, depth and book coverage.")]
    public static Task<string> GetMarketSummary(
        MarketService svc,
        SearchService search,
        [Description(RegionHint)] long regionId,
        [Description("Comma-separated item type IDs, max 20")] string typeIds,
        [Description("Filter orders by origin station or structure ID.")] long? locationId = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(typeIds, nameof(typeIds), MaxSummaryTypes);
            if (ids.Count == 0)
                throw new ArgumentException("typeIds is required.", nameof(typeIds));

            var page = new ReferencePage(new { tool = "eve_get_market_summary", regionId, ids, locationId, detail }, limit, cursor, ct);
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

            return ToolProjection.Decision(new
            {
                order_origin_location_id = locationId,
                order_origin = locationId is { } lid ? names.GetValueOrDefault(lid) : null,
                books_partial = summaries.Count(s => s.Truncated),
                books_unavailable = summaries.Count(s => s.Unavailable),
                items = summaries.Select(s => s.ToOutput(names, MarketService.RegionFor(s.TypeId, regionId))).ToList()
            }, page, detail, "items");
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_get_market_orders"), Description("Page regional orders by item, side or origin. Prices sort within each ESI page.")]
    public static Task<string> GetMarketOrders(
        MarketService svc,
        [Description(RegionHint)] long regionId,
        [Description("buy, sell, or all.")] string orderType = "all",
        [Description("Item type ID.")] long? typeId = null,
        [Description("Starting ESI page (default 1).")] int page = 1,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description("Order origin station or structure ID.")] long? locationId = null,
        CancellationToken ct = default,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
            var paging = new ReferencePage(new { tool = "eve_get_market_orders", regionId, orderType, typeId, page, locationId },
                limit, cursor, ct, upstream: true);
            var upstream = checked(page + (paging.UpstreamPage - 1));
            var result = await svc.GetOrdersPageAsync(regionId, orderType, typeId, upstream, ct);
            IEnumerable<MarketOrder> orders = result.Data ?? [];
            if (locationId is { } loc)
                orders = orders.Where(o => o.LocationId == loc);
            orders = typeId is null ? orders.OrderBy(o => o.OrderId)
                : orders.OrderBy(o => o.IsBuyOrder).ThenBy(o => o.IsBuyOrder ? -o.Price : o.Price).ThenBy(o => o.OrderId);
            var rows = orders.Select(o => new
            {
                order_id = o.OrderId,
                type_id = o.TypeId,
                is_buy = o.IsBuyOrder,
                price = Format.IskAmount(o.Price),
                volume_remain = o.VolumeRemain,
                min_volume = o.MinVolume > 1 ? o.MinVolume : (long?)null,
                location_id = o.LocationId,
                system_id = o.SystemId,
                range = o.Range,
                issued = o.Issued
            }).ToArray();
            var marketRegion = typeId is { } t ? MarketService.RegionFor(t, regionId) : regionId;
            var summary = new
            {
                region_id = marketRegion,
                market = MarketService.MarketScope(marketRegion),
                order_origin_location_id = locationId,
                page = upstream,
                status = result.Data is null ? "unavailable" : rows.Length == 0 ? "no_orders_on_page" : null,
                total_pages = result.TotalPages,
                matching_on_page = result.Data is null ? (int?)null : rows.Length
            };
            return result.Data is null
                ? new { summary.region_id, summary.market, summary.order_origin_location_id, summary.page,
                    summary.status, summary.total_pages, orders = rows }
                : paging.Rows(rows, summary, 25, totalKnown: false, moreUpstream: upstream < result.TotalPages, field: "orders");
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_get_market_history"), Description("Page daily regional prices, volume and order counts.")]
    public static Task<string> GetMarketHistory(
        MarketService svc,
        [Description(RegionHint)] long regionId,
        [Description("Item type ID.")] long typeId,
        [Description("Most recent days to include (default 30, max 400).")] int days = 30,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
            var paging = new ReferencePage(new { tool = "eve_get_market_history", regionId, typeId, days }, limit, cursor, ct);
            var history = await svc.GetHistoryAsync(regionId, typeId, ct);
            if (history is null) return new { status = "unavailable" };
            if (history.Count == 0) return new { status = "no_market_history" };
            var marketRegion = MarketService.RegionFor(typeId, regionId);
            var rows = history.OrderBy(h => h.Date).TakeLast(Math.Min(days, 400)).Select(h => new
            {
                date = h.Date, order_count = h.OrderCount, volume = h.Volume,
                highest = Format.IskAmount(h.Highest), lowest = Format.IskAmount(h.Lowest), average = Format.IskAmount(h.Average)
            }).ToArray();
            return paging.Rows(rows, new { region_id = marketRegion, type_id = typeId, market = MarketService.MarketScope(marketRegion) },
                field: "history");
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_get_types_in_region"), Description("Page type IDs with active orders in a region.")]
    public static Task<string> GetTypesInRegion(
        MarketService svc,
        [Description(RegionHint)] long regionId,
        [Description("Starting ESI page (default 1).")] int page = 1,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
            var paging = new ReferencePage(new { tool = "eve_get_types_in_region", regionId, page }, limit, cursor, ct, upstream: true);
            var upstream = checked(page + (paging.UpstreamPage - 1));
            var ids = await svc.GetTypesInRegionPageAsync(regionId, upstream, ct);
            var summary = new { region_id = regionId, page = upstream, total_pages = ids.TotalPages, ids_on_page = ids.Data?.Count,
                status = ids.Data is null ? "unavailable" : null };
            return paging.Rows(ids.Data?.Order().ToArray() ?? [], summary, 50, totalKnown: false,
                moreUpstream: ids.Data is not null && upstream < ids.TotalPages, field: "type_ids");
        }, cancellationToken: ct);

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
