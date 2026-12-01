using System.ComponentModel;
using System.Text.Json.Serialization;
using EveBoardComputer.Computer;
using static EveBoardComputer.Services.ItemList;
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
public static class MarketAdvisorTools
{
    internal static readonly Hub[] Hubs = TradeHubs.All;

    internal static Hub ResolveHub(string? hub) => TradeHubs.Resolve(hub);

    // ---- pricing ----

    [JsonConverter(typeof(JsonStringEnumConverter<PriceView>))]
    public enum PriceView
    {
        [JsonStringEnumMemberName("quote")] Quote,
        [JsonStringEnumMemberName("compare_hubs")] CompareHubs
    }

    [McpServerTool(Name = "eve_price_check"), Description("Quote a basket at one hub or compare unit prices across five hubs.")]
    public static Task<string> PriceCheck(
        SdeService sdeService,
        MarketService market,
        [Description("Item list, inventory paste, or EFT. Use quantities with quote.")] string items,
        [Description("Quote hub: jita, amarr, dodixie, rens, hek.")] string? hub = null,
        CancellationToken ct = default,
        [Description("quote or compare_hubs.")] PriceView view = PriceView.Quote,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!Enum.IsDefined(view) || view == PriceView.CompareHubs && hub is not null)
                throw new ArgumentException("Choose quote or compare_hubs. hub applies only to quote.");
            var page = new ReferencePage(new { tool = "eve_price_check", view, items, hub, detail }, limit, cursor, ct);
            var result = view == PriceView.CompareHubs
                ? await ComparePricesAsync(sdeService, market, items, ct)
                : await QuoteBasketAsync(sdeService, market, items, hub, ct);
            return ToolProjection.Decision(result, page, detail, "items", 5,
                preview: ["/unknown", "/resolutions", "/omitted", "/no_sell_orders"]);
        }, cancellationToken: ct);

    private static async Task<object> QuoteBasketAsync(SdeService sdeService, MarketService market, string items,
        string? hub, CancellationToken ct)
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
        var now = DateTimeOffset.UtcNow;
        var rows = merged.Select(m =>
        {
            var q = quotes[m.Id];
            var buyNow = q.BuyNow(m.Qty);
            var instantSell = q.InstantSell(m.Qty);
            return new
            {
                type_id = m.Id,
                item = m.Name,
                quantity = m.Qty,
                coverage = q.At(now),
                observed_at = q.ObservedAt,
                fresh_until = q.FreshUntil,
                buy_now_status = q.SellStatus(m.Qty, buyNow, now),
                instant_sell_status = q.BuyStatus(m.Qty, instantSell, now),
                sell_each = q.BestSell,
                buy_each = q.BestBuy,
                buy_now_quantity = q.Coverage == "unavailable" ? (long?)null : buyNow.Quantity,
                instant_sell_quantity = q.Coverage == "unavailable" ? (long?)null : instantSell.Quantity,
                buy_now_total = buyNow.QuotedTotal,
                instant_sell_total = instantSell.QuotedTotal
            };
        }).OrderByDescending(r => r.buy_now_total ?? 0).ThenBy(r => r.type_id).ToList();
        var fullBuy = unknown.Count == 0 && omitted.Count == 0 && rows.All(r => r.buy_now_status == "available");
        var fullSell = unknown.Count == 0 && omitted.Count == 0 && rows.All(r => r.instant_sell_status == "available");
        var observedBuy = rows.Where(r => r.buy_now_status is not ("stale" or "unavailable")).Select(r => r.buy_now_total).OfType<double>().ToArray();
        var observedSell = rows.Where(r => r.instant_sell_status is not ("stale" or "unavailable")).Select(r => r.instant_sell_total).OfType<double>().ToArray();
        return new
        {
            warning,
            resolutions,
            hub = h.Name,
            lines = rows.Count,
            types_omitted = omitted.Count,
            unresolved_count = unknown.Count,
            omitted = omitted.Count > 0 ? omitted : null,
            total_buy_now = fullBuy ? Format.IskAmount(rows.Sum(r => r.buy_now_total)) : null,
            total_instant_sell = fullSell ? Format.IskAmount(rows.Sum(r => r.instant_sell_total)) : null,
            partial_buy_now_total = !fullBuy && observedBuy.Length > 0 ? Format.IskAmount(observedBuy.Sum()) : (double?)null,
            partial_instant_sell_total = !fullSell && observedSell.Length > 0 ? Format.IskAmount(observedSell.Sum()) : (double?)null,
            no_sell_orders = rows.Where(r => r.buy_now_status == "empty").Select(r => r.item).ToList() is { Count: > 0 } ns ? ns : null,
            unknown = unknown.Count > 0 ? unknown : null,
            items = rows.Select(r => new
            {
                r.type_id, r.item, r.quantity, r.coverage, r.observed_at, r.fresh_until, r.buy_now_status, r.instant_sell_status,
                sell_each = Format.IskAmount(r.sell_each), buy_each = Format.IskAmount(r.buy_each),
                r.buy_now_quantity, r.instant_sell_quantity,
                buy_now_total = Format.IskAmount(r.buy_now_total), instant_sell_total = Format.IskAmount(r.instant_sell_total)
            })
        };
    }

    private static async Task<object> ComparePricesAsync(SdeService sdeService, MarketService market, string items,
        CancellationToken ct)
    {
        var sde = await sdeService.GetAsync(ct);
        var input = ParseItems(items, sde);
        var (lines, unknown, _) = input;
        var warning = input.IsFit ? FitInput.Warning(unknown, "prices exclude them") : null;
        var resolutions = FitInput.Notes(input.Resolutions);
        if (input.IsFit && lines.Count == 0)
            return new { warning, unknown, resolutions };
        var distinct = lines.DistinctBy(l => l.TypeId).ToArray();
        var types = distinct.Take(10).ToArray();
        if (types.Length == 0)
            throw new ArgumentException("No known item names found.");
        var global = await QuoteAsync(market, Hubs[0], types.Select(t => t.TypeId).Where(MarketService.TradesGlobally), ct);
        var regional = types.Select(t => t.TypeId).Where(id => !MarketService.TradesGlobally(id)).ToList();
        var perHub = new Dictionary<string, Dictionary<long, Quote>>();
        foreach (var h in Hubs)
            perHub[h.Key] = await QuoteAsync(market, h, regional, ct);
        var now = DateTimeOffset.UtcNow;

        return new
        {
            warning,
            resolutions,
            unknown = unknown.Count > 0 ? unknown : null,
            price_basis = "unit prices; input quantities are ignored",
            types_requested = distinct.Length,
            types_compared = types.Length,
            items = types.Select(t =>
            {
                if (global.TryGetValue(t.TypeId, out var worldwide))
                    return (object)new { item = t.Name, market = "global", sell = Format.IskAmount(worldwide.BestSell), buy = Format.IskAmount(worldwide.BestBuy),
                        coverage = worldwide.At(now), observed_at = worldwide.ObservedAt, fresh_until = worldwide.FreshUntil,
                        status = worldwide.Fresh(now) ? worldwide.EmptyStatus : null };
                var q = Hubs.Select(h => (Hub: h.Key, Q: perHub[h.Key][t.TypeId])).ToList();
                var asksComplete = q.All(x => x.Q.Fresh(now, requireBids: false));
                var bidsComplete = q.All(x => x.Q.Fresh(now));
                var cheapest = q.Where(x => asksComplete).Where(x => x.Q.BestSell is not null).OrderBy(x => x.Q.BestSell).FirstOrDefault();
                var bestBid = q.Where(x => bidsComplete).Where(x => x.Q.BestBuy is not null).OrderByDescending(x => x.Q.BestBuy).FirstOrDefault();
                var bestAsk = q.Where(x => asksComplete).Where(x => x.Q.BestSell is not null).OrderByDescending(x => x.Q.BestSell).FirstOrDefault();
                return new
                {
                    item = t.Name,
                    hubs = q.ToDictionary(x => x.Hub, x => new { sell = Format.IskAmount(x.Q.BestSell), buy = Format.IskAmount(x.Q.BestBuy),
                        coverage = x.Q.At(now), ask_coverage = x.Q.At(now, requireBids: false),
                        observed_at = x.Q.ObservedAt, fresh_until = x.Q.FreshUntil, status = x.Q.Fresh(now) ? x.Q.EmptyStatus : null }),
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
    }

    [McpServerTool(Name = "eve_fit_check"), Description("Audit EFT buy cost, skill blockers, training and missing charges.")]
    public static Task<string> FitCheck(
        SdeService sdeService,
        MarketService market,
        CharacterDataService me,
        [Description("EFT fit text (as exported by the game or Pyfa)")] string eft,
        [Description("Hub for prices: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default, DogmaService? dogmaService = null,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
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
            long? pilotId = null;
            object? skills = null;
            try
            {
                var who = me.ResolveCharacter(character);
                pilotId = who.CharacterId;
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

            var now = DateTimeOffset.UtcNow;
            var priced = merged.Select(m =>
            {
                var quote = quotes[m.Id];
                var fill = quote.BuyNow(m.Qty);
                return new { item = m.Name, qty = m.Qty, each = quote.BestSell, fillable = fill.Quantity,
                    coverage = quote.At(now, requireBids: false), status = quote.SellStatus(m.Qty, fill, now), cost = fill.QuotedTotal };
            }).OrderByDescending(i => i.cost).ToList();
            var complete = unknown.Count == 0 && priced.All(p => p.status == "available");
            var cost = priced.Any(p => p.cost.HasValue) ? priced.Sum(p => p.cost) : null;

            var page = new ReferencePage(new { tool = "eve_fit_check", eft, hub = h.Key, pilotId, detail }, limit, cursor, ct);
            return ToolProjection.Decision(new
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
            }, page, detail, "items", 5, preview:
                ["/unknown", "/resolutions", "/missing_charges", "/missing_on_market", "/skills/blocked_items", "/skills/training_steps"]);
        }, cancellationToken: ct);

    [JsonConverter(typeof(JsonStringEnumConverter<LpView>))]
    public enum LpView
    {
        [JsonStringEnumMemberName("ranked")] Ranked,
        [JsonStringEnumMemberName("catalog")] Catalog
    }

    [McpServerTool(Name = "eve_lp_store"), Description("Rank LP offers or browse a corporation’s redemption catalogue.")]
    public static Task<string> LpStore(
        SdeService sdeService,
        MarketService market,
        InfrastructureService infra,
        CharacterDataService me,
        [Description("NPC corporation ID as text, or name for ranked.")] string corporation,
        [Description("Ranked only. Hub for prices (default jita).")] string? hub = null,
        [Description("Ranked only. Pilot for LP and wallet balances.")] string? character = null,
        CancellationToken ct = default,
        [Description("Ranked only. Redemptions per offer (default 1).")] int? redemptions = null,
        [Description("ranked or catalog.")] LpView view = LpView.Ranked,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!Enum.IsDefined(view))
                throw new ArgumentException("Choose ranked or catalog.", nameof(view));
            var name = corporation.Trim();
            if (name.Length == 0)
                throw new ArgumentException("Give a corporation ID or name.", nameof(corporation));
            var numeric = long.TryParse(name, out var corpId);
            if (numeric && corpId <= 0)
                throw new ArgumentException("Use a positive corporation ID.", nameof(corporation));
            if (view == LpView.Catalog)
            {
                if (!numeric || hub is not null || character is not null || redemptions is not null)
                    throw new ArgumentException("Catalog requires a corporation ID. hub, character and redemptions apply to ranked.");
                var catalogPage = new ReferencePage(new { tool = "eve_lp_store", view, corpId, detail }, limit, cursor, ct);
                var offers = await infra.GetLoyaltyStoreOffersAsync(corpId, ct);
                if (offers is null)
                    return new { corporation_id = corpId, status = "unavailable" };
                return ToolProjection.Decision(new { corporation_id = corpId, offers = offers.OrderBy(o => o.OfferId) },
                    catalogPage, detail, "offers", 5);
            }

            var times = redemptions ?? 1;
            ArgumentOutOfRangeException.ThrowIfLessThan(times, 1, nameof(redemptions));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(times, 10000, nameof(redemptions));
            var sde = await sdeService.GetAsync(ct);
            var h = ResolveHub(hub);
            if (!numeric)
            {
                corpId = sde.CorpNames.FirstOrDefault(c => c.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Key;
                if (corpId == 0)
                    corpId = sde.CorpNames.Where(c => c.Value.Contains(name, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(c => c.Value.Length).ThenBy(c => c.Key).Select(c => c.Key).FirstOrDefault();
                if (corpId == 0)
                    throw new ArgumentException($"Unknown NPC corporation '{corporation}'.", nameof(corporation));
            }

            Auth.StoredCharacter? pilot = null;
            if (character is not null || me.Characters.Count == 1)
                pilot = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_lp_store", view, corpId, hub = h.Key, times,
                pilotId = pilot?.CharacterId, detail }, limit, cursor, ct);
            var report = await TradingOpportunities.LpAsync(corpId, times, h, pilot, market, me, infra, 50, ct);
            object Describe(TradingOpportunities.LpOffer row) => new
            {
                item = sde.TypeName(row.TypeId),
                quantity = row.Units,
                lp = row.Lp,
                lp_capacity = report.Points / (row.Lp / times),
                store_isk = row.StoreIsk,
                analysis_kredits = row.AnalysisKredits,
                estimated_isk_needed = Format.IskAmount(row.Cost),
                isk_affordable = row.IskAffordable,
                affordable_now = row.Affordable,
                required_items = row.Inputs.Select(i => new { item = sde.TypeName(i.TypeId), quantity = i.Units,
                    buy_now_quantity = i.Fillable, status = i.Status }),
                instant_sell_quantity = row.BidDepth,
                instant_sell_status = row.SaleStatus,
                isk_per_lp_before_tax = Format.IskAmount(row.GrossPerLp),
                net_isk_per_lp = Format.IskAmount(row.NetPerLp),
                daily_volume_30d = row.UnitsPerDay,
                book_observed_at = row.Books.ObservedAt,
                book_fresh_until = row.Books.FreshUntil
            };
            return ToolProjection.Decision(new
            {
                corporation_id = corpId,
                corporation = sde.CorpNames.GetValueOrDefault(corpId),
                hub = h.Name,
                redemptions = times,
                lp_balance = report.Points,
                wallet = Format.IskAmount(report.Wallet),
                offers_total = report.Offers,
                offers_checked = report.Rows.Count,
                best = report.Rows.Select(Describe).ToArray(),
                best_affordable_now = report.Rows.Where(r => r.Affordable == true).Select(Describe).ToArray()
            }, page, detail, "best", 5, preview: ["/best_affordable_now"]);
        }, cancellationToken: ct);
}
