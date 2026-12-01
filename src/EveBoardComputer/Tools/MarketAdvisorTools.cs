using System.ComponentModel;
using System.Text.RegularExpressions;
using EveBoardComputer.Dogma;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;
using static EveBoardComputer.Services.MarketQuotes;
using Hub = EveBoardComputer.Services.TradeHub;

namespace EveBoardComputer.Tools;

/// <summary>
/// Market decisions by item name: price checks and appraisals (lists,
/// inventory copy-paste, EFT fits), hub-to-hub comparison, fit checks
/// (price + can-I-fly + training), and LP store ISK/LP ranking.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static partial class MarketAdvisorTools
{
    internal static readonly Hub[] Hubs = TradeHubs.All;

    internal static Hub ResolveHub(string? hub) => TradeHubs.Resolve(hub);

    // ---- item list parsing ----

    internal sealed record Line(long TypeId, string Name, long Quantity, bool LoadedCharge);

    internal sealed record ParsedItems(List<Line> Lines, List<string> Unknown, string? ShipName)
    {
        internal bool IsFit => ShipName is not null;
        internal bool HasHull { get; init; }
        internal List<FitItemResolution> Resolutions { get; init; } = [];
    }

    /// <summary>Parse EFT fits, inventory copy-paste, quantities or comma-separated item names.</summary>
    internal static ParsedItems ParseItems(string text, SdeLite sde, bool fuzzy = true, bool requirePositiveQuantity = false)
    {
        var lines = new List<Line>();
        if (FitEft.HasHeader(text))
        {
            var fit = FitEft.Parse(text, sde, requirePositiveQuantity);
            if (fit.Hull is { } hull) lines.Add(new(hull.Id, hull.Name, 1, false));
            foreach (var line in fit.Lines)
            {
                if (line.Item is { } item) lines.Add(new(item.Id, item.Name, line.Quantity, false));
                if (line.Charge is { } charge) lines.Add(new(charge.Id, charge.Name, line.Quantity, true));
            }
            return new(lines, fit.Unknown, fit.Hull?.Name ?? fit.HullName) { HasHull = fit.Hull is not null, Resolutions = fit.Resolutions };
        }

        var unknown = new List<string>();
        var raw = text.Replace("\r", "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (raw.Any(l => l.Contains(',') && !l.Contains('\t')))
        {
            var maxNameParts = 1 + sde.TypeByName.Keys.Select(n => n.Count(ch => ch == ',')).DefaultIfEmpty().Max();
            raw = raw.SelectMany(l => l.Contains('\t') ? new[] { l } : SplitItems(l, sde, maxNameParts)).ToList();
        }

        void Add(string name, long qty)
        {
            if ((!fuzzy || requirePositiveQuantity) && qty <= 0)
                throw new ArgumentException($"Quantity for '{name}' must be positive.", "items");
            var hit = sde.TryResolveType(name, fuzzy);
            if (hit is null) { unknown.Add(name); return; }
            lines.Add(new(hit.Value.Id, hit.Value.Name, Math.Max(1, qty), false));
        }

        foreach (var l in raw)
        {
            if (l.StartsWith("[Empty", StringComparison.OrdinalIgnoreCase)) continue;
            var tab = l.Split('\t');
            if (tab.Length >= 2 && long.TryParse(tab[1].Replace(",", "").Replace(".", "").Replace(" ", ""), out var tq))
                Add(tab[0].Trim(), tq);
            else if (requirePositiveQuantity && tab.Length >= 2 && !string.IsNullOrWhiteSpace(tab[1]))
                throw new ArgumentException($"Invalid quantity for '{tab[0].Trim()}'.", "items");
            else
            {
                var (name, quantity) = ItemQuantity(l, sde, requirePositiveQuantity);
                Add(name.Replace("/offline", "").Trim(), quantity);
            }
        }
        return new(lines, unknown, null);
    }

    private static IEnumerable<string> SplitItems(string line, SdeLite sde, int maxNameParts)
    {
        var parts = ItemSeparator().Split(line);
        for (var start = 0; start < parts.Length;)
        {
            var end = Math.Min(start + maxNameParts, parts.Length);
            // Prefer the longest exact name, with or without a quantity.
            for (; end > start + 1; end--)
            {
                var candidate = string.Join(",", parts, start, end - start).Trim();
                if (sde.TypeByName.ContainsKey(ItemQuantity(candidate, sde).Name))
                    break;
            }
            var entry = string.Join(",", parts, start, end - start).Trim();
            if (entry.Length > 0) yield return entry;
            start = end;
        }
    }

    private static (string Name, long Quantity) ItemQuantity(string entry, SdeLite sde, bool strict = false)
    {
        if (sde.TypeByName.ContainsKey(entry)) return (entry, 1);
        var suffix = QtySuffix().Match(entry);
        if (suffix.Success)
            return (suffix.Groups[1].Value.Trim(), ReadQuantity(suffix.Groups[2].Value));
        var prefix = QtyPrefix().Match(entry);
        if (prefix.Success)
            return (prefix.Groups[2].Value.Trim(), ReadQuantity(prefix.Groups[1].Value));
        return (entry, 1);

        long ReadQuantity(string amount) => long.TryParse(amount.Replace(",", ""), out var count) ? count
            : strict ? throw new ArgumentException($"Invalid quantity in '{entry}'.", "items") : 1;
    }

    [GeneratedRegex(@",(?!(?<=\d,)\d{3}(?!\d))")]
    private static partial Regex ItemSeparator();

    [GeneratedRegex(@"^(.+?)\s+x\s?([+-]?[\d,]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex QtySuffix();

    [GeneratedRegex(@"^([+-]?[\d,]+)\s?x\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex QtyPrefix();

    // ---- pricing ----

    [McpServerTool(Name = "eve_price_check"), Description("Appraise items by NAME at a trade hub: paste a list ('Tritanium x1000', '5x Hobgoblin I', comma list), an inventory copy-paste, or an EFT fit. Returns per-line best sell (cost to buy now) and best buy (instant-sell value) at the hub station, totals, and unknown names.")]
    public static Task<string> PriceCheck(
        SdeService sdeService,
        MarketService market,
        [Description("Items: one per line or comma-separated; EFT fit text works")] string items,
        [Description("Hub: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var h = ResolveHub(hub);
            var input = ParseItems(items, sde);
            var (lines, unknown, _) = input;
            var warning = input.IsFit ? FitInput.Warning(unknown, "prices exclude them") : null;
            var resolutions = FitInput.Notes(input.Resolutions);
            if (input.IsFit && lines.Count == 0)
                return new { warning, unknown, resolutions };
            if (lines.Count == 0)
                throw new ArgumentException("No known item names found.");
            var inventory = lines.GroupBy(l => l.TypeId).Select(g => (Id: g.Key, Name: g.First().Name, Qty: g.Sum(l => l.Quantity))).ToList();
            var merged = inventory.Take(80).ToList();
            var omitted = inventory.Skip(80).Select(i => new { item = i.Name, quantity = i.Qty }).ToList();
            var quotes = await QuoteAsync(market, h, merged.Select(m => m.Id), ct);
            var rows = merged.Select(m =>
            {
                var q = quotes[m.Id];
                var buyNow = q.BuyNow(m.Qty);
                var instantSell = q.InstantSell(m.Qty);
                return new
                {
                    item = m.Name,
                    quantity = m.Qty,
                    coverage = q.Coverage,
                    buy_now_status = q.SellStatus(m.Qty, buyNow),
                    instant_sell_status = q.BuyStatus(m.Qty, instantSell),
                    sell_each = q.BestSell,
                    buy_each = q.BestBuy,
                    buy_now_quantity = q.Coverage == "unavailable" ? (long?)null : buyNow.Quantity,
                    instant_sell_quantity = q.Coverage == "unavailable" ? (long?)null : instantSell.Quantity,
                    buy_now_total = buyNow.QuotedTotal,
                    instant_sell_total = instantSell.QuotedTotal
                };
            }).OrderByDescending(r => r.buy_now_total ?? 0).ToList();
            var fullBuy = unknown.Count == 0 && omitted.Count == 0 && rows.All(r => r.coverage == "complete" && r.buy_now_quantity == r.quantity);
            var fullSell = unknown.Count == 0 && omitted.Count == 0 && rows.All(r => r.coverage == "complete" && r.instant_sell_quantity == r.quantity);
            return new
            {
                warning,
                resolutions,
                hub = h.Name,
                lines = rows.Count,
                omitted = omitted.Count > 0 ? omitted : null,
                total_buy_now = fullBuy ? Format.IskAmount(rows.Sum(r => r.buy_now_total)) : null,
                total_instant_sell = fullSell ? Format.IskAmount(rows.Sum(r => r.instant_sell_total)) : null,
                partial_buy_now_total = !fullBuy && rows.Any(r => r.buy_now_total.HasValue) ? Format.IskAmount(rows.Sum(r => r.buy_now_total)) : null,
                partial_instant_sell_total = !fullSell && rows.Any(r => r.instant_sell_total.HasValue) ? Format.IskAmount(rows.Sum(r => r.instant_sell_total)) : null,
                no_sell_orders = rows.Where(r => r.buy_now_status == "empty").Select(r => r.item).ToList() is { Count: > 0 } ns ? ns : null,
                unknown = unknown.Count > 0 ? unknown : null,
                items = rows.Select(r => new
                {
                    r.item, r.quantity, r.coverage, r.buy_now_status, r.instant_sell_status,
                    sell_each = Format.IskAmount(r.sell_each), buy_each = Format.IskAmount(r.buy_each),
                    r.buy_now_quantity, r.instant_sell_quantity,
                    buy_now_total = Format.IskAmount(r.buy_now_total), instant_sell_total = Format.IskAmount(r.instant_sell_total)
                })
            };
        });

    [McpServerTool(Name = "eve_compare_hubs"), Description("Compare item prices across the five trade hubs (Jita, Amarr, Dodixie, Rens, Hek): where to buy cheapest, where to sell highest, and the hauling margin between them. Up to 10 items by name.")]
    public static Task<string> CompareHubs(
        SdeService sdeService,
        MarketService market,
        [Description("Item names, comma-separated (max 10)")] string items,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var input = ParseItems(items, sde);
            var (lines, unknown, _) = input;
            var warning = input.IsFit ? FitInput.Warning(unknown, "prices exclude them") : null;
            var resolutions = FitInput.Notes(input.Resolutions);
            if (input.IsFit && lines.Count == 0)
                return new { warning, unknown, resolutions };
            var types = lines.Select(l => (l.TypeId, l.Name)).Distinct().Take(10).ToList();
            if (types.Count == 0)
                throw new ArgumentException("No known item names found.");
            var global = await QuoteAsync(market, Hubs[0], types.Select(t => t.TypeId).Where(MarketService.TradesGlobally), ct);
            var regional = types.Select(t => t.TypeId).Where(id => !MarketService.TradesGlobally(id)).ToList();
            var perHub = new Dictionary<string, Dictionary<long, Quote>>();
            foreach (var h in Hubs)
                perHub[h.Key] = await QuoteAsync(market, h, regional, ct);

            return new
            {
                warning,
                resolutions,
                unknown = unknown.Count > 0 ? unknown : null,
                items = types.Select(t =>
                {
                    if (global.TryGetValue(t.TypeId, out var worldwide))
                        return (object)new { item = t.Name, market = "global", sell = Format.IskAmount(worldwide.BestSell), buy = Format.IskAmount(worldwide.BestBuy),
                            coverage = worldwide.Coverage, status = worldwide.EmptyStatus };
                    var q = Hubs.Select(h => (Hub: h.Key, Q: perHub[h.Key][t.TypeId])).ToList();
                    var cheapest = q.Where(x => x.Q.BestSell is not null).OrderBy(x => x.Q.BestSell).FirstOrDefault();
                    var bestBid = q.Where(x => x.Q.BestBuy is not null).OrderByDescending(x => x.Q.BestBuy).FirstOrDefault();
                    var bestAsk = q.Where(x => x.Q.BestSell is not null).OrderByDescending(x => x.Q.BestSell).FirstOrDefault();
                    return new
                    {
                        item = t.Name,
                        hubs = q.ToDictionary(x => x.Hub, x => new { sell = Format.IskAmount(x.Q.BestSell), buy = Format.IskAmount(x.Q.BestBuy),
                            coverage = x.Q.Coverage, status = x.Q.EmptyStatus }),
                        buy_cheapest_at = cheapest.Hub,
                        instant_sell_best_at = bestBid.Hub,
                        // Buy at the cheapest sell order, sell into the best buy order elsewhere
                        instant_haul_margin_pct = cheapest.Hub != bestBid.Hub && cheapest.Q?.BestSell is { } c && bestBid.Q?.BestBuy is { } b && c > 0
                            ? Math.Round((b - c) / c * 100, 1) : (double?)null,
                        // Buy cheapest, relist as a sell order at the priciest hub
                        relist_margin_pct = cheapest.Hub != bestAsk.Hub && cheapest.Q?.BestSell is { } c2 && bestAsk.Q?.BestSell is { } a && c2 > 0
                            ? Math.Round((a - c2) / c2 * 100, 1) : (double?)null
                    };
                }).ToList(),
                note = "Margins ignore broker fees and sales tax (together roughly 3-8% depending on skills and standings) and hauling risk."
            };
        });

    [McpServerTool(Name = "eve_fit_check"), Description("Check an EFT fit: what it costs at a hub (hull + modules + charges/drones), whether the logged-in character can fly the hull and use every module now, the training plan for what is missing, and which modules have no compatible charges loaded or in cargo.")]
    public static Task<string> FitCheck(
        SdeService sdeService,
        MarketService market,
        CharacterDataService me,
        [Description("EFT fit text (as exported by the game or Pyfa)")] string eft,
        [Description("Hub for prices: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default, DogmaService? dogmaService = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!FitEft.HasHeader(eft))
                throw new ArgumentException("Provide an EFT fit with a [Ship, Fit name] header.", nameof(eft));
            var sde = await sdeService.GetAsync(ct);
            var h = ResolveHub(hub);
            var input = ParseItems(eft, sde, fuzzy: false);
            if (!input.HasHull)
                throw new ArgumentException($"Unrecognized ship hull '{input.ShipName}'.", nameof(eft));
            var (lines, unknown, shipName) = input;
            var warning = FitInput.Warning(unknown, "cost and skill checks exclude them");
            var resolutions = FitInput.Notes(input.Resolutions);
            FitCharges.MissingCharge[]? missingCharges = null;
            if (dogmaService is not null)
            {
                var dogma = await dogmaService.GetAsync(sde, ct);
                var fit = FitParser.Parse(eft, sde, dogma);
                missingCharges = FitCharges.Missing(sde, dogma, fit);
            }
            var merged = lines.GroupBy(l => l.TypeId).Select(g => (Id: g.Key, Name: g.First().Name, Qty: g.Sum(l => l.Quantity))).ToList();
            var quotes = await QuoteAsync(market, h, merged.Select(m => m.Id), ct);
            var priced = merged.Select(m =>
            {
                var quote = quotes[m.Id];
                var fill = quote.BuyNow(m.Qty);
                return new { item = m.Name, qty = m.Qty, each = quote.BestSell, fillable = fill.Quantity,
                    coverage = quote.Coverage, status = quote.SellStatus(m.Qty, fill), cost = fill.QuotedTotal };
            }).OrderByDescending(i => i.cost).ToList();
            var complete = unknown.Count == 0 && priced.All(p => p.status == "available");
            var cost = priced.Any(p => p.cost.HasValue) ? priced.Sum(p => p.cost) : null;

            object? skills = null;
            try
            {
                var who = me.ResolveCharacter(character);
                var (levels, attrs) = await SkillService.LoadSkillsAsync(me, who, ct);
                var planner = new SkillPlanner(sde);
                var blocked = merged.Select(m => (m.Name, Missing: planner.MissingFor(m.Id, levels))).Where(x => x.Missing.Count > 0).ToList();
                var needed = new Dictionary<long, int>();
                foreach (var m in merged)
                    foreach (var (s, lvl) in planner.RequiredSkills(m.Id))
                        needed[s] = Math.Max(lvl, needed.GetValueOrDefault(s));
                var steps = planner.Plan(needed, levels, attrs);
                skills = new
                {
                    character = who.Name,
                    eligibility_coverage = unknown.Count == 0 ? "complete" : "partial",
                    can_fly_everything_now = blocked.Count > 0 ? false : unknown.Count == 0 ? true : (bool?)null,
                    blocked_items = blocked.Select(b => new
                    {
                        item = b.Name,
                        needs = b.Missing.Select(x => $"{x.Skill} {Format.Roman(x.Need)} (have {x.Active}{(x.Trained > x.Active ? $", trained {x.Trained}" : "")})").ToList()
                    }).ToList(),
                    training_to_fly_all = unknown.Count > 0 ? null : steps.Count == 0 ? "nothing to train" : Format.Duration(steps.Sum(s => s.OmegaMinutes)),
                    training_steps = steps.Select(s => $"{s.Skill} {Format.Roman(s.Level)} ({Format.Duration(s.OmegaMinutes)})").ToList(),
                    capped_by_alpha = blocked.Any(b => b.Missing.Any(x => x.Trained >= x.Need)) ? "some blockers are trained skills capped by an Alpha clone: Omega fixes them" : null
                };
            }
            catch (NotLoggedInException)
            {
                skills = "log in a character (eve_auth_login) for the skill check";
            }

            return new
            {
                warning,
                missing_charges = missingCharges is { Length: > 0 } ? missingCharges : null,
                resolutions,
                ship = shipName,
                hub = h.Name,
                total_cost_buy_now = complete ? Format.IskAmount(cost) : null,
                partial_cost_buy_now = complete ? null : Format.IskAmount(cost),
                missing_on_market = priced.Where(p => p.status == "empty").Select(p => p.item).ToList() is { Count: > 0 } x ? x : null,
                unknown = unknown.Count > 0 ? unknown : null,
                items = priced.Select(p => new
                {
                    p.item, p.qty, each = Format.IskAmount(p.each), p.fillable, p.coverage, p.status, cost = Format.IskAmount(p.cost)
                }),
                skills
            };
        });

    [McpServerTool(Name = "eve_lp_store"), Description("Best loyalty point store offers for a corporation, ranked by ISK per LP after ISK cost and required items, using live hub prices and 30-day trade volume (liquidity). Shows the character's LP balance with that corp when logged in.")]
    public static Task<string> LpStore(
        SdeService sdeService,
        MarketService market,
        InfrastructureService infra,
        CharacterDataService me,
        [Description("NPC corporation name (e.g. 'Ishukone Corporation', 'Emperor Family') or ID")] string corporation,
        [Description("Hub for prices: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        [Description("Offers to return (default 15, max 40)")] int top = 15,
        [Description("Optional: character name or ID (for LP balance)")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var h = ResolveHub(hub);
            var corpId = long.TryParse(corporation.Trim(), out var cid) ? cid
                : sde.CorpNames.FirstOrDefault(c => c.Value.Equals(corporation.Trim(), StringComparison.OrdinalIgnoreCase)).Key is > 0 and var k ? k
                : sde.CorpNames.Where(c => c.Value.Contains(corporation.Trim(), StringComparison.OrdinalIgnoreCase)).OrderBy(c => c.Value.Length).Select(c => c.Key).FirstOrDefault();
            if (corpId == 0)
                throw new ArgumentException($"Unknown NPC corporation '{corporation}'.", nameof(corporation));

            var offers = await infra.GetLoyaltyStoreOffersAsync(corpId, ct) ?? [];
            if (offers.Count == 0)
                return new { corporation = sde.CorpNames.GetValueOrDefault(corpId), offers = 0, note = "This corporation has no LP store." };

            // First pass on CCP average prices to pick candidates, then live hub prices for those
            var avg = await market.ReferencePricesAsync(PriceBasis.Estimate, ct);
            double Est(Models.LoyaltyStoreOffer o) => o.LpCost <= 0 ? 0
                : (avg.GetValueOrDefault(o.TypeId) * o.Quantity - o.IskCost - o.RequiredItems.Sum(r => avg.GetValueOrDefault(r.TypeId) * r.Quantity)) / o.LpCost;
            long? balance = null;
            try
            {
                var who = me.ResolveCharacter(character);
                var lp = await me.GetAsync<List<LpBalance>>(who, "loyalty/points", ct) ?? [];
                balance = lp.FirstOrDefault(l => l.CorporationId == corpId)?.LoyaltyPoints ?? 0;
            }
            catch (NotLoggedInException) { /* not logged in */ }

            var ranked = offers.Where(o => o.LpCost > 0).OrderByDescending(Est).ToList();
            var candidates = ranked.Take(Math.Clamp(top, 1, 40) + 10)
                .Concat(balance is { } bal ? ranked.Where(o => o.LpCost <= bal).Take(10) : [])
                .DistinctBy(o => o.OfferId).ToList();

            var quotes = await QuoteAsync(market, h, candidates.Select(o => o.TypeId).Concat(candidates.SelectMany(o => o.RequiredItems.Select(r => r.TypeId))), ct);
            using var gate = new SemaphoreSlim(6);
            var volumes = (await Task.WhenAll(candidates.Select(o => o.TypeId).Distinct().Select(async t =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var hist = await CharacterDataService.TryReadAsync(() => market.GetHistoryAsync(h.RegionId, t, ct), ct);
                    return (t, Daily: hist is { Count: > 0 } ? hist.TakeLast(30).Sum(x => (double)x.Volume) / 30 : (double?)null,
                        Status: hist is null ? "unavailable" : hist.Count == 0 ? "no_market_history" : null);
                }
                finally { gate.Release(); }
            }))).ToDictionary(x => x.t);

            var all = candidates.Select(o =>
            {
                var q = quotes[o.TypeId];
                var inputs = o.RequiredItems.Select(r => quotes[r.TypeId].BestSell * r.Quantity).ToList();
                var reqCost = inputs.All(v => v.HasValue) ? inputs.Sum() : null;
                double? PerLp(double? price) => price is { } p && reqCost is { } cost
                    ? Math.Round((p * o.Quantity - o.IskCost - cost) / o.LpCost, 0) : null;
                var (_, daily, historyStatus) = volumes[o.TypeId];
                return new
                {
                    item = sde.TypeName(o.TypeId),
                    quantity = o.Quantity,
                    lp = o.LpCost,
                    isk = o.IskCost,
                    required_items = o.RequiredItems.Count == 0 ? null
                        : o.RequiredItems.Select(r => $"{sde.TypeName(r.TypeId)} x{r.Quantity}").ToList(),
                    market_status = q.EmptyStatus ?? (q.Coverage == "unavailable" ? q.Coverage : null),
                    required_prices_status = reqCost is null ? "unavailable" : null,
                    history_status = historyStatus,
                    isk_per_lp_instant_sell = PerLp(q.BestBuy),
                    isk_per_lp_sell_order = PerLp(q.BestSell),
                    daily_volume_30d = daily is { } v ? Math.Round(v, 1) : (double?)null,
                    liquidity = daily is null ? null : daily >= 50 * o.Quantity ? "good" : daily >= 5 * o.Quantity ? "ok" : "thin",
                    affordable_now = balance is { } b ? b / o.LpCost : (long?)null
                };
            })
            .OrderByDescending(r => r.liquidity is "good" or "ok")
            .ThenByDescending(r => r.isk_per_lp_instant_sell ?? r.isk_per_lp_sell_order)
            .ToList();
            var rows = all.Take(Math.Clamp(top, 1, 40)).ToList();
            var affordable = balance is null ? null : all.Where(r => r.affordable_now > 0).Take(5).ToList();

            return new
            {
                corporation = sde.CorpNames.GetValueOrDefault(corpId),
                hub = h.Name,
                lp_balance = balance,
                offers_total = offers.Count,
                best = rows,
                best_affordable_now = affordable,
                note = "ISK/LP after ISK cost and required items (bought at hub sell price). Instant sell = into buy orders; sell order = relist (slower, fees ~3-8%). Thin items may not sell at these prices."
            };
        });

    internal sealed class LpBalance
    {
        [System.Text.Json.Serialization.JsonPropertyName("corporation_id")] public long CorporationId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("loyalty_points")] public long LoyaltyPoints { get; set; }
    }
}
