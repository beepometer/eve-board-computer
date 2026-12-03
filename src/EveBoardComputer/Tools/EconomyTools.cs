using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using EveBoardComputer.Esi;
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
    private const long ReprocessingSkill = 3385, ReprocessingEfficiency = 3389, ScrapmetalProcessing = 12196, Industry = 3380, AdvancedIndustry = 3388;

    // ---- reprocess ----

    [JsonConverter(typeof(JsonStringEnumConverter<ReprocessView>))]
    public enum ReprocessView
    {
        [JsonStringEnumMemberName("lot")] Lot,
        [JsonStringEnumMemberName("ore_rank")] OreRank
    }

    [McpServerTool(Name = "eve_reprocess"), Description("Compare raw and refined hub bid value for a lot or per m³ of ore.")]
    public static Task<string> Reprocess(
        SdeService sdeService, MarketService market, CharacterDataService me,
        [Description("Lot: items and quantities. Ore rank: comma-separated ores, or omit for common ores.")] string? items = null,
        [Description("Price hub (default jita).")] string hub = "jita",
        [Description("Yield from 0 to 1. Defaults to pilot skills at a 50% station.")] double? yield = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description("lot or ore_rank.")] ReprocessView view = ReprocessView.Lot,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!Enum.IsDefined(view))
                throw new ArgumentException("Choose lot or ore_rank.", nameof(view));
            if (view == ReprocessView.Lot && string.IsNullOrWhiteSpace(items))
                throw new ArgumentException("Lot requires items.", nameof(items));
            if (yield is { } supplied && (!double.IsFinite(supplied) || supplied is < 0 or > 1))
                throw new ArgumentOutOfRangeException(nameof(yield), "Yield must be between 0 and 1.");
            var sde = await sdeService.GetAsync(ct);
            var h = MarketAdvisorTools.ResolveHub(hub);
            var input = view == ReprocessView.Lot
                ? ItemList.ParseItems(items!, sde, fuzzy: false, requirePositiveQuantity: true)
                : null;
            long? pilotId = null;
            SkillLevels? skills = null;
            if (yield is null)
            {
                try
                {
                    var who = me.ResolveCharacter(character);
                    pilotId = who.CharacterId;
                    skills = (await SkillService.LoadSkillsAsync(me, who, ct)).Levels;
                }
                catch (NotLoggedInException) { }
            }

            int Lvl(long id) => skills?.Active.GetValueOrDefault(id) ?? 0;
            var oreYield = yield ?? 0.5 * (1 + 0.03 * Lvl(ReprocessingSkill)) * (1 + 0.02 * Lvl(ReprocessingEfficiency));
            var scrapYield = yield ?? 0.5 * (1 + 0.02 * Lvl(ScrapmetalProcessing));
            var page = new ReferencePage(new { tool = "eve_reprocess", view, items, hub = h.Key, yield, pilotId, detail }, limit, cursor, ct);
            if (input is not null)
            {
                var lot = await ReprocessLotAsync(sde, market, h, input, oreYield, scrapYield, ct);
                return ToolProjection.Decision(lot, page, detail, "items", 5, preview: ["/unknown", "/resolutions"]);
            }
            var ore = await RankOresAsync(sde, market, h, items, oreYield, ct);
            return ToolProjection.Decision(ore, page, detail, "ores", preview: ["/unresolved", "/non_ore"]);
        }, cancellationToken: ct);

    private static async Task<object> ReprocessLotAsync(SdeLite sde, MarketService market, TradeHub h,
        ItemList.ParsedItems input, double oreYield, double scrapYield, CancellationToken ct)
    {
        var (lines, unknown, _) = input;
        var inventory = lines.GroupBy(l => l.TypeId).Select(g => (Id: g.Key, Name: g.First().Name, Qty: g.Sum(l => l.Quantity))).ToList();
        var merged = inventory.Take(40).ToList();
        var outputs = merged.SelectMany(m => sde.TypeMaterials.GetValueOrDefault(m.Id) ?? []).Select(x => x.TypeId);
        var quotes = await MarketQuotes.QuoteAsync(market, h, merged.Select(m => m.Id).Concat(outputs), ct);
        var now = DateTimeOffset.UtcNow;

        (double? Value, string? Status) Sale(long typeId, long quantity)
        {
            var quote = quotes[typeId];
            var fill = quote.InstantSell(quantity);
            var status = quote.BuyStatus(quantity, fill, now);
            return status == "available" ? (fill.Total, null) : (null, status);
        }

        var bestSales = new Dictionary<long, long>();
        void AddSale(long typeId, long quantity) => bestSales[typeId] = checked(bestSales.GetValueOrDefault(typeId) + quantity);

        var rows = merged.Select(m =>
        {
            var y = IsOre(sde, m.Id) ? oreYield : scrapYield;
            var hasRecipe = sde.TypeMaterials.GetValueOrDefault(m.Id) is { Count: > 0 };
            var portion = Math.Max(1, sde.PortionSizes.GetValueOrDefault(m.Id, 1));
            var (leftover, mats) = hasRecipe ? Reprocessing.Refine(sde, m.Id, m.Qty, y) : (0L, []);
            var refiningStatus = !hasRecipe ? "no_recipe" : m.Qty < portion ? "insufficient_quantity"
                : mats.Count == 0 ? "no_material_yield" : null;
            var (asIs, rawStatus) = Sale(m.Id, m.Qty);
            var (leftoverValue, leftoverStatus) = leftover == 0 ? (0d, null) : Sale(m.Id, leftover);
            var mineralSales = mats.Select(x => Sale(x.TypeId, x.Quantity)).ToArray();
            var mineralValue = mats.Count == 0 ? null : CompleteValue(mineralSales.Select(s => s.Value));
            var reprocessed = mineralValue + leftoverValue;
            var status = rawStatus ?? leftoverStatus ?? mineralSales.FirstOrDefault(s => s.Status is not null).Status;
            var better = status is not null ? null : reprocessed > asIs * 1.02 ? "REPROCESS" : "sell";
            if (better == "REPROCESS")
            {
                if (leftover > 0) AddSale(m.Id, leftover);
                foreach (var mat in mats) AddSale(mat.TypeId, mat.Quantity);
            }
            else if (better == "sell") AddSale(m.Id, m.Qty);
            return new
            {
                item = m.Name,
                quantity = m.Qty,
                status,
                sell_as_is = RoundValue(asIs),
                reprocessed_value = RoundValue(reprocessed),
                refining_status = refiningStatus,
                portion_size = hasRecipe ? portion : (long?)null,
                better,
                yield_used = Math.Round(y, 3),
                leftover = leftover > 0 ? leftover : (long?)null,
                leftover_proceeds = leftover > 0 ? RoundValue(leftoverValue) : null,
                minerals = mats.Select(x => $"{sde.Types.GetValueOrDefault(x.TypeId)?.Name} x{Format.Number(x.Quantity)}").ToList()
            };
        }).ToList();
        var complete = rows.Count > 0 && unknown.Count == 0 && inventory.Count == rows.Count;
        var sellTotal = complete ? CompleteValue(merged.Select(m => Sale(m.Id, m.Qty).Value)) : null;
        var bestQuotes = complete && rows.All(r => r.better is not null)
            ? bestSales.Select(s => Sale(s.Key, s.Value)).ToArray() : [];
        var bestTotal = bestQuotes.Length > 0 ? CompleteValue(bestQuotes.Select(s => s.Value)) : null;
        return new
        {
            warning = input.IsFit ? FitInput.Warning(unknown, "totals exclude them") : null,
            resolutions = FitInput.Notes(input.Resolutions),
            hub = h.Name,
            ore_yield = Math.Round(oreYield, 3),
            scrap_yield = Math.Round(scrapYield, 3),
            total_sell_as_is = RoundValue(sellTotal),
            total_best = bestTotal is { } best && sellTotal is { } sell ? RoundValue(Math.Max(best, sell)) : null,
            total_best_status = bestQuotes.FirstOrDefault(s => s.Status is not null).Status,
            unknown = unknown.Count > 0 ? unknown : null,
            items = rows,
            lots_omitted = inventory.Count - rows.Count,
            note = "Instant-sell (buy order) prices. Ore yield includes Reprocessing and Reprocessing Efficiency, not ore-specific processing skills or implants; station tax not included."
        };
    }

    private static async Task<object> RankOresAsync(SdeLite sde, MarketService market, TradeHub h, string? ores,
        double y, CancellationToken ct)
    {
        var names = (ores ?? "Veldspar,Scordite,Pyroxeres,Plagioclase,Omber,Kernite,Jaspet,Hemorphite,Hedbergite")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var resolved = names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => (Name: name, Type: sde.TryResolveType(name, fuzzy: false))).ToArray();
        var ids = resolved.Where(x => x.Type is { } type && IsOre(sde, type.Id))
            .Select(x => x.Type!.Value.Id).Distinct().ToArray();
        var quotes = await MarketQuotes.QuoteAsync(market, h, ids.Concat(ids.SelectMany(i => sde.TypeMaterials.GetValueOrDefault(i) ?? []).Select(m => m.TypeId)), ct);

        var rows = ids.Select(id =>
        {
            var vol = sde.Types[id].Volume ?? 1;
            var portion = sde.PortionSizes.GetValueOrDefault(id, 1);
            var raw = quotes[id].BestBuy / vol;
            var materials = sde.TypeMaterials.GetValueOrDefault(id) ?? [];
            var refined = materials.Count == 0 ? null
                : CompleteValue(materials.Select(m => quotes[m.TypeId].BestBuy * m.Quantity * y)) / (portion * vol);
            return new
            {
                ore = sde.Types[id].Name,
                status = raw is null || materials.Count > 0 && refined is null ? "missing_buy_prices" : null,
                isk_per_m3_raw = RoundValue(raw, 1),
                isk_per_m3_reprocessed = RoundValue(refined, 1),
                best = raw is null || refined is null ? null : refined > raw ? "reprocess" : "sell raw"
            };
        }).OrderByDescending(r => Math.Max(r.isk_per_m3_raw ?? 0, r.isk_per_m3_reprocessed ?? 0)).ThenBy(r => r.ore, StringComparer.Ordinal).ToList();
        return new
        {
            hub = h.Name, yield_used = Math.Round(y, 3), ores = rows,
            unresolved = resolved.Where(x => x.Type is null).Select(x => x.Name).ToArray(),
            non_ore = resolved.Where(x => x.Type is { } type && !IsOre(sde, type.Id)).Select(x => x.Name).ToArray(),
            note = "Instant-sell prices."
        };
    }

    private static bool IsOre(SdeLite sde, long id)
        => sde.Types.TryGetValue(id, out var type) && sde.Groups.GetValueOrDefault(type.GroupId)?.CategoryId == 25;

    private static double? RoundValue(double? value, int digits = 0) => value is { } price ? Math.Round(price, digits) : null;

    private static double? CompleteValue(IEnumerable<double?> values)
    {
        double total = 0;
        foreach (var value in values)
        {
            if (value is not { } priced) return null;
            total += priced;
        }
        return total;
    }

    // ---- manufacturing ----

    private const long Tritanium = 34;
    private const double HighMarginPercent = 1000;

    internal static bool NeedsOwnedBlueprint(SdeBlueprint bp, SdeType blueprint)
        => blueprint.MarketGroupId is null && bp.Materials is [{ TypeId: Tritanium, Quantity: 1 }];

    [McpServerTool(Name = "eve_build_cost"), Description("Estimate blueprint materials, job cost, build time and hub margin.")]
    public static Task<string> BuildCost(
        SdeService sdeService, MarketService market, InfrastructureService infra, CharacterDataService me,
        [Description("Item to build, e.g. 'Hobgoblin II', 'Antimatter Charge S'")] string item,
        [Description("Runs (default 1)")] int runs = 1,
        [Description("Blueprint material efficiency 0-10 (default: your blueprint's, else 0)")] int? me_level = null,
        [Description("Blueprint time efficiency 0-20 (default: your blueprint's, else 0)")] int? te_level = null,
        [Description("System to build in (default Amarr)")] string system = "Amarr",
        [Description("Facility tax % (NPC stations 0.25 by default)")] double facilityTax = 0.25,
        [Description("Hub for prices: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var product = sde.ResolveType(item, fuzzy: true);
            var bp = sde.ManufacturedBy.GetValueOrDefault(product.Id) ?? throw new ArgumentException($"{product.Name} is not manufactured from a blueprint.");
            var blueprint = sde.Types.GetValueOrDefault(bp.BlueprintId);
            object Unbuildable(string reason) => new { product = product.Name, blueprint = blueprint?.Name, status = "not_player_buildable", reason };
            if (blueprint?.Published != true) return Unbuildable("Blueprint is unpublished.");
            if (bp.Materials.Count == 0 || bp.Materials.Any(m => m.Quantity <= 0))
                return Unbuildable("Blueprint has no usable material recipe.");
            var needsOwnedBlueprint = NeedsOwnedBlueprint(bp, blueprint);

            var h = MarketAdvisorTools.ResolveHub(hub);
            var planner = new SkillPlanner(sde);
            var systemId = sde.ResolveSystem(system);
            runs = Math.Clamp(runs, 1, 10000);

            // The character's own blueprint, if any
            long? pilotId = null;
            int? ownMe = null, ownTe = null;
            SkillLevels? skills = null;
            try
            {
                var who = me.ResolveCharacter(character);
                pilotId = who.CharacterId;
                var bps = await me.GetAllPagesAsync<OwnedBlueprint>(who, "blueprints", 5, ct);
                var best = bps.Where(b => b.TypeId == bp.BlueprintId).OrderByDescending(b => b.MaterialEfficiency).FirstOrDefault();
                ownMe = best?.MaterialEfficiency;
                ownTe = best?.TimeEfficiency;
                if (!needsOwnedBlueprint || best is not null)
                    skills = (await SkillService.LoadSkillsAsync(me, who, ct)).Levels;
            }
            catch (NotLoggedInException) { /* not logged in */ }
            if (needsOwnedBlueprint && ownMe is null)
                return Unbuildable("Off-market 1-Tritanium recipe. Blueprint ownership unconfirmed.");
            var meLevel = Math.Clamp(me_level ?? ownMe ?? 0, 0, 10);
            var teLevel = Math.Clamp(te_level ?? ownTe ?? 0, 0, 20);

            var mats = bp.Materials.Select(m => (m.TypeId, Qty: Math.Max(runs, (long)Math.Ceiling(m.Quantity * runs * (1 - meLevel / 100.0))))).ToList();
            var quotesTask = MarketQuotes.QuoteAsync(market, h, mats.Select(m => m.TypeId).Append(product.Id), ct);
            var pricesTask = CharacterDataService.TryReadAsync(() => market.GetPricesAsync(ct), ct);
            var indicesTask = CharacterDataService.TryReadAsync(() => infra.GetIndustrySystemsAsync(ct), ct);
            await Task.WhenAll(quotesTask, pricesTask, indicesTask);

            var quotes = await quotesTask;
            var adjusted = (await pricesTask ?? [])
                .Where(p => p.AdjustedPrice is >= 0).GroupBy(p => p.TypeId).ToDictionary(g => g.Key, g => g.Last().AdjustedPrice!.Value);
            var index = (await indicesTask ?? [])
                .FirstOrDefault(s => s.SolarSystemId == systemId)?.CostIndices
                .FirstOrDefault(c => c.Activity == "manufacturing")?.CostIndexValue;
            if (index < 0) index = null;
            var now = DateTimeOffset.UtcNow;

            var materials = mats.Select(m =>
            {
                var quote = quotes[m.TypeId];
                var fill = quote.BuyNow(m.Qty);
                return new
                {
                    item = sde.TypeName(m.TypeId),
                    qty = m.Qty,
                    fillable = fill.Quantity,
                    status = quote.SellStatus(m.Qty, fill, now),
                    cost = fill.QuotedTotal
                };
            }).OrderByDescending(m => m.cost).ToList();
            var missingMaterials = materials.Where(m => m.status != "available").Select(m => m.item).ToList();
            double? materialCost = missingMaterials.Count == 0 ? materials.Sum(m => m.cost) : null;
            var missingAdjusted = bp.Materials.Select(m => m.TypeId).Distinct().Where(id => !adjusted.ContainsKey(id)).ToArray();
            var eiv = missingAdjusted.Length == 0 ? bp.Materials.Sum(m => adjusted[m.TypeId] * m.Quantity) * runs : (double?)null;
            var jobCost = eiv * (index + 0.04 + facilityTax / 100);
            var units = bp.ProductQuantity * runs;
            var productQuote = quotes[product.Id];
            var sellOrder = productQuote.Fresh(now, requireBids: false) ? productQuote.BestSell * units : null;
            var sale = productQuote.InstantSell(units);
            var instant = productQuote.Fresh(now) && sale.Quantity == units ? sale.QuotedTotal : null;
            var seconds = bp.Seconds * runs * (1 - teLevel / 100.0) * (1 - 0.04 * (skills?.Active.GetValueOrDefault(Industry) ?? 0))
                          * (1 - 0.03 * (skills?.Active.GetValueOrDefault(AdvancedIndustry) ?? 0));
            var total = materialCost + jobCost;
            var sellOrderProfit = sellOrder - total;
            var instantProfit = instant - total;
            var margin = total is > 0 ? sellOrderProfit / total * 100 : null;
            var suspiciousMargin = margin is > HighMarginPercent || (total is <= 0 && sellOrder is > 0);
            double? Round(double? amount, int digits = 0) => amount is { } value ? Math.Round(value, digits) : null;

            var missing = skills is null ? null : planner.MissingFor(bp.BlueprintId, skills).Select(x => $"{x.Skill} {Format.Roman(x.Need)}").ToList();
            var page = new ReferencePage(new { tool = "eve_build_cost", item, runs, me_level, te_level, system, facilityTax, hub, pilotId, detail }, limit, cursor, ct);
            return ToolProjection.Decision(new
            {
                product = product.Name,
                units,
                blueprint = blueprint?.Name,
                own_blueprint = ownMe is not null ? $"ME {ownMe} / TE {ownTe}" : null,
                me = meLevel,
                te = teLevel,
                build_system = sde.Systems[systemId].Name,
                cost_index = Round(index, 4),
                cost_index_status = index is null ? "unavailable" : "available",
                estimated_item_value = Round(eiv),
                missing_adjusted_prices = missingAdjusted.Select(sde.TypeName).ToArray(),
                material_cost = Round(materialCost),
                job_cost = Round(jobCost),
                total_cost = Round(total),
                cost_per_unit = Round(total / units, 2),
                sell_order_value = Round(sellOrder),
                instant_sell_value = Format.IskAmount(instant),
                profit_sell_order = Round(sellOrderProfit),
                profit_instant = Round(instantProfit),
                margin_pct = Round(margin, 1),
                margin_warning = suspiciousMargin ? "Unusually high margin. Check recipe and prices." : null,
                build_time = Format.Duration(seconds / 60),
                isk_per_hour_sell_order = seconds > 0 ? Round(sellOrderProfit / (seconds / 3600)) : null,
                skills_missing = missing is { Count: > 0 } ? missing : null,
                unavailable_materials = missingMaterials.Count > 0 ? missingMaterials : null,
                materials = materials.Select(m => new { m.item, m.qty, m.fillable, m.status, cost = Format.IskAmount(m.cost) }),
                note = "Materials bought at hub sell orders; job cost = EIV × (cost index + 4% SCC + facility tax). Profit excludes broker fees/sales tax and blueprint cost."
            }, page, detail, "materials", 10,
                preview: ["/missing_adjusted_prices", "/skills_missing", "/unavailable_materials"]);
        }, cancellationToken: ct);

    // ---- planets ----

    internal static async Task<ToolOutput.PagePayload> ColoniesAsync(CharacterDataService me, SdeService sdeService,
        StoredCharacter who, ReferencePage page, CancellationToken ct)
    {
        EsiReadScopes.Require(who, $"/characters/{who.CharacterId}/planets");
        var planets = await CharacterDataService.TryReadAsync(() => me.GetAsync<List<PlanetRow>>(who, "planets", ct), ct);
        if (planets is not { Count: > 0 })
            return page.Rows(Array.Empty<object>(), new { character = who.Name, character_id = who.CharacterId,
                available = planets is not null, colonies = planets?.Count }, totalKnown: planets is not null);

        var sde = await sdeService.GetAsync(ct);
        var now = DateTime.UtcNow;
        var rows = new List<(long Id, DateTime? Next, bool PinsAvailable, object Row)>();
        foreach (var p in planets)
        {
            var detail = await CharacterDataService.TryReadAsync(() => me.GetAsync<PlanetDetail>(who, $"planets/{p.PlanetId}", ct), ct);
            var extractors = detail?.Pins.Where(x => x.ExtractorDetails is not null).OrderBy(x => x.PinId).ToArray();
            var next = extractors?.Select(x => x.ExpiryTime).Min();
            rows.Add((p.PlanetId, next, detail is not null, new
            {
                planet_id = p.PlanetId,
                type = p.PlanetType,
                system_id = p.SolarSystemId,
                system = sde.Systems.GetValueOrDefault(p.SolarSystemId)?.Name,
                upgrade_level = p.UpgradeLevel,
                pins_available = detail is not null,
                extractors = extractors?.Select(x => new
                {
                    pin_id = x.PinId,
                    product = sde.Types.GetValueOrDefault(x.ExtractorDetails!.ProductTypeId ?? 0)?.Name,
                    per_cycle = x.ExtractorDetails.QtyPerCycle,
                    cycle_minutes = x.ExtractorDetails.CycleTime / 60,
                    stops = x.ExpiryTime,
                    status = x.ExpiryTime is null ? "not running" : x.ExpiryTime < now ? "STOPPED" : $"{(x.ExpiryTime.Value - now).TotalHours:0} h left"
                }).ToArray(),
                factories = detail?.Pins.Count(x => x.FactoryDetails is not null || x.SchematicId is not null),
                last_update = p.LastUpdate
            }));
        }

        var pinsRead = rows.Count(r => r.PinsAvailable);
        return page.Rows(rows.OrderBy(r => r.Next ?? DateTime.MaxValue).ThenBy(r => r.Id).Select(r => r.Row).ToArray(), new
        {
            character = who.Name,
            character_id = who.CharacterId,
            as_of = now,
            available = true,
            colonies = planets.Count,
            colonies_with_pins = pinsRead,
            stopped_or_soon_observed = rows.Count(r => r.Next is { } n && n < now.AddHours(12))
        }, defaultLimit: 5);
    }

    private sealed class OwnedBlueprint
    {
        [JsonPropertyName("type_id")] public long TypeId { get; set; }
        [JsonPropertyName("material_efficiency")] public int MaterialEfficiency { get; set; }
        [JsonPropertyName("time_efficiency")] public int TimeEfficiency { get; set; }
    }

    // ---- trading P&L ----

    [McpServerTool(Name = "eve_me_trading"), ToolSafety(ToolSafety.ReadOnly, OpenWorld = false),
        Description("Read realized FIFO trading profit, posted fees and cost-basis coverage.")]
    public static Task<string> Trading(
        CharacterDataService me, TradingLedger ledger, SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        [Description("Completed UTC days to cover (default 7, max 3650)")] int days = 7,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var until = DateTime.UtcNow.Date;
            var report = await ledger.GetPerformanceAsync([who], until.AddDays(-Math.Clamp(days, 1, 3650)), until, ct);
            var sde = await sdeService.GetAsync(ct);
            var page = new ReferencePage(new { tool = "eve_me_trading", pilotId = who.CharacterId, days, detail }, limit, cursor, ct);
            return ToolProjection.Decision(new
            {
                character = who.Name,
                from_utc = report.From,
                until_utc = report.Until,
                oldest_fill_utc = report.OldestFill,
                fills_covered = report.FillsCovered,
                fees_covered = report.FeesCovered,
                unmatched_sale_quantity = report.MissingBasis,
                unallocated_fees = Format.IskAmount(report.UnallocatedFees),
                net_realized = Format.IskAmount(report.Net),
                net_per_day = Format.IskAmount(report.PerDay),
                missing_lots = report.BasisGaps.OrderByDescending(g => g.At).ThenBy(g => g.SaleId).Select(g => new
                {
                    sale_id = g.SaleId, type_id = g.TypeId, location_id = g.LocationId, sold_at = g.At, units = g.Units
                }).ToArray(),
                items = report.Items.OrderByDescending(i => Math.Abs(i.Net ?? i.MatchedGross ?? 0))
                    .ThenBy(i => i.TypeId).Select(i => new
                    {
                        item = sde.Types.GetValueOrDefault(i.TypeId)?.Name ?? $"Type {i.TypeId}",
                        bought = i.Bought, sold = i.Sold, sale_proceeds = Format.IskAmount(i.SaleProceeds),
                        sales_with_basis_pct = i.SalesWithBasisPercent,
                        gross = Format.IskAmount(i.Gross), attributed_fees = Format.IskAmount(i.Fees), net = Format.IskAmount(i.Net),
                        matched_gross = i.Gross is null ? Format.IskAmount(i.MatchedGross) : null
                    }).ToList()
            }, page, detail, "items", 10, preview: ["/missing_lots"]);
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_me_market_fees"), Description("Estimates listing, relist and sales tax rates for a pilot and market venue. Upwell quotes need the owner-set rate, before the SCC surcharge.")]
    public static Task<string> MarketFees(
        CharacterDataService me, TradingFeeService fees,
        [Description("NPC station or Upwell structure ID")] long location_id,
        [Description("Optional owner-set Upwell fee, in percent (e.g. 1 for 1%)")] decimal? structure_owner_rate_pct = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (location_id <= 0 || structure_owner_rate_pct is < 0 or > 100)
                throw new ArgumentException("Use a valid location ID and an Upwell owner rate from 0 to 100 percent.");
            var who = me.ResolveCharacter(character);
            var rates = await fees.AtAsync(who, location_id, structure_owner_rate_pct / 100, ct);
            return new
            {
                character = who.Name, location_id, available = rates is not null,
                broker_pct = rates?.BrokerRate * 100, relist_discount_pct = rates?.RelistDiscount * 100,
                sales_tax_pct = rates?.SalesTax * 100
            };
        });

    // ---- wormhole shortcuts ----

    [McpServerTool(Name = "eve_wormhole_shortcut"), Description("Find shorter routes through Thera or Turnur with signatures, ship size and expiry.")]
    public static Task<string> WormholeShortcut(
        SdeService sdeService, CharacterDataService me, IHttpClientFactory httpFactory,
        [Description("Destination system name")] string destination,
        [Description("Origin system name (default: the character's current system)")] string? origin = null,
        [Description("Only use high-sec gates around the wormholes (default false)")] bool highSecOnly = false,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            long Sys(string n) => sde.ResolveSystem(n);
            long? pilotId = null;
            long from;
            if (origin is not null) from = Sys(origin);
            else
            {
                var who = me.ResolveCharacter(character);
                pilotId = who.CharacterId;
                from = (await me.GetAsync<CharLocation>(who, "location", ct))?.SolarSystemId ?? throw new ArgumentException("Give an origin.");
            }
            var to = Sys(destination);
            var page = new ReferencePage(new { tool = "eve_wormhole_shortcut", from, to, highSecOnly, pilotId, detail }, limit, cursor, ct);

            var sigs = await ScoutFeeds.GetValue(httpFactory, factory => new ScoutFeed(factory)).GetAsync(ct);

            var fromDist = Galaxy.Distances(sde, from, int.MaxValue, highSecOnly);
            var toDist = Galaxy.Distances(sde, to, int.MaxValue, highSecOnly);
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
                        if (direct is not { } gateJumps || jumps >= gateJumps) continue;
                        options.Add((jumps, new
                        {
                            via = hub.Key,
                            total_jumps = jumps,
                            saves = gateJumps - jumps,
                            enter = $"{a.InSystemName} ({a.InSystemClass}) sig {a.InSignature}, {fromDist[a.InSystemId!.Value]} jumps from origin",
                            exit = $"{hub.Key} sig {b.OutSignature ?? "unknown"} to {b.InSystemName} ({b.InSystemClass}), {toDist[b.InSystemId!.Value]} jumps to destination",
                            arrival_signature = b.InSignature,
                            max_ship = new[] { a.MaxShipSize, b.MaxShipSize }.MinBy(SizeRank),
                            expires_hours = Math.Min(a.RemainingHours ?? 0, b.RemainingHours ?? 0)
                        }));
                    }
            }
            var best = options.OrderBy(o => o.Jumps).Select(o => o.Row).ToList();
            return ToolProjection.Decision(new
            {
                from = sde.Systems[from].Name,
                to = sde.Systems[to].Name,
                gate_route_jumps = direct,
                routes = highSecOnly ? "high-sec gates only" : "any security",
                shortcuts = best,
                worth_it = options.Count > 0 && direct is { } dj && options.Min(o => o.Jumps) < dj - 3,
                note = direct is null ? "No stargate route to compare."
                    : "Wormhole space (Thera) is dangerous and unpredictable; Turnur is low-sec. Signatures from EVE-Scout, community-maintained."
            }, page, detail, "shortcuts", 5);
        }, cancellationToken: ct);

    private static int SizeRank(string? s) => s switch { "small" => 0, "medium" => 1, "large" => 2, "xlarge" => 3, "capital" => 4, _ => 5 };

    private static readonly ConditionalWeakTable<IHttpClientFactory, ScoutFeed> ScoutFeeds = new();

    private sealed class ScoutFeed(IHttpClientFactory factory)
    {
        private readonly object _gate = new();
        private IReadOnlyList<ScoutSignature>? _snapshot;
        private DateTimeOffset _expires;
        private Task<IReadOnlyList<ScoutSignature>>? _pending;

        internal Task<IReadOnlyList<ScoutSignature>> GetAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_snapshot is not null && _expires > DateTimeOffset.UtcNow) return Task.FromResult(_snapshot);
                if (_pending is null)
                {
                    var completion = new TaskCompletionSource<IReadOnlyList<ScoutSignature>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pending = completion.Task;
                    _ = ReadAsync(completion);
                    return completion.Task.WaitAsync(ct);
                }
                return _pending.WaitAsync(ct);
            }
        }

        private async Task ReadAsync(TaskCompletionSource<IReadOnlyList<ScoutSignature>> completion)
        {
            try
            {
                using var http = ThirdPartyHttp.Create(factory);
                using var response = await http.GetAsync("https://api.eve-scout.com/v2/public/signatures");
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync();
                var signatures = await JsonSerializer.DeserializeAsync<List<ScoutSignature>>(stream) ?? [];
                var now = DateTimeOffset.UtcNow;
                var date = response.Headers.Date ?? now;
                var age = response.Headers.Age ?? TimeSpan.Zero;
                if (now - date > age) age = now - date;
                var policy = response.Headers.CacheControl;
                var ttl = (policy?.MaxAge ?? response.Content.Headers.Expires - date ?? TimeSpan.FromMinutes(2)) - age;
                lock (_gate)
                {
                    if (policy?.NoStore != true && policy?.NoCache != true && ttl > TimeSpan.Zero)
                    {
                        _snapshot = signatures;
                        _expires = now + (ttl > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : ttl);
                    }
                    _pending = null;
                }
                completion.SetResult(signatures);
            }
            catch (Exception ex)
            {
                lock (_gate) _pending = null;
                completion.SetException(ex);
            }
        }
    }

    private sealed class ScoutSignature
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("out_system_name")] public string OutSystemName { get; set; } = "";
        [JsonPropertyName("out_signature")] public string? OutSignature { get; set; }
        [JsonPropertyName("in_system_id")] public long? InSystemId { get; set; }
        [JsonPropertyName("in_system_name")] public string? InSystemName { get; set; }
        [JsonPropertyName("in_system_class")] public string? InSystemClass { get; set; }
        [JsonPropertyName("in_signature")] public string? InSignature { get; set; }
        [JsonPropertyName("max_ship_size")] public string? MaxShipSize { get; set; }
        [JsonPropertyName("remaining_hours")] public int? RemainingHours { get; set; }
    }
}
