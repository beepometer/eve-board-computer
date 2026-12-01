using System.Text.Json.Serialization;
using EveBoardComputer.Auth;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tools;

internal static class MeAnalyticsTools
{
    internal static async Task<ToolOutput.PagePayload> BlueprintsAsync(CharacterDataService me, SdeService sdeService,
        MarketService market, StoredCharacter who, ReferencePage page, CancellationToken ct)
    {
        const int maxSourcePages = 10;
        var (blueprints, complete) = await CharacterDataService.TryReadAsync(
            () => me.GetBoundedPagesAsync<OwnedBp>(who, "blueprints", maxSourcePages, ct), ct);
        if (blueprints is not { Count: > 0 })
            return page.Rows(Array.Empty<object>(), new
            {
                character = who.Name, character_id = who.CharacterId,
                available = blueprints is not null, blueprints_complete = complete, source_page_limit = maxSourcePages
            }, totalKnown: complete);

        var sde = await sdeService.GetAsync(ct);
        var prices = await market.ReferencePricesAsync(PriceBasis.Estimate, ct);
        // The SDE indexes product → blueprint.
        var products = sde.ManufacturedBy.ToLookup(kv => kv.Value.BlueprintId);
        var ordered = blueprints.Select(b =>
        {
            var product = products[b.TypeId].OrderBy(kv => kv.Key).FirstOrDefault();
            double? value = product.Value is not null && prices.GetValueOrDefault(product.Key) > 0
                ? prices[product.Key] * product.Value.ProductQuantity : null;
            return (Blueprint: b, Product: product.Key, Value: value);
        }).OrderByDescending(r => r.Value).ThenBy(r => r.Blueprint.ItemId).ToArray();
        var displayed = ordered.Skip(page.Offset).Take(page.PageSize(20));
        var names = await me.LookupNamesAsync(who, displayed.SelectMany(r => new[] { r.Blueprint.TypeId, r.Blueprint.LocationId }), ct);
        var rows = ordered.Select(r =>
        {
            var b = r.Blueprint;
            return new
            {
                item_id = b.ItemId,
                type_id = b.TypeId,
                blueprint = names.DisplayName(b.TypeId),
                kind = b.Quantity == -2 ? "copy" : "original",
                me = b.MaterialEfficiency,
                te = b.TimeEfficiency,
                runs = b.Runs < 0 ? "unlimited" : b.Runs.ToString(),
                makes = sde.Types.GetValueOrDefault(r.Product)?.Name,
                value_per_run = r.Value is { } value ? Math.Round(value) : (double?)null,
                researchable = b.Quantity != -2 && (b.MaterialEfficiency < 10 || b.TimeEfficiency < 20),
                location_id = b.LocationId,
                location = names.DisplayName(b.LocationId)
            };
        }).ToArray();
        var copies = blueprints.Count(b => b.Quantity == -2);
        return page.Rows(rows, new
        {
            character = who.Name,
            character_id = who.CharacterId,
            available = true,
            blueprints_complete = complete,
            source_page_limit = maxSourcePages,
            originals_observed = blueprints.Count - copies,
            copies_observed = copies,
            name_lookup_warnings = names.Unavailable?.Count,
            note = "Value per run uses CCP reference prices before costs. Use eve_build_cost for profit."
        }, untrusted: true, totalKnown: complete);
    }

    internal static async Task<ToolOutput.PagePayload> ClosedOrdersAsync(StoredCharacter who, TradingOrderService trading,
        ReferencePage page, CancellationToken ct)
    {
        var report = await trading.GetClosedAsync([who], ct);
        var rows = report?.Items.OrderByDescending(o => o.Unfilled).ThenBy(o => o.TypeId).ThenByDescending(o => o.Buy)
            .Select(o => new
            {
                type_id = o.TypeId,
                item = report.ItemNames.GetValueOrDefault(o.TypeId) ?? $"Type {o.TypeId}",
                side = o.Buy ? "buy" : "sell", closed = o.Closed, fill_rate_pct = o.FillPercent,
                expired = o.Expired, cancelled = o.Cancelled
            }).ToArray() ?? [];
        var volume = report?.Items.Sum(o => o.Volume);
        return page.Rows(rows, new
        {
            character = who.Name,
            character_id = who.CharacterId,
            available = report is not null,
            closed_orders = report?.Items.Sum(o => o.Closed),
            overall_fill_rate_pct = volume is > 0
                ? 100m * (volume.Value - report!.Items.Sum(o => o.Unfilled)) / volume.Value : (decimal?)null
        }, totalKnown: report is not null);
    }

    private sealed class OwnedBp
    {
        [JsonPropertyName("item_id")] public long ItemId { get; set; }
        [JsonPropertyName("type_id")] public long TypeId { get; set; }
        [JsonPropertyName("location_id")] public long LocationId { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
        [JsonPropertyName("runs")] public int Runs { get; set; }
        [JsonPropertyName("material_efficiency")] public int MaterialEfficiency { get; set; }
        [JsonPropertyName("time_efficiency")] public int TimeEfficiency { get; set; }
    }

}
