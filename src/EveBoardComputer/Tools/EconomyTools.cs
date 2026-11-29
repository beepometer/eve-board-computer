using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Making ISK: reprocess-or-sell, ore values per m³, manufacturing cost and
/// profit, planetary colonies, trading P&L, and wormhole shortcuts through
/// Thera/Turnur (EVE-Scout).
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class EconomyTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";
    private const long Reprocessing = 3385, ReprocessingEfficiency = 3389, ScrapmetalProcessing = 12196, Industry = 3380, AdvancedIndustry = 3388;

    private static async Task<SkillLevels?> SkillsOrNull(CharacterDataService me, string? character, CancellationToken ct)
    {
        try { return (await SkillService.LoadSkillsAsync(me, me.ResolveCharacter(character), ct)).Levels; }
        catch (NotLoggedInException) { return null; }
    }

    // ---- reprocess ----

    [McpServerTool(Name = "eve_reprocess"), Description("Reprocess or sell? For items/ore/loot by name: value if sold as-is vs value of the reprocessed minerals at a hub (instant-sell prices), with the yield from the character's skills at an NPC station (or a yield you give).")]
    public static Task<string> Reprocess(
        SdeService sdeService, MarketService market, CharacterDataService me,
        [Description("Items with quantities, like eve_price_check ('Veldspar x10000', inventory paste)")] string items,
        [Description("Hub for prices: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        [Description("Optional: yield 0-1 (e.g. 0.72 at a good refinery). Default: from skills at a 50% NPC station.")] double? yield = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (yield is { } supplied && (!double.IsFinite(supplied) || supplied is < 0 or > 1))
                throw new ArgumentOutOfRangeException(nameof(yield), "Yield must be between 0 and 1.");
            var sde = await sdeService.GetAsync(ct);
            var h = MarketAdvisorTools.ResolveHub(hub);
            var (lines, unknown, _) = MarketAdvisorTools.ParseItems(items, sde);
            var skills = await SkillsOrNull(me, character, ct);
            int Lvl(long s) => skills?.Active.GetValueOrDefault(s) ?? 0;
            var oreYield = yield ?? 0.5 * (1 + 0.03 * Lvl(Reprocessing)) * (1 + 0.02 * Lvl(ReprocessingEfficiency));
            var scrapYield = yield ?? 0.5 * (1 + 0.02 * Lvl(ScrapmetalProcessing));

            var merged = lines.GroupBy(l => l.TypeId).Select(g => (Id: g.Key, Name: g.First().Name, Qty: g.Sum(l => l.Quantity))).Take(40).ToList();
            var outputs = merged.SelectMany(m => sde.TypeMaterials.GetValueOrDefault(m.Id) ?? []).Select(x => x.TypeId);
            var quotes = await MarketAdvisorTools.QuoteAsync(market, h, merged.Select(m => m.Id).Concat(outputs), ct);

            var rows = merged.Select(m =>
            {
                var isOre = sde.Types.TryGetValue(m.Id, out var t) && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId == 25;
                var y = isOre ? oreYield : scrapYield;
                var portion = sde.PortionSizes.GetValueOrDefault(m.Id, 1);
                var portions = m.Qty / portion;
                var mats = (sde.TypeMaterials.GetValueOrDefault(m.Id) ?? [])
                    .Select(x => (x.TypeId, Qty: (long)Math.Floor(x.Quantity * portions * y))).Where(x => x.Qty > 0).ToList();
                var leftover = m.Qty % portion;
                var mineralValue = mats.Sum(x => (quotes.GetValueOrDefault(x.TypeId)?.BestBuy ?? 0) * x.Qty);
                var rawPrice = quotes[m.Id].BestBuy ?? 0;
                var asIs = rawPrice * m.Qty;
                var reprocessed = mineralValue + rawPrice * leftover;
                return new
                {
                    item = m.Name,
                    quantity = m.Qty,
                    sell_as_is = Math.Round(asIs),
                    reprocessed_value = Math.Round(reprocessed),
                    better = mats.Count == 0 ? "sell (does not reprocess)" : reprocessed > asIs * 1.02 ? "REPROCESS" : "sell",
                    yield_used = Math.Round(y, 3),
                    leftover = leftover > 0 ? leftover : (long?)null,
                    leftover_proceeds = leftover > 0 ? Math.Round(rawPrice * leftover) : (double?)null,
                    minerals = mats.Select(x => $"{sde.Types.GetValueOrDefault(x.TypeId)?.Name} x{Format.Number(x.Qty)}").ToList()
                };
            }).ToList();
            return new
            {
                hub = h.Name,
                ore_yield = Math.Round(oreYield, 3),
                scrap_yield = Math.Round(scrapYield, 3),
                total_sell_as_is = rows.Sum(r => r.sell_as_is),
                total_best = rows.Sum(r => r.better == "REPROCESS" ? r.reprocessed_value : r.sell_as_is),
                unknown = unknown.Count > 0 ? unknown : null,
                items = rows,
                note = "Instant-sell (buy order) prices. Ore yield includes Reprocessing and Reprocessing Efficiency, not ore-specific processing skills or implants; station tax not included."
            };
        });

    [McpServerTool(Name = "eve_ore_values"), Description("Which ore is worth mining: ISK per m³ for ores (default: the common high-sec ores) sold raw and reprocessed at the character's yield, at a hub. For a Retriever/Venture deciding which rocks to hit.")]
    public static Task<string> OreValues(
        SdeService sdeService, MarketService market, CharacterDataService me,
        [Description("Optional: comma-separated ore names (default common high-sec ores)")] string? ores = null,
        [Description("Hub: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var h = MarketAdvisorTools.ResolveHub(hub);
            var names = (ores ?? "Veldspar,Scordite,Pyroxeres,Plagioclase,Omber,Kernite,Jaspet,Hemorphite,Hedbergite")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var ids = names.Select(n => sde.TryResolveType(n)?.Id ?? 0).Where(i => i > 0).ToList();
            var skills = await SkillsOrNull(me, character, ct);
            var y = 0.5 * (1 + 0.03 * (skills?.Active.GetValueOrDefault(Reprocessing) ?? 0)) * (1 + 0.02 * (skills?.Active.GetValueOrDefault(ReprocessingEfficiency) ?? 0));
            var quotes = await MarketAdvisorTools.QuoteAsync(market, h, ids.Concat(ids.SelectMany(i => sde.TypeMaterials.GetValueOrDefault(i) ?? []).Select(m => m.TypeId)), ct);

            var rows = ids.Select(id =>
            {
                var vol = sde.Types[id].Volume ?? 1;
                var portion = sde.PortionSizes.GetValueOrDefault(id, 1);
                var raw = (quotes.GetValueOrDefault(id)?.BestBuy ?? 0) / vol;
                var refined = (sde.TypeMaterials.GetValueOrDefault(id) ?? []).Sum(m => (quotes.GetValueOrDefault(m.TypeId)?.BestBuy ?? 0) * m.Quantity * y) / (portion * vol);
                return new { ore = sde.Types[id].Name, isk_per_m3_raw = Math.Round(raw, 1), isk_per_m3_reprocessed = Math.Round(refined, 1), best = refined > raw ? "reprocess" : "sell raw" };
            }).OrderByDescending(r => Math.Max(r.isk_per_m3_raw, r.isk_per_m3_reprocessed)).ToList();
            return new { hub = h.Name, yield_used = Math.Round(y, 3), ores = rows, note = "ISK per m³ mined; multiply by your m³/hour. Instant-sell prices." };
        });

    // ---- manufacturing ----

    [McpServerTool(Name = "eve_build_cost"), Description("Manufacturing cost and profit for an item: materials (with blueprint ME), job installation cost from the system's cost index (EIV + SCC surcharge + facility tax), build time (TE + Industry skills), and profit vs selling at a hub. Uses the character's own blueprint ME/TE if they own one.")]
    public static Task<string> BuildCost(
        SdeService sdeService, MarketService market, InfrastructureService infra, CharacterDataService me,
        [Description("Item to build, e.g. 'Hobgoblin II', 'Gnosis', 'Antimatter Charge S'")] string item,
        [Description("Runs (default 1)")] int runs = 1,
        [Description("Blueprint material efficiency 0-10 (default: your blueprint's, else 0)")] int? me_level = null,
        [Description("Blueprint time efficiency 0-20 (default: your blueprint's, else 0)")] int? te_level = null,
        [Description("System to build in (default Amarr)")] string system = "Amarr",
        [Description("Facility tax % (NPC stations 0.25 by default)")] double facilityTax = 0.25,
        [Description("Hub for prices: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var h = MarketAdvisorTools.ResolveHub(hub);
            var planner = new SkillPlanner(sde);
            var product = sde.ResolveType(item, fuzzy: true);
            var bp = sde.ManufacturedBy.GetValueOrDefault(product.Id) ?? throw new ArgumentException($"{product.Name} is not manufactured from a blueprint.");
            var systemId = sde.ResolveSystem(system);
            runs = Math.Clamp(runs, 1, 10000);

            // The character's own blueprint, if any
            int? ownMe = null, ownTe = null;
            SkillLevels? skills = null;
            try
            {
                var who = me.ResolveCharacter(character);
                skills = (await SkillService.LoadSkillsAsync(me, who, ct)).Levels;
                var bps = await me.GetAllPagesAsync<OwnedBlueprint>(who, "blueprints", 5, ct);
                var best = bps.Where(b => b.TypeId == bp.BlueprintId).OrderByDescending(b => b.MaterialEfficiency).FirstOrDefault();
                ownMe = best?.MaterialEfficiency;
                ownTe = best?.TimeEfficiency;
            }
            catch (NotLoggedInException) { /* not logged in */ }
            var meLevel = Math.Clamp(me_level ?? ownMe ?? 0, 0, 10);
            var teLevel = Math.Clamp(te_level ?? ownTe ?? 0, 0, 20);

            var mats = bp.Materials.Select(m => (m.TypeId, Qty: Math.Max(runs, (long)Math.Ceiling(m.Quantity * runs * (1 - meLevel / 100.0))))).ToList();
            var quotes = await MarketAdvisorTools.QuoteAsync(market, h, mats.Select(m => m.TypeId).Append(product.Id), ct);
            var adjusted = await market.ReferencePricesAsync(PriceBasis.Adjusted, ct);
            var index = (await infra.GetIndustrySystemsAsync(ct) ?? []).FirstOrDefault(s => s.SolarSystemId == systemId)?
                .CostIndices.FirstOrDefault(c => c.Activity == "manufacturing")?.CostIndexValue ?? 0;

            var materials = mats.Select(m =>
            {
                var quote = quotes[m.TypeId];
                var fill = quote.BuyNow(m.Qty);
                return new
                {
                    item = sde.TypeName(m.TypeId),
                    qty = m.Qty,
                    fillable = fill.Quantity,
                    status = quote.SellStatus(m.Qty, fill),
                    cost = fill.QuotedTotal
                };
            }).OrderByDescending(m => m.cost).ToList();
            var missingMaterials = materials.Where(m => m.status != "available").Select(m => m.item).ToList();
            double? materialCost = missingMaterials.Count == 0 ? materials.Sum(m => m.cost) : null;
            var eiv = bp.Materials.Sum(m => adjusted.GetValueOrDefault(m.TypeId) * m.Quantity) * runs;
            var jobCost = eiv * (index + 0.04 + facilityTax / 100);
            var units = bp.ProductQuantity * runs;
            var productQuote = quotes[product.Id];
            var sellOrder = productQuote.Coverage == "complete" ? productQuote.BestSell * units : null;
            var sale = productQuote.InstantSell(units);
            var instant = productQuote.Coverage == "complete" && sale.Quantity == units ? sale.QuotedTotal : null;
            var seconds = bp.Seconds * runs * (1 - teLevel / 100.0) * (1 - 0.04 * (skills?.Active.GetValueOrDefault(Industry) ?? 0))
                          * (1 - 0.03 * (skills?.Active.GetValueOrDefault(AdvancedIndustry) ?? 0));
            var total = materialCost + jobCost;
            var sellOrderProfit = sellOrder - total;
            var instantProfit = instant - total;
            double? Round(double? amount, int digits = 0) => amount is { } value ? Math.Round(value, digits) : null;

            var missing = skills is null ? null : planner.MissingFor(bp.BlueprintId, skills).Select(x => $"{x.Skill} {Format.Roman(x.Need)}").ToList();
            return new
            {
                product = product.Name,
                units,
                blueprint = sde.Types.GetValueOrDefault(bp.BlueprintId)?.Name,
                own_blueprint = ownMe is not null ? $"ME {ownMe} / TE {ownTe}" : null,
                me = meLevel,
                te = teLevel,
                build_system = sde.Systems[systemId].Name,
                cost_index = Math.Round(index, 4),
                material_cost = Round(materialCost),
                job_cost = Math.Round(jobCost),
                total_cost = Round(total),
                cost_per_unit = Round(total / units, 2),
                sell_order_value = Round(sellOrder),
                instant_sell_value = instant,
                profit_sell_order = Round(sellOrderProfit),
                profit_instant = Round(instantProfit),
                margin_pct = total is > 0 ? Round(sellOrderProfit / total * 100, 1) : null,
                build_time = Format.Duration(seconds / 60),
                isk_per_hour_sell_order = seconds > 0 ? Round(sellOrderProfit / (seconds / 3600)) : null,
                skills_missing = missing is { Count: > 0 } ? missing : null,
                unavailable_materials = missingMaterials.Count > 0 ? missingMaterials : null,
                materials,
                note = "Materials bought at hub sell orders; job cost = EIV × (cost index + 4% SCC + facility tax). Profit excludes broker fees/sales tax and blueprint cost."
            };
        });

    // ---- planets ----

    [McpServerTool(Name = "eve_me_planets"), Description("Planetary industry status: each colony with planet type, system, upgrade level, extractors (product, cycle, when they stop) and factories, sorted by what needs attention first.")]
    public static Task<string> Planets(
        CharacterDataService me, SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var who = me.ResolveCharacter(character);
            var planets = await me.GetAsync<List<PlanetRow>>(who, "planets", ct) ?? [];
            var rows = new List<(DateTime? Next, object Row)>();
            foreach (var p in planets)
            {
                var d = await me.GetAsync<PlanetDetail>(who, $"planets/{p.PlanetId}", ct);
                var extractors = (d?.Pins ?? []).Where(x => x.ExtractorDetails is not null).ToList();
                var next = extractors.Select(x => x.ExpiryTime).Where(x => x is not null).DefaultIfEmpty(null).Min();
                rows.Add((next, new
                {
                    planet_id = p.PlanetId,
                    type = p.PlanetType,
                    system = sde.Systems.GetValueOrDefault(p.SolarSystemId)?.Name,
                    upgrade_level = p.UpgradeLevel,
                    extractors = extractors.Select(x => new
                    {
                        product = sde.Types.GetValueOrDefault(x.ExtractorDetails!.ProductTypeId ?? 0)?.Name,
                        per_cycle = x.ExtractorDetails.QtyPerCycle,
                        cycle_minutes = x.ExtractorDetails.CycleTime / 60,
                        stops = x.ExpiryTime,
                        status = x.ExpiryTime is null ? "not running" : x.ExpiryTime < DateTime.UtcNow ? "STOPPED" : $"{(x.ExpiryTime.Value - DateTime.UtcNow).TotalHours:0} h left"
                    }).ToList(),
                    factories = (d?.Pins ?? []).Count(x => x.FactoryDetails is not null || x.SchematicId is not null),
                    last_update = p.LastUpdate
                }));
            }
            return new
            {
                character = who.Name,
                colonies = planets.Count,
                stopped_or_soon = rows.Count(r => r.Next is { } n && n < DateTime.UtcNow.AddHours(12)),
                planets = rows.OrderBy(r => r.Next ?? DateTime.MaxValue).Select(r => r.Row).ToList()
            };
        });

    private sealed class OwnedBlueprint
    {
        [JsonPropertyName("type_id")] public long TypeId { get; set; }
        [JsonPropertyName("material_efficiency")] public int MaterialEfficiency { get; set; }
        [JsonPropertyName("time_efficiency")] public int TimeEfficiency { get; set; }
    }

    // ---- trading P&L ----

    [McpServerTool(Name = "eve_me_trading"), Description("Trading performance from the character's market transactions (ESI keeps ~30 days): per item units bought/sold, average buy and sell price, gross margin and realized profit on matched units, plus totals.")]
    public static Task<string> Trading(
        CharacterDataService me, SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var who = me.ResolveCharacter(character);
            var tx = (await me.GetAsync<List<Transaction>>(who, "wallet/transactions", ct) ?? [])
                .Where(t => t.IsPersonal).ToList();
            var rows = tx.GroupBy(t => t.TypeId).Select(g =>
            {
                var buys = g.Where(t => t.IsBuy).ToList();
                var sells = g.Where(t => !t.IsBuy).ToList();
                double Avg(List<Transaction> l) => l.Sum(t => t.Quantity) == 0 ? 0 : l.Sum(t => t.UnitPrice * t.Quantity) / l.Sum(t => t.Quantity);
                var realized = MatchSales(g);
                var avgBuy = Avg(buys);
                var avgSell = Avg(sells);
                return new
                {
                    item = sde.TypeName(g.Key),
                    bought = buys.Sum(t => t.Quantity),
                    sold = sells.Sum(t => t.Quantity),
                    avg_buy = buys.Count > 0 ? Math.Round(avgBuy, 2) : (double?)null,
                    avg_sell = sells.Count > 0 ? Math.Round(avgSell, 2) : (double?)null,
                    period_price_spread_pct = buys.Count > 0 && sells.Count > 0 && avgBuy > 0 ? Math.Round((avgSell - avgBuy) / avgBuy * 100, 1) : (double?)null,
                    matched_quantity = realized.Matched,
                    unmatched_sale_quantity = realized.Unmatched,
                    realized_profit = realized.Matched > 0 ? Math.Round(realized.Profit) : (double?)null,
                    isk_spent = Math.Round(buys.Sum(t => t.UnitPrice * t.Quantity)),
                    isk_earned = Math.Round(sells.Sum(t => t.UnitPrice * t.Quantity))
                };
            }).OrderByDescending(r => Math.Abs(r.realized_profit ?? 0) + r.isk_earned).ToList();
            return new
            {
                character = who.Name,
                transactions = tx.Count,
                total_spent = rows.Sum(r => r.isk_spent),
                total_earned = rows.Sum(r => r.isk_earned),
                unmatched_sale_quantity = rows.Sum(r => r.unmatched_sale_quantity),
                realized_profit = rows.Any(r => r.matched_quantity > 0) ? rows.Sum(r => r.realized_profit) : null,
                items = rows.Take(40).ToList(),
                note = "Realized profit uses prior purchases in first-in, first-out order, before fees and tax."
            };
        });

    internal static (long Matched, long Unmatched, double Profit) MatchSales(IEnumerable<Transaction> transactions)
    {
        var result = MatchSalesInWindow(transactions, DateTime.MinValue, DateTime.MaxValue);
        return (result.Matched, result.Unmatched, result.Profit);
    }

    internal sealed record FifoResult(long Matched, long Unmatched, double Profit,
        LinkedList<(long Quantity, double Cost)> Remaining);

    internal static FifoResult MatchSalesInWindow(IEnumerable<Transaction> transactions, DateTime from, DateTime until)
    {
        var lots = new LinkedList<(long Quantity, double Cost)>();
        long matched = 0, unmatched = 0;
        double profit = 0;
        foreach (var transaction in transactions.OrderBy(t => t.Date).ThenBy(t => t.Id).ThenBy(t => t.IsBuy))
        {
            var date = transaction.Date.UtcDateTime;
            if (date >= until) break;
            var covered = date >= from;
            if (transaction.IsBuy)
            {
                lots.AddLast((transaction.Quantity, transaction.UnitPrice));
                continue;
            }
            var remaining = transaction.Quantity;
            var (filled, basis) = ConsumeLots(lots, remaining);
            if (covered)
            {
                matched += filled;
                unmatched += remaining - filled;
                profit += filled * transaction.UnitPrice - basis;
            }
        }
        return new(matched, unmatched, profit, lots);
    }

    internal static (long Filled, double Basis) ConsumeLots(LinkedList<(long Quantity, double Cost)> lots, long remaining)
    {
        long filled = 0;
        double basis = 0;
        while (remaining > 0 && lots.First is { } lot)
        {
            var (quantity, cost) = lot.Value;
            var used = Math.Min(quantity, remaining);
            filled += used;
            remaining -= used;
            basis += used * cost;
            if (used == quantity) lots.RemoveFirst();
            else lot.Value = (quantity - used, cost);
        }
        return (filled, basis);
    }

    internal sealed class Transaction
    {
        [JsonPropertyName("transaction_id")] public long Id { get; set; }
        [JsonPropertyName("type_id")] public long TypeId { get; set; }
        [JsonPropertyName("quantity")] public long Quantity { get; set; }
        [JsonPropertyName("unit_price")] public double UnitPrice { get; set; }
        [JsonPropertyName("is_buy")] public bool IsBuy { get; set; }
        [JsonPropertyName("is_personal")] public bool IsPersonal { get; set; }
        [JsonPropertyName("location_id")] public long LocationId { get; set; }
        [JsonPropertyName("date")] public DateTimeOffset Date { get; set; }
    }

    // ---- wormhole shortcuts ----

    [McpServerTool(Name = "eve_wormhole_shortcut"), Description("Travel shortcuts through Thera and Turnur wormholes (live EVE-Scout data): compares the normal gate route with entering a Thera/Turnur wormhole near the origin and exiting near the destination. Reports jumps saved, ship size limits, entry/exit security and expiry.")]
    public static Task<string> WormholeShortcut(
        SdeService sdeService, CharacterDataService me, IHttpClientFactory httpFactory,
        [Description("Destination system name")] string destination,
        [Description("Origin system name (default: the character's current system)")] string? origin = null,
        [Description("Only use high-sec gates around the wormholes (default false)")] bool highSecOnly = false,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            long Sys(string n) => sde.ResolveSystem(n);
            long from;
            if (origin is not null) from = Sys(origin);
            else
            {
                var who = me.ResolveCharacter(character);
                from = (await me.GetAsync<CharLocation>(who, "location", ct))?.SolarSystemId ?? throw new ArgumentException("Give an origin.");
            }
            var to = Sys(destination);

            using var http = ThirdPartyHttp.Create(httpFactory);
            var sigs = await JsonSerializer.DeserializeAsync<List<ScoutSignature>>(
                await http.GetStreamAsync("https://api.eve-scout.com/v2/public/signatures", ct), cancellationToken: ct) ?? [];

            var fromDist = Galaxy.Distances(sde, from, 60, highSecOnly);
            var toDist = Galaxy.Distances(sde, to, 60, highSecOnly);
            var direct = fromDist.TryGetValue(to, out var d) ? d : (int?)null;

            var options = new List<(int Jumps, object Row)>();
            foreach (var hub in sigs.GroupBy(s => s.OutSystemName))
            {
                var holes = hub.Where(s => s.InSystemId is not null).ToList();
                var entries = holes.Where(s => fromDist.ContainsKey(s.InSystemId!.Value)).OrderBy(s => fromDist[s.InSystemId!.Value]).Take(3).ToList();
                var exits = holes.Where(s => toDist.ContainsKey(s.InSystemId!.Value)).OrderBy(s => toDist[s.InSystemId!.Value]).Take(3).ToList();
                foreach (var a in entries)
                    foreach (var b in exits)
                    {
                        if (a.Id == b.Id) continue;
                        var jumps = fromDist[a.InSystemId!.Value] + 2 + toDist[b.InSystemId!.Value];
                        options.Add((jumps, new
                        {
                            via = hub.Key,
                            total_jumps = jumps,
                            saves = direct is { } dd ? dd - jumps : (int?)null,
                            enter = $"{a.InSystemName} ({a.InSystemClass}) sig {a.InSignature}, {fromDist[a.InSystemId!.Value]} jumps from origin",
                            exit = $"{b.InSystemName} ({b.InSystemClass}) sig {b.InSignature}, {toDist[b.InSystemId!.Value]} jumps to destination",
                            max_ship = new[] { a.MaxShipSize, b.MaxShipSize }.MinBy(SizeRank),
                            expires_hours = Math.Min(a.RemainingHours ?? 0, b.RemainingHours ?? 0)
                        }));
                    }
            }
            var best = options.OrderBy(o => o.Jumps).Take(5).Select(o => o.Row).ToList();
            return new
            {
                from = sde.Systems[from].Name,
                to = sde.Systems[to].Name,
                gate_route_jumps = direct,
                routes = highSecOnly ? "high-sec gates only" : "any security",
                shortcuts = best,
                worth_it = options.Count > 0 && direct is { } dj && options.Min(o => o.Jumps) < dj - 3,
                note = "Wormhole space (Thera) is dangerous and unpredictable; Turnur is low-sec. Signatures from EVE-Scout, community-maintained."
            };
        });

    private static int SizeRank(string? s) => s switch { "small" => 0, "medium" => 1, "large" => 2, "xlarge" => 3, "capital" => 4, _ => 5 };

    private sealed class ScoutSignature
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("out_system_name")] public string OutSystemName { get; set; } = "";
        [JsonPropertyName("in_system_id")] public long? InSystemId { get; set; }
        [JsonPropertyName("in_system_name")] public string? InSystemName { get; set; }
        [JsonPropertyName("in_system_class")] public string? InSystemClass { get; set; }
        [JsonPropertyName("in_signature")] public string? InSignature { get; set; }
        [JsonPropertyName("max_ship_size")] public string? MaxShipSize { get; set; }
        [JsonPropertyName("remaining_hours")] public int? RemainingHours { get; set; }
    }
}
