using System.ComponentModel;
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
    [McpServerTool(Name = "eve_price_trend"), Description("Is this a good time to buy or sell? For items by name at a trade hub: the live best buy and sell (EVE Tycoon), against last week's, month's, quarter's and year's average prices and VWAP, the 52-week low and high, where today sits in that range, daily volume and volatility (Mokaam). PLEX uses the global PLEX market automatically.")]
    public static Task<string> PriceTrend(
        SdeService sdeService,
        IHttpClientFactory httpFactory,
        [Description("Item names, comma-separated (max 20), e.g. 'PLEX, Large Skill Injector, Small Focused Pulse Laser II'")] string items,
        [Description("Hub: jita (default), amarr, dodixie, rens, hek")] string? hub = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var h = MarketAdvisorTools.ResolveHub(hub);
            var names = items.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
            var ids = names.Select(n => (Name: n, Id: sde.TryResolveType(n)?.Id)).ToList();
            var unknown = ids.Where(i => i.Id is null).Select(i => i.Name).ToList();
            var known = ids.Where(i => i.Id is not null).Select(i => i.Id!.Value).ToList();
            if (known.Count == 0) throw new ArgumentException("None of those names is a known item.");

            using var http = ThirdPartyHttp.Create(httpFactory);
            var stats = new Dictionary<long, JsonElement>();
            foreach (var group in known.GroupBy(id => MarketService.RegionFor(id, h.RegionId)))
            {
                var url = $"https://mokaam.dk/API/market/items?regionid={group.Key}&typeid={string.Join(',', group)}";
                try
                {
                    using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
                    foreach (var p in doc.RootElement.EnumerateObject())
                        if (long.TryParse(p.Name, out var t)) stats[t] = p.Value.Clone();
                }
                catch (HttpRequestException) { /* hobby server: report what we have */ }
            }

            var results = new List<object>();
            foreach (var id in known)
            {
                var region = MarketService.RegionFor(id, h.RegionId);
                double? bestSell = null, bestBuy = null;
                try
                {
                    var live = $"https://evetycoon.com/api/v1/market/stats/{region}/{id}" + (region == h.RegionId ? $"?locationId={h.StationId}" : "");
                    using var doc = JsonDocument.Parse(await http.GetStringAsync(live, ct));
                    bestSell = Num(doc.RootElement, "minSell") is > 0 and var s ? s : null;
                    bestBuy = Num(doc.RootElement, "maxBuy") is > 0 and var b ? b : null;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException) { }

                stats.TryGetValue(id, out var m);
                var has = m.ValueKind == JsonValueKind.Object;
                var quarter = has ? Num(m, "vwap_quarter") ?? Num(m, "avg_price_quarter") : null;
                var low = has ? Num(m, "_52w_low") : null;
                var high = has ? Num(m, "_52w_high") : null;
                var dataDate = has && m.TryGetProperty("last_data", out var ld) ? ld.GetString() : null;
                var previous = has ? Num(m, "avg_price_yesterday") : null;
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
                    best_sell = bestSell,
                    best_buy = bestBuy,
                    buy_now = buy,
                    instant_sell = sell,
                    historical_comparison = historical is null ? null : new { data_date = dataDate, previous_daily_average = previous, comparison = historical },
                    position_in_52w_range_pct = now is { } q && low is { } l && high is { } hi && hi > l ? Math.Clamp(Math.Round(100 * (q - l) / (hi - l)), 0, 100) : (double?)null,
                    extreme = now is { } e && low is { } l2 && e <= l2 ? "at or below its 52-week low" : now is { } e2 && high is { } h2 && e2 >= h2 ? "at or above its 52-week high" : null,
                    average = has ? new
                    {
                        week = Num(m, "avg_price_week"),
                        month = Num(m, "avg_price_month"),
                        quarter = Num(m, "avg_price_quarter"),
                        year = Num(m, "avg_price_year")
                    } : null,
                    vwap_quarter = quarter,
                    low_52w = low,
                    high_52w = high,
                    daily_volume_week = has ? Num(m, "vol_week") : null,
                    volatility_month = has && Num(m, "std_dev_month") is { } sd && Num(m, "avg_price_month") is > 0 and var am ? $"{100 * sd / am:0.#}%" : null,
                    data_date = dataDate
                });
            }
            return new
            {
                hub = h.Name,
                items = results,
                unknown = unknown.Count > 0 ? unknown : null,
                sources = "Live prices: EVE Tycoon. History: Mokaam (daily, from 12:05 UTC). Both are free community services."
            };
        });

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

    private static double? Num(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
