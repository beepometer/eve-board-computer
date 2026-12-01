using System.Text.Json;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>
/// Service for EVE Market endpoints (prices, orders, history, market groups).
/// All endpoints are public and do not require authentication.
/// </summary>
public sealed class MarketService
{
    private readonly EsiClient _client;

    public MarketService(EsiClient client, UniverseService? universe = null)
    {
        _client = client;
        Universe = universe;
    }

    internal UniverseService? Universe { get; }

    internal static string MarketScope(long regionId) => regionId == GlobalPlexRegion ? "global" : "regional";

    /// <summary>Average and adjusted prices for every item type.</summary>
    public Task<List<MarketPrice>?> GetPricesAsync(CancellationToken ct = default)
        => _client.GetAsync<List<MarketPrice>>("/markets/prices/", ct);

    /// <summary>The global PLEX market: PLEX trades only here, whichever hub you are at (checked 2026-11-29).</summary>
    public const long GlobalPlexRegion = 19000001;

    private static readonly HashSet<long> GlobalMarketTypes = [44992]; // PLEX

    /// <summary>The region whose order book actually holds this item.</summary>
    public static long RegionFor(long typeId, long regionId) => GlobalMarketTypes.Contains(typeId) ? GlobalPlexRegion : regionId;

    public static bool TradesGlobally(long typeId) => GlobalMarketTypes.Contains(typeId);

    public async Task<List<MarketOrder>?> GetOrdersAsync(long regionId, string orderType = "all", long? typeId = null, int page = 1, CancellationToken ct = default)
        => (await GetOrdersPageAsync(regionId, orderType, typeId, page, ct)).Data;

    /// <summary>One page of orders plus the total page count.</summary>
    public Task<EsiPage<List<MarketOrder>>> GetOrdersPageAsync(long regionId, string orderType = "all", long? typeId = null, int page = 1, CancellationToken ct = default)
    {
        var normalizedOrderType = orderType?.Trim().ToLowerInvariant();
        if (normalizedOrderType is not ("buy" or "sell" or "all"))
            throw new ArgumentException("orderType must be 'buy', 'sell' or 'all'.", nameof(orderType));
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);

        if (typeId is { } t)
            regionId = RegionFor(t, regionId);
        var url = $"/markets/{regionId}/orders/?order_type={normalizedOrderType}&page={page}";
        if (typeId.HasValue)
            url += $"&type_id={typeId.Value}";
        return _client.GetPageAsync<List<MarketOrder>>(url, ct);
    }

    /// <summary>
    /// All orders for one type in a region, following pagination up to maxPages.
    /// </summary>
    public async Task<(List<MarketOrder> Orders, int TotalPages, bool Truncated)> GetAllOrdersForTypeAsync(
        long regionId, long typeId, int maxPages = 5, CancellationToken ct = default, bool keepPartial = false)
    {
        var book = await GetOrderBookAsync(regionId, typeId, maxPages, ct, keepPartial);
        return (book.Orders, book.TotalPages, book.Partial);
    }

    internal sealed record OrderBook(List<MarketOrder> Orders, int TotalPages, bool Partial,
        DateTimeOffset? ObservedAt, DateTimeOffset? FreshUntil);

    internal async Task<OrderBook> GetOrderBookAsync(
        long regionId, long typeId, int maxPages, CancellationToken ct, bool keepPartial = true)
    {
        var first = await GetOrdersPageAsync(regionId, "all", typeId, 1, ct);
        if (first.Data is not { } initial) return new([], 0, false, null, null);
        var orders = new List<MarketOrder>(initial);
        var observed = first.ModifiedAt ?? first.ObservedAt;
        var freshUntil = BookExpiry(first);
        var partial = first.TotalPages > maxPages;
        var lastPage = Math.Min(first.TotalPages, maxPages);
        for (var page = 2; page <= lastPage; page++)
        {
            try
            {
                var next = await GetOrdersPageAsync(regionId, "all", typeId, page, ct);
                if (next.Data is null || next.TotalPages != first.TotalPages
                    || first.ModifiedAt != next.ModifiedAt)
                {
                    partial = true;
                    break;
                }
                orders.AddRange(next.Data);
                if (BookExpiry(next) is { } expiry && (freshUntil is null || expiry < freshUntil))
                    freshUntil = expiry;
                if ((next.ModifiedAt ?? next.ObservedAt) is { } at && (observed is null || at < observed))
                    observed = at;
            }
            catch (Exception ex) when (keepPartial && (ex is EsiApiException or JsonException or HttpRequestException or IOException
                || ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                partial = true;
                break;
            }
        }
        var unique = orders.DistinctBy(o => o.OrderId).ToList();
        return new(unique, first.TotalPages, partial || unique.Count != orders.Count, observed, freshUntil);
    }

    private static DateTimeOffset? BookExpiry(EsiPage<List<MarketOrder>> page)
        => page.FreshUntil ?? page.ExpiresAt ?? page.ObservedAt?.AddMinutes(5);

    public async Task<List<MarketHistory>?> GetHistoryAsync(long regionId, long typeId, CancellationToken ct = default)
    {
        try
        {
            return await _client.GetAsync<List<MarketHistory>>($"/markets/{RegionFor(typeId, regionId)}/history/?type_id={typeId}", ct);
        }
        catch (EsiApiException ex) when (ex.StatusCode == 400 && ex.Message.Contains("Type not tradable on market!", StringComparison.Ordinal))
        {
            return [];
        }
    }

    internal async Task<double?> GetDailyVolumeAsync(long regionId, long typeId, CancellationToken ct)
    {
        var history = await CharacterDataService.TryReadAsync(() =>
            _client.GetPageAsync<List<MarketHistory>>($"/markets/{RegionFor(typeId, regionId)}/history/?type_id={typeId}", ct), ct);
        if (history?.Data is not { Count: > 0 } data || !CharacterDataService.IsFresh(history)) return null;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // The last full UTC day may still be awaiting ESI publication.
        var end = DateOnly.FromDateTime((history.ModifiedAt ?? history.ObservedAt)!.Value.UtcDateTime);
        var start = end.AddDays(-30);
        if (end < today.AddDays(-1) || end > today) return null;
        var volumes = new Dictionary<DateOnly, long>();
        foreach (var day in data)
        {
            if (!DateOnly.TryParseExact(day.Date, "yyyy-MM-dd", out var date)
                || day.Volume < 0 || !volumes.TryAdd(date, day.Volume)) return null;
        }
        return volumes.Keys.Min() <= start
            ? volumes.Where(d => d.Key >= start && d.Key < end).Sum(d => (double)d.Value) / 30
            : null;
    }

    public Task<List<long>?> GetMarketGroupsAsync(CancellationToken ct = default)
        => _client.GetAsync<List<long>>("/markets/groups/", ct);

    public Task<MarketGroup?> GetMarketGroupAsync(long marketGroupId, CancellationToken ct = default)
        => _client.GetAsync<MarketGroup>($"/markets/groups/{marketGroupId}/", ct);

    public Task<EsiPage<List<long>>> GetTypesInRegionPageAsync(long regionId, int page = 1, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        return _client.GetPageAsync<List<long>>($"/markets/{regionId}/types/?page={page}", ct);
    }

    /// <summary>Type IDs that have active market orders in the region.</summary>
    public Task<List<long>?> GetTypesInRegionAsync(long regionId, int page = 1, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        return _client.GetAsync<List<long>>($"/markets/{regionId}/types/?page={page}", ct);
    }
}
