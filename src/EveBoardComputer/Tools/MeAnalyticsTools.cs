using System.ComponentModel;
using System.Text.Json.Serialization;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Personal analytics ESI offers but nothing summarised yet: blueprint library and market order outcomes.</summary>
[McpServerToolType]
public static class MeAnalyticsTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    [McpServerTool(Name = "eve_me_blueprints"), Description("The character's blueprint library: originals and copies with ME/TE and runs left, grouped by product, where they are, and the market value of what one run makes (CCP average prices). Shows which blueprints are worth researching or building with eve_build_cost.")]
    public static Task<string> Blueprints(
        CharacterDataService me,
        SdeService sdeService,
        MarketService market,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var sde = await sdeService.GetAsync(ct);
            var bps = await me.GetAllPagesAsync<OwnedBp>(who, "blueprints", 10, ct);
            var prices = (await market.GetPricesAsync(ct) ?? []).ToDictionary(p => p.TypeId, p => p.AveragePrice ?? p.AdjustedPrice ?? 0);
            // Blueprint → product (the SDE indexes product → blueprint)
            var productOf = sde.ManufacturedBy.ToDictionary(kv => kv.Value.BlueprintId, kv => (Product: kv.Key, kv.Value.ProductQuantity));
            var locations = await me.GetLocationNamesAsync(who, bps.Select(b => b.LocationId).Distinct(), ct);

            var rows = bps.Select(b =>
            {
                var product = productOf.TryGetValue(b.TypeId, out var p) ? p : default;
                var runValue = product.Product != 0 ? prices.GetValueOrDefault(product.Product) * product.ProductQuantity : 0;
                return new
                {
                    blueprint = sde.Types.GetValueOrDefault(b.TypeId)?.Name ?? b.TypeId.ToString(),
                    kind = b.Quantity == -2 ? "copy" : "original",
                    me = b.MaterialEfficiency,
                    te = b.TimeEfficiency,
                    runs = b.Runs < 0 ? "unlimited" : b.Runs.ToString(),
                    makes = product.Product != 0 ? sde.Types.GetValueOrDefault(product.Product)?.Name : null,
                    value_per_run = Math.Round(runValue),
                    research = b.Quantity != -2 && (b.MaterialEfficiency < 10 || b.TimeEfficiency < 20) ? $"ME {b.MaterialEfficiency}/10, TE {b.TimeEfficiency}/20 — can be researched further" : null,
                    location = locations.GetValueOrDefault(b.LocationId, b.LocationId.ToString())
                };
            }).OrderByDescending(r => r.value_per_run).ToList();

            return new
            {
                total = rows.Count,
                originals = rows.Count(r => r.kind == "original"),
                copies = rows.Count(r => r.kind == "copy"),
                blueprints = rows.Take(100).ToList(),
                note = "value_per_run = CCP average price of one run's output (before material costs); use eve_build_cost for profit."
            };
        });

    [McpServerTool(Name = "eve_me_order_history"), Description("How the character's market orders actually went over the last 90 days (ESI order history): filled vs expired vs cancelled, fill rate by volume, average time on the market, per item, buy and sell separately. Tells a trader which items sell and which just sit.")]
    public static Task<string> OrderHistory(
        CharacterDataService me,
        SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var sde = await sdeService.GetAsync(ct);
            var orders = await me.GetAllPagesAsync<HistOrder>(who, "orders/history", 10, ct);
            if (orders.Count == 0)
                return new { note = "No closed orders in the last 90 days." };

            static double Filled(HistOrder o) => o.VolumeTotal == 0 ? 0 : (double)(o.VolumeTotal - o.VolumeRemain) / o.VolumeTotal;
            var byItem = orders.GroupBy(o => (o.TypeId, o.IsBuyOrder)).Select(g => new
            {
                item = sde.Types.GetValueOrDefault(g.Key.TypeId)?.Name ?? g.Key.TypeId.ToString(),
                side = g.Key.IsBuyOrder ? "buy" : "sell",
                orders = g.Count(),
                fill_rate_pct = Math.Round(100.0 * g.Sum(o => o.VolumeTotal - o.VolumeRemain) / Math.Max(1, g.Sum(o => o.VolumeTotal)), 1),
                fully_filled = g.Count(o => o.VolumeRemain == 0),
                expired = g.Count(o => o.State == "expired" && o.VolumeRemain > 0),
                cancelled = g.Count(o => o.State == "cancelled"),
                isk_traded = Math.Round(g.Sum(o => (o.VolumeTotal - o.VolumeRemain) * o.Price))
            }).OrderByDescending(r => r.isk_traded).ToList();

            return new
            {
                closed_orders = orders.Count,
                overall_fill_rate_pct = Math.Round(100 * orders.Average(Filled), 1),
                sell = new { orders = orders.Count(o => !o.IsBuyOrder), fill_rate_pct = orders.Any(o => !o.IsBuyOrder) ? Math.Round(100 * orders.Where(o => !o.IsBuyOrder).Average(Filled), 1) : (double?)null },
                buy = new { orders = orders.Count(o => o.IsBuyOrder), fill_rate_pct = orders.Any(o => o.IsBuyOrder) ? Math.Round(100 * orders.Where(o => o.IsBuyOrder).Average(Filled), 1) : (double?)null },
                items_that_sell = byItem.Where(r => r.fill_rate_pct >= 80).Take(15).ToList(),
                items_that_sit = byItem.Where(r => r.fill_rate_pct < 30).OrderBy(r => r.fill_rate_pct).Take(15).ToList(),
                by_item = byItem.Take(40).ToList()
            };
        });

    private sealed class OwnedBp
    {
        [JsonPropertyName("type_id")] public long TypeId { get; set; }
        [JsonPropertyName("location_id")] public long LocationId { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
        [JsonPropertyName("runs")] public int Runs { get; set; }
        [JsonPropertyName("material_efficiency")] public int MaterialEfficiency { get; set; }
        [JsonPropertyName("time_efficiency")] public int TimeEfficiency { get; set; }
    }

    private sealed class HistOrder
    {
        [JsonPropertyName("type_id")] public long TypeId { get; set; }
        [JsonPropertyName("is_buy_order")] public bool IsBuyOrder { get; set; }
        [JsonPropertyName("price")] public double Price { get; set; }
        [JsonPropertyName("volume_total")] public long VolumeTotal { get; set; }
        [JsonPropertyName("volume_remain")] public long VolumeRemain { get; set; }
        [JsonPropertyName("state")] public string State { get; set; } = "";
        [JsonPropertyName("issued")] public DateTime Issued { get; set; }
    }
}
