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

    [McpServerTool(Name = "eve_contract_deals"), Description("Find public contracts worth taking near the character and at trade hubs: fitted ships and items priced below what their parts cost at a hub (Jita by default), or, with 'want', every contract holding those ships/items with its price against the parts. Each result: location and jumps, price, parts value, discount, instant-resale value, the main contents and warnings for the usual catches (items you must also hand over, blueprint copies sold as ships, titles naming something not inside, auctions, mutated modules, low-sec pickup). Contents are fetched once per contract and cached; a busy region's first scan covers the newest contracts and fills in over later calls. Open one in game with eve_open_window('contract', id).")]
    public static Task<string> ContractDeals(
        ContractService contracts,
        SdeService sdeService,
        UniverseService universe,
        CharacterDataService me,
        IHttpClientFactory httpFactory,
        [Description("Optional: comma-separated ships or items to look for, e.g. 'Confessor, Imperial Navy Heat Sink'")] string? want = null,
        [Description("Contracts within this many jumps of you (default 10)")] int jumps = 10,
        [Description("Trade hubs to include as well: comma list of jita, amarr, dodixie, rens, hek, or 'none' (default 'jita,amarr')")] string hubs = "jita,amarr",
        [Description("Minimum discount against the parts, % (default 15; ignored with 'want')")] double minDiscount = 15,
        [Description("Minimum saving in ISK (default 5,000,000; ignored with 'want')")] double minProfit = 5_000_000,
        [Description("Optional: highest price you would pay")] double? maxPrice = null,
        [Description("Include contracts in low-sec and null-sec systems (default false)")] bool includeLowsec = false,
        [Description("Hub whose prices value the contents (default jita)")] string priceHub = "jita",
        [Description("Results (default 15)")] int top = 15,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var o = new ContractFinder.Options(want, Math.Clamp(jumps, 0, 30), hubs, minDiscount, minProfit, maxPrice, includeLowsec, priceHub,
                Math.Clamp(top, 1, 40), TimeSpan.FromSeconds(30));
            var sde = await sdeService.GetAsync(ct);
            var r = await ContractFinder.FindAsync(contracts, sde, universe, me, httpFactory, o, character, ct);
            return new
            {
                from = r.From,
                searched = r.Searched,
                coverage = r.Complete
                    ? $"contents known for all {r.Listed} contracts in range"
                    : $"contents known for {r.Known} of {r.Listed} contracts in range (newest first); call again to cover more",
                prices = $"parts valued at {TradeHubs.Resolve(priceHub).Name} sell prices (5th percentile, Fuzzwork); resale = its buy orders, before tax",
                results = r.Deals.Select(d => new
                {
                    contract_id = d.ContractId,
                    where = d.Location,
                    jumps = d.Jumps,
                    security = Math.Round(d.Security, 1),
                    title = string.IsNullOrWhiteSpace(d.Contract.Title) ? null : d.Contract.Title,
                    price = Format.Isk(d.Appraisal.Price),
                    parts_value = d.Appraisal.Unvalued ? "unknown" : Format.Isk(d.Appraisal.Value),
                    discount_pct = d.Appraisal.Unvalued ? (double?)null : d.Appraisal.DiscountPct,
                    verdict = d.Appraisal.Unvalued ? "cannot value (mostly blueprint copies or mutated modules)"
                        : d.Appraisal.DiscountPct >= 0 ? $"{d.Appraisal.DiscountPct:0}% under the parts" : $"{-d.Appraisal.DiscountPct:0}% over the parts: buying the parts is cheaper",
                    saving = d.Appraisal.Unvalued ? null : Format.Isk(d.Appraisal.Profit),
                    instant_resale = d.Appraisal.ResaleValue > d.Appraisal.Price ? $"{Format.Isk(d.Appraisal.ResaleValue)} into buy orders (profit before tax {Format.Isk(d.Appraisal.ResaleValue - d.Appraisal.Price)})" : null,
                    contains = d.Appraisal.Included.OrderByDescending(l => (l.UnitValue ?? 0) * l.Quantity).Take(8)
                        .Select(l => $"{(l.Quantity > 1 ? l.Quantity + "× " : "")}{l.Name}{(l.Note is null ? "" : $" ({l.Note})")}").ToList(),
                    more_lines = Math.Max(0, d.Appraisal.Included.Count - 8),
                    warnings = d.Appraisal.Warnings.Count == 0 ? null : d.Appraisal.Warnings,
                    expires = d.Contract.DateExpired.ToString("yyyy-MM-dd HH:mm") + " UTC"
                }).ToList(),
                notes = new[]
                {
                    "Always read the contract window before accepting: check every line, the price's digits and the location.",
                    "A fitted ship's parts value assumes you would buy every module; modules you would not fit are worth only their resale."
                }
            };
        });
}
