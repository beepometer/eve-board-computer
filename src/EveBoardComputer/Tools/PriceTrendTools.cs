using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// "Is this price unusual?" from Mokaam (mokaam.dk): precomputed weekly, monthly, quarterly and
/// yearly averages, VWAP, volume and 52-week range per item and region, plus the live best
/// buy and sell from EVE Tycoon. Both are free community services: batched and gentle.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class PriceTrendTools
{
    [McpServerTool(Name = "eve_price_trend"), Description("Compare hub quotes with historical averages, VWAP and the 52-week range.")]
    public static Task<string> PriceTrend(
        SdeService sdeService,
        IHttpClientFactory httpFactory,
        [Description("Item names, comma-separated (max 20), e.g. 'PLEX, Large Skill Injector, Small Focused Pulse Laser II'")] string items,
        [Description("Hub: jita (default), amarr, dodixie, rens, hek")] string? hub = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var h = MarketAdvisorTools.ResolveHub(hub);
            var page = new ReferencePage(new { tool = "eve_price_trend", items, hub = h.Key, detail }, limit, cursor, ct);
            var requested = items.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var names = requested.Take(20);
            var ids = names.Select(n => (Name: n, Id: sde.TryResolveType(n)?.Id)).ToList();
            var unknown = ids.Where(i => i.Id is null).Select(i => i.Name).ToList();
            var known = ids.Where(i => i.Id is not null).Select(i => i.Id!.Value).ToList();
            if (known.Count == 0) throw new ArgumentException("None of those names is a known item.");

            var reads = Caches.GetValue(httpFactory, factory => new MarketReads(factory));
            var stats = new Dictionary<long, JsonElement>();
            var historyRegions = new HashSet<long>();
            foreach (var group in known.GroupBy(id => MarketService.RegionFor(id, h.RegionId)))
            {
                var url = $"https://mokaam.dk/API/market/items?regionid={group.Key}&typeid={string.Join(',', group.Distinct().Order())}";
                var read = await reads.GetAsync(url, ct);
                if (read.Throttled) break;
                var response = read.Data;
                if (response.ValueKind != JsonValueKind.Object || response.TryGetProperty("error", out _)) continue;
                historyRegions.Add(group.Key);
                foreach (var id in group)
                    if (response.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out var row)) stats[id] = row;
            }

            var results = new List<object>();
            var liveThrottled = false;
            foreach (var id in known)
            {
                var region = MarketService.RegionFor(id, h.RegionId);
                var liveUrl = $"https://evetycoon.com/api/v1/market/stats/{region}/{id}" + (region == h.RegionId ? $"?locationId={h.StationId}" : "");
                var read = liveThrottled ? default : await reads.GetAsync(liveUrl, ct);
                liveThrottled |= read.Throttled;
                var live = read.Data;
                var bestSell = Price(live, "minSell");
                var bestBuy = Price(live, "maxBuy");
                var liveStatus = bestSell is not null || bestBuy is not null ? null
                    : Num(live, "minSell") == 0 && Num(live, "maxBuy") == 0 ? "no_orders" : "unavailable";

                stats.TryGetValue(id, out var m);
                var lastData = m.ValueKind == JsonValueKind.Object && m.TryGetProperty("last_data", out var ld)
                    && ld.ValueKind == JsonValueKind.String ? ld.GetString() : null;
                var dataDate = DateOnly.TryParseExact(lastData, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? lastData : null;
                // Mokaam sends a per-item error and zero-filled statistics for nonmarketable types.
                var historyStatus = dataDate is not null ? null
                    : historyRegions.Contains(region) && (lastData == "ERROR: 400" || m.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                        ? "no_market_history" : "unavailable";
                if (dataDate is null) m = default;

                var week = Price(m, "avg_price_week");
                var month = Price(m, "avg_price_month");
                var quarterAverage = Price(m, "avg_price_quarter");
                var year = Price(m, "avg_price_year");
                var quarterVwap = Price(m, "vwap_quarter");
                var quarter = quarterVwap ?? quarterAverage;
                var low = Price(m, "_52w_low");
                var high = Price(m, "_52w_high");
                var previous = Price(m, "avg_price_yesterday");
                var buy = Compare(bestSell, quarter, forSale: false);
                var sell = Compare(bestBuy, quarter, forSale: true);
                var historical = bestSell is null && bestBuy is null && dataDate is not null
                    ? Compare(previous, quarter, forSale: null)
                    : null;
                var now = bestSell ?? bestBuy;
                results.Add(new
                {
                    item = sde.Types[id].Name,
                    market = region == MarketService.GlobalPlexRegion ? "global PLEX market" : h.Name,
                    history_status = historyStatus,
                    live_status = liveStatus,
                    best_sell = Format.IskAmount(bestSell),
                    best_buy = Format.IskAmount(bestBuy),
                    buy_now = buy,
                    instant_sell = sell,
                    historical_comparison = historical is null ? null : new { data_date = dataDate, previous_daily_average = Format.IskAmount(previous), comparison = historical },
                    comparison_baseline = buy is null && sell is null && historical is null ? null
                        : quarterVwap is not null ? "vwap_quarter" : "avg_price_quarter",
                    position_in_52w_range_pct = now is { } q && low is { } l && high is { } hi && hi > l ? Math.Clamp(Math.Round(100 * (q - l) / (hi - l)), 0, 100) : (double?)null,
                    extreme = now is { } e && low is { } l2 && e <= l2 ? "at or below its 52-week low" : now is { } e2 && high is { } h2 && e2 >= h2 ? "at or above its 52-week high" : null,
                    average = week.HasValue || month.HasValue || quarterAverage.HasValue || year.HasValue
                        ? new { week = Format.IskAmount(week), month = Format.IskAmount(month),
                            quarter = Format.IskAmount(quarterAverage), year = Format.IskAmount(year) } : null,
                    vwap_quarter = Format.IskAmount(quarterVwap),
                    low_52w = Format.IskAmount(low),
                    high_52w = Format.IskAmount(high),
                    daily_volume_week = Num(m, "vol_week") is >= 0 and var volume ? volume : (double?)null,
                    volatility_month = Num(m, "std_dev_month") is >= 0 and var sd && month is { } am ? $"{100 * sd / am:0.#}%" : null,
                    data_date = dataDate
                });
            }
            return ToolProjection.Decision(new
            {
                types_omitted = Math.Max(0, requested.Length - 20),
                hub = h.Name,
                items = results,
                unknown = unknown.Count > 0 ? unknown : null,
                sources = "Live prices: EVE Tycoon. History: Mokaam (daily, from 12:05 UTC). Both are free community services."
            }, page, detail, "items", 5, preview: ["/unknown"]);
        }, cancellationToken: ct);

    internal sealed record Comparison(double vs_quarter_pct, string? verdict);

    internal static Comparison? Compare(double? price, double? quarter, bool? forSale)
    {
        if (price is not { } p || quarter is not > 0) return null;
        var diff = (p - quarter.Value) / quarter.Value * 100;
        var verdict = Math.Abs(diff) < 3 ? "near quarterly average"
            : forSale is true ? (diff > 0 ? "favorable sell bid" : "low sell bid")
            : forSale is false ? (diff < 0 ? "favorable buy price" : "high buy price")
            : null;
        return new Comparison(Math.Round(diff, 1), verdict);
    }

    private static readonly ConditionalWeakTable<IHttpClientFactory, MarketReads> Caches = new();
    private readonly record struct MarketRead(JsonElement Data, bool Throttled = false);

    private sealed class MarketReads(IHttpClientFactory factory)
    {
        private readonly HttpClient _http = ThirdPartyHttp.Create(factory);
        private readonly object _gate = new();
        private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 512 });
        private readonly Dictionary<string, Task<MarketRead>> _pending = [];

        internal Task<MarketRead> GetAsync(string url, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_cache.TryGetValue<MarketRead>(url, out var cached)) return Task.FromResult(cached);
                if (!_pending.TryGetValue(url, out var pending))
                {
                    var completion = new TaskCompletionSource<MarketRead>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pending[url] = pending = completion.Task;
                    _ = ReadAsync(url, completion);
                }
                return pending.WaitAsync(ct);
            }
        }

        private async Task ReadAsync(string url, TaskCompletionSource<MarketRead> completion)
        {
            try
            {
                using var response = await _http.GetAsync(url);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    completion.SetResult(new(default, Throttled: true));
                    return;
                }
                response.EnsureSuccessStatusCode();
                var result = new MarketRead(JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync()));
                var now = DateTimeOffset.UtcNow;
                var date = response.Headers.Date ?? now;
                var age = response.Headers.Age ?? TimeSpan.Zero;
                if (now - date > age) age = now - date;
                var policy = response.Headers.CacheControl;
                var ttl = (policy?.MaxAge ?? response.Content.Headers.Expires - date) - age;
                if (ttl is null && new Uri(url).Host == "mokaam.dk")
                {
                    var nextUpdate = new DateTimeOffset(now.UtcDateTime.Date.AddHours(12).AddMinutes(5), TimeSpan.Zero);
                    ttl = (nextUpdate > now ? nextUpdate : nextUpdate.AddDays(1)) - now;
                }
                if (result.Data.ValueKind == JsonValueKind.Object && !result.Data.TryGetProperty("error", out _)
                    && policy?.NoStore != true && policy?.NoCache != true && ttl is { } fresh && fresh > TimeSpan.Zero)
                    _cache.Set(url, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = fresh });
                completion.SetResult(result);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                completion.SetResult(default);
            }
            catch (Exception ex) { completion.SetException(ex); }
            finally
            {
                lock (_gate) _pending.Remove(url);
            }
        }
    }

    private static double? Price(JsonElement e, string name) => Num(e, name) is > 0 and var price ? price : null;

    private static double? Num(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
           && v.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
