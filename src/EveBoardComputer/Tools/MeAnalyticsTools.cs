using System.ComponentModel;
using System.Text.Json.Serialization;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Personal analytics ESI offers but nothing summarised yet: blueprint library and market order outcomes.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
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
            var prices = await market.ReferencePricesAsync(PriceBasis.Estimate, ct);
            // Blueprint → product (the SDE indexes product → blueprint)
            var productOf = sde.ManufacturedBy.ToDictionary(kv => kv.Value.BlueprintId, kv => (Product: kv.Key, kv.Value.ProductQuantity));
            var names = await me.LookupNamesAsync(who, bps.Select(b => b.LocationId).Concat(bps.Select(b => b.TypeId)), ct);

            var rows = bps.Select(b =>
            {
                var product = productOf.TryGetValue(b.TypeId, out var p) ? p : default;
                var runValue = product.Product != 0 ? prices.GetValueOrDefault(product.Product) * product.ProductQuantity : 0;
                return new
                {
                    blueprint = names.DisplayName(b.TypeId),
                    kind = b.Quantity == -2 ? "copy" : "original",
                    me = b.MaterialEfficiency,
                    te = b.TimeEfficiency,
                    runs = b.Runs < 0 ? "unlimited" : b.Runs.ToString(),
                    makes = product.Product != 0 ? sde.Types.GetValueOrDefault(product.Product)?.Name : null,
                    value_per_run = Math.Round(runValue),
                    research = b.Quantity != -2 && (b.MaterialEfficiency < 10 || b.TimeEfficiency < 20) ? $"ME {b.MaterialEfficiency}/10, TE {b.TimeEfficiency}/20 — can be researched further" : null,
                    location = names.DisplayName(b.LocationId)
                };
            }).OrderByDescending(r => r.value_per_run).ToList();

            return new
            {
                total = rows.Count,
                originals = rows.Count(r => r.kind == "original"),
                copies = rows.Count(r => r.kind == "copy"),
                blueprints = rows.Take(100).ToList(),
                unavailable = names.Unavailable,
                note = "value_per_run = CCP average price of one run's output (before material costs); use eve_build_cost for profit."
            };
        });

    [McpServerTool(Name = "eve_me_order_history"), Description("Personal market order outcomes over ESI's 90-day history. Shows closed, expired and cancelled orders and fill rates weighted by volume, by item and side.")]
    public static Task<string> OrderHistory(
        CharacterDataService me, TradingOrderService trading,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var report = await trading.GetClosedAsync([who], ct);
            if (report is null) return new { available = false };
            var volume = report.Items.Sum(o => o.Volume);
            return new
            {
                available = true,
                closed_orders = report.Items.Sum(o => o.Closed),
                overall_fill_rate_pct = volume > 0 ? 100m * (volume - report.Items.Sum(o => o.Unfilled)) / volume : (decimal?)null,
                by_item = report.Items.Take(40).Select(o => new
                {
                    item = report.ItemNames.GetValueOrDefault(o.TypeId) ?? $"Type {o.TypeId}",
                    side = o.Buy ? "buy" : "sell", closed = o.Closed, fill_rate_pct = o.FillPercent,
                    expired = o.Expired, cancelled = o.Cancelled
                }).ToList()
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

}
