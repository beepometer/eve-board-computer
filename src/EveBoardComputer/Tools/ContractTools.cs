using System.ComponentModel;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Public contracts worth taking: fitted ships and items sold below what their parts cost on the
/// market, or contracts holding the things the pilot wants, near them and at the trade hubs,
/// with the usual contract catches spelled out.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class ContractTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    [McpServerTool(Name = "eve_contract_deals"), Description("Appraise public contracts near a pilot or hubs, with contents and coverage.")]
    public static Task<string> ContractDeals(
        ContractService contracts,
        SdeService sdeService,
        UniverseService universe,
        CharacterDataService me,
        FuzzworkClient fuzzwork,
        [Description("Optional: comma-separated ships or items to look for, e.g. 'Confessor, Imperial Navy Heat Sink'")] string? want = null,
        [Description("Contracts within this many jumps of you (default 10)")] int jumps = 10,
        [Description("Search within 3 jumps of each hub: comma list of jita, amarr, dodixie, rens, hek, or 'none' (default 'jita,amarr')")] string hubs = "jita,amarr",
        [Description("Minimum discount against the parts, % (default 15; ignored with 'want')")] double minDiscount = 15,
        [Description("Minimum saving in ISK (default 5,000,000; ignored with 'want')")] double minProfit = 5_000_000,
        [Description("Optional: highest price you would pay")] double? maxPrice = null,
        [Description("Include contracts in low-sec and null-sec systems (default false)")] bool includeLowsec = false,
        [Description("Hub whose prices value the contents (default jita)")] string priceHub = "jita",
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var o = new ContractFinder.Options(want, Math.Clamp(jumps, 0, 30), hubs, minDiscount, minProfit, maxPrice, includeLowsec, priceHub,
                40);
            long? pilotId = null;
            try { pilotId = me.ResolveCharacter(character).CharacterId; }
            catch (NotLoggedInException) { }
            var page = new ReferencePage(new { tool = "eve_contract_deals", want, jumps, hubs, minDiscount, minProfit,
                maxPrice, includeLowsec, priceHub, pilotId, detail }, limit, cursor, ct);
            var sde = await sdeService.GetAsync(ct);
            var r = await ContractFinder.FindAsync(contracts, sde, universe, me, fuzzwork, o, character, ct);
            return ToolProjection.Decision(new
            {
                from = r.From,
                searched = r.Searched,
                source = r.SnapshotAt.HasValue ? "EVE Ref" : "ESI",
                snapshot_age_minutes = r.SnapshotAgeMinutes,
                listing_coverage = new { complete = r.ListingsComplete, regions_capped_at_60_pages = r.CappedRegions, note = r.Note },
                content_coverage = new { complete_for_observed = r.Known == r.Listed, known = r.Known, observed = r.Listed,
                    retryable = r.RetryableContents },
                results_cap_per_bucket = o.Top,
                prices = $"parts valued at {TradeHubs.Resolve(priceHub).Name} sell prices (5th percentile, Fuzzwork); resale = its buy orders, before tax",
                results = r.Deals.Select(Describe).ToList(),
                needs_items = r.NeedsItems.Select(Describe).ToList(),
                notes = new[]
                {
                    "Always read the contract window before accepting: check every line, the price's digits and the location.",
                    "A fitted ship's parts value assumes you would buy every module; modules you would not fit are worth only their resale."
                }
            }, page, detail, "results", 5, untrusted: true, preview: ["/searched", "/notes", "/needs_items"],
                projectRow: (row, path) => ToolProjection.Summary(row, ["/contains", "/warnings"], rowPath: path));
        }, cancellationToken: ct);

    private static object Describe(ContractFinder.Deal deal)
    {
        var a = deal.Appraisal;
        var discount = a.DiscountPct;
        return new
        {
            contract_id = deal.ContractId,
            where = deal.Location,
            jumps = deal.Jumps,
            security = Galaxy.RoundSecurity(deal.Security),
            title = string.IsNullOrWhiteSpace(deal.Contract.Title) ? null : deal.Contract.Title,
            price = Format.Isk(a.Price),
            parts_value = a.Value is { } value ? Format.Isk(value) : null,
            discount_pct = discount,
            verdict = discount switch
            {
                >= 0 => $"{discount:0}% under the parts",
                < 0 => $"{-discount:0}% over the parts: buying the parts is cheaper",
                _ => a.NeedsItems ? "required items unpriced" : "included items unpriced"
            },
            saving = a.Profit is { } profit ? Format.Isk(profit) : null,
            instant_resale = a.ResaleValue is { } resale && resale > a.Price
                ? $"{Format.Isk(resale)} into buy orders (profit before tax {Format.Isk(resale - a.Price)})" : null,
            contains = a.Included.OrderByDescending(l => (l.UnitValue ?? 0) * l.Quantity)
                .Select(l => $"{(l.Quantity > 1 ? l.Quantity + "× " : "")}{l.Name}{(l.Note is null ? "" : $" ({l.Note})")}").ToList(),
            warnings = a.Warnings.Count == 0 ? null : a.Warnings,
            expires = deal.Contract.DateExpired.ToString("yyyy-MM-dd HH:mm") + " UTC"
        };
    }
}
