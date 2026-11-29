using System.ComponentModel;
using System.Text.RegularExpressions;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;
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

    /// <summary>
    /// Parse EFT fits, inventory copy-paste (name TAB qty), "Name x5", "5x Name", or comma lists.
    /// Unknown names are returned separately.
    /// </summary>
    internal static (List<Line> Lines, List<string> Unknown, string? ShipName) ParseItems(string text, SdeLite sde, bool fuzzy = true)
    {
        var lines = new List<Line>();
        var unknown = new List<string>();
        string? ship = null;

        var raw = text.Replace("\r", "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        var isEft = raw.Count > 0 && EftHeader().IsMatch(raw[0]);
        if (!isEft && raw.Any(l => l.Contains(',') && !l.Contains('\t')))
        {
            var maxNameParts = 1 + sde.TypeByName.Keys.Select(n => n.Count(ch => ch == ',')).DefaultIfEmpty().Max();
            raw = raw.SelectMany(l => l.Contains('\t') ? new[] { l } : SplitItems(l, sde, maxNameParts)).ToList();
        }

        void Add(string name, long qty, bool charge)
        {
            var hit = sde.TryResolveType(name, fuzzy);
            if (hit is null) { unknown.Add(name); return; }
            if (!fuzzy && qty <= 0) throw new ArgumentException("Quantity must be positive");
            lines.Add(new Line(hit.Value.Item1, hit.Value.Item2, Math.Max(1, qty), charge));
        }

        foreach (var l in raw)
        {
            if (l.StartsWith("[Empty", StringComparison.OrdinalIgnoreCase))
                continue;
            var header = EftHeader().Match(l);
            if (header.Success)
            {
                ship = header.Groups[1].Value.Trim();
                Add(ship, 1, false);
                continue;
            }
            var tab = l.Split('\t');
            if (tab.Length >= 2 && long.TryParse(tab[1].Replace(",", "").Replace(".", "").Replace(" ", ""), out var tq))
            {
                Add(tab[0].Trim(), tq, false);
                continue;
            }
            var (name, quantity) = ItemQuantity(l, sde);
            if (name != l || !isEft || sde.TypeByName.ContainsKey(name))
            {
                Add(name.Replace("/offline", "").Trim(), quantity, false);
                continue;
            }
            // "Module, Charge" (EFT loaded charge)
            var comma = l.IndexOf(", ", StringComparison.Ordinal);
            if (comma > 0 && !sde.TypeByName.ContainsKey(l))
            {
                Add(l[..comma].Trim(), 1, false);
                Add(l[(comma + 2)..].Replace("/offline", "").Trim(), 1, true);
                continue;
            }
            Add(l.Replace("/offline", "").Trim(), 1, false);
        }
        return (lines, unknown, ship);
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

    private static (string Name, long Quantity) ItemQuantity(string entry, SdeLite sde)
    {
        if (sde.TypeByName.ContainsKey(entry)) return (entry, 1);
        var suffix = QtySuffix().Match(entry);
        if (suffix.Success && long.TryParse(suffix.Groups[2].Value.Replace(",", ""), out var amount))
            return (suffix.Groups[1].Value.Trim(), amount);
        var prefix = QtyPrefix().Match(entry);
        if (prefix.Success && long.TryParse(prefix.Groups[1].Value.Replace(",", ""), out amount))
            return (prefix.Groups[2].Value.Trim(), amount);
        return (entry, 1);
    }

    [GeneratedRegex(@",(?!(?<=\d,)\d{3}(?!\d))")]
    private static partial Regex ItemSeparator();

    [GeneratedRegex(@"^\[([^,\]]+),?[^\]]*\]$")]
    private static partial Regex EftHeader();

    [GeneratedRegex(@"^(.+?)\s+x\s?([\d,]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex QtySuffix();

    [GeneratedRegex(@"^([\d,]+)\s?x\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex QtyPrefix();

    // ---- pricing ----

    internal sealed record Quote(List<MarketOrder> Asks, List<MarketOrder> Bids, string Coverage,
        DateTimeOffset? ObservedAt = null, DateTimeOffset? FreshUntil = null)
    {
        public bool Fresh() => Coverage == "complete" && ObservedAt.HasValue && FreshUntil > DateTimeOffset.UtcNow;

        public double? BestSell => Asks.FirstOrDefault()?.Price;
        public double? BestBuy => Bids.FirstOrDefault()?.Price;

        public Fill BuyNow(long quantity, double budget = double.PositiveInfinity) => FillOrders(Asks, quantity, budget);
        public Fill InstantSell(long quantity) => FillOrders(Bids, quantity, double.PositiveInfinity);

        public string SellStatus(long requested, Fill fill) => Coverage != "complete" ? Coverage :
            Asks.Count == 0 ? "empty" : fill.Quantity < requested ? "insufficient_depth" : "available";

        private static Fill FillOrders(List<MarketOrder> orders, long quantity, double budget)
        {
            if (quantity <= 0) return default;
            long filled = 0;
            double total = 0;
            foreach (var order in orders)
            {
                var take = Math.Min(quantity - filled, order.VolumeRemain);
                if (take * order.Price > budget - total)
                    take = Math.Max(0, (long)Math.Floor((budget - total) / order.Price));
                if (take < Math.Min(Math.Max(1, order.MinVolume), order.VolumeRemain))
                    continue;
                filled += take;
                total += take * order.Price;
                if (filled == quantity) break;
            }
            return new Fill(filled, total);
        }
    }

    internal readonly record struct Fill(long Quantity, double Total)
    {
        public double? QuotedTotal => Quantity == 0 ? null : Math.Round(Total);
    }

    /// <summary>Orders at one station for many types, with coverage (bounded parallel reads).</summary>
    internal static async Task<Dictionary<long, Quote>> QuoteAsync(MarketService market, Hub hub, IEnumerable<long> typeIds, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(6);
        var quotes = await Task.WhenAll(typeIds.Distinct().Select(async id =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var snapshot = await market.GetOrderBookAsync(hub.RegionId, id, 3, ct);
                var book = snapshot.Orders.Where(o => (MarketService.TradesGlobally(id) || o.LocationId == hub.StationId)
                    && o.VolumeRemain > 0 && double.IsFinite(o.Price) && o.Price > 0).ToList();
                return (id, new Quote(book.Where(o => !o.IsBuyOrder).OrderBy(o => o.Price).ToList(),
                    book.Where(o => o.IsBuyOrder).OrderByDescending(o => o.Price).ToList(),
                    snapshot.TotalPages == 0 ? "unavailable" : snapshot.Partial ? "partial" : "complete",
                    snapshot.ObservedAt, snapshot.FreshUntil));
            }
            catch (Esi.EsiApiException)
            {
                return (id, new Quote([], [], "unavailable"));
            }
            finally
            {
                gate.Release();
            }
        }));
        return quotes.ToDictionary(q => q.id, q => q.Item2);
    }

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
            var (lines, unknown, _) = ParseItems(items, sde);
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
                    sell_each = q.BestSell,
                    buy_each = q.BestBuy,
                    buy_now_quantity = buyNow.Quantity,
                    instant_sell_quantity = instantSell.Quantity,
                    buy_now_total = buyNow.QuotedTotal,
                    instant_sell_total = instantSell.QuotedTotal
                };
            }).OrderByDescending(r => r.buy_now_total ?? 0).ToList();
            var fullBuy = unknown.Count == 0 && omitted.Count == 0 && rows.All(r => r.coverage == "complete" && r.buy_now_quantity == r.quantity);
            var fullSell = unknown.Count == 0 && omitted.Count == 0 && rows.All(r => r.coverage == "complete" && r.instant_sell_quantity == r.quantity);
            return new
            {
                hub = h.Name,
                lines = rows.Count,
                omitted = omitted.Count > 0 ? omitted : null,
                total_buy_now = fullBuy ? rows.Sum(r => r.buy_now_total) : null,
                total_instant_sell = fullSell ? rows.Sum(r => r.instant_sell_total) : null,
                partial_buy_now_total = !fullBuy && rows.Any(r => r.buy_now_total.HasValue) ? rows.Sum(r => r.buy_now_total) : null,
                partial_instant_sell_total = !fullSell && rows.Any(r => r.instant_sell_total.HasValue) ? rows.Sum(r => r.instant_sell_total) : null,
                no_sell_orders = rows.Where(r => r.buy_now_status == "empty").Select(r => r.item).ToList() is { Count: > 0 } ns ? ns : null,
                unknown = unknown.Count > 0 ? unknown : null,
                items = rows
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
            var (lines, unknown, _) = ParseItems(items, sde);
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
                unknown = unknown.Count > 0 ? unknown : null,
                items = types.Select(t =>
                {
                    if (global.TryGetValue(t.TypeId, out var worldwide))
                        return (object)new { item = t.Name, market = "global", sell = worldwide.BestSell, buy = worldwide.BestBuy, coverage = worldwide.Coverage };
                    var q = Hubs.Select(h => (Hub: h.Key, Q: perHub[h.Key][t.TypeId])).ToList();
                    var cheapest = q.Where(x => x.Q.BestSell is not null).OrderBy(x => x.Q.BestSell).FirstOrDefault();
                    var bestBid = q.Where(x => x.Q.BestBuy is not null).OrderByDescending(x => x.Q.BestBuy).FirstOrDefault();
                    var bestAsk = q.Where(x => x.Q.BestSell is not null).OrderByDescending(x => x.Q.BestSell).FirstOrDefault();
                    return new
                    {
                        item = t.Name,
                        hubs = q.ToDictionary(x => x.Hub, x => new { sell = x.Q.BestSell, buy = x.Q.BestBuy, coverage = x.Q.Coverage }),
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

    [McpServerTool(Name = "eve_fit_check"), Description("Check an EFT fit: what it costs at a hub (hull + modules + charges/drones), whether the logged-in character can fly the hull and use every module now, and the training plan (time) for what is missing.")]
    public static Task<string> FitCheck(
        SdeService sdeService,
        MarketService market,
        CharacterDataService me,
        [Description("EFT fit text (as exported by the game or Pyfa)")] string eft,
        [Description("Hub for prices: jita (default), amarr, dodixie, rens, hek")] string hub = "jita",
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var h = ResolveHub(hub);
            var (lines, unknown, shipName) = ParseItems(eft, sde);
            if (lines.Count == 0)
                throw new ArgumentException("No known items in the fit.");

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
                    can_fly_everything_now = blocked.Count == 0,
                    blocked_items = blocked.Select(b => new
                    {
                        item = b.Name,
                        needs = b.Missing.Select(x => $"{x.Skill} {Format.Roman(x.Need)} (have {x.Active}{(x.Trained > x.Active ? $", trained {x.Trained}" : "")})").ToList()
                    }).ToList(),
                    training_to_fly_all = steps.Count == 0 ? "nothing to train" : Format.Duration(steps.Sum(s => s.OmegaMinutes)),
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
                ship = shipName,
                hub = h.Name,
                total_cost_buy_now = complete ? cost : null,
                partial_cost_buy_now = complete ? null : cost,
                missing_on_market = priced.Where(p => p.status == "empty").Select(p => p.item).ToList() is { Count: > 0 } x ? x : null,
                unknown = unknown.Count > 0 ? unknown : null,
                items = priced,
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
                    var hist = await market.GetHistoryAsync(h.RegionId, t, ct) ?? [];
                    return (t, hist.TakeLast(30).Sum(x => x.Volume) / 30.0);
                }
                catch (Esi.EsiApiException) { return (t, 0.0); }
                finally { gate.Release(); }
            }))).ToDictionary(x => x.t, x => x.Item2);

            var all = candidates.Select(o =>
            {
                var q = quotes.GetValueOrDefault(o.TypeId);
                var reqCost = o.RequiredItems.Sum(r => (quotes.GetValueOrDefault(r.TypeId)?.BestSell ?? avg.GetValueOrDefault(r.TypeId)) * r.Quantity);
                double? PerLp(double? price) => price is { } p ? Math.Round((p * o.Quantity - o.IskCost - reqCost) / o.LpCost, 0) : null;
                var daily = volumes.GetValueOrDefault(o.TypeId);
                return new
                {
                    item = sde.TypeName(o.TypeId),
                    quantity = o.Quantity,
                    lp = o.LpCost,
                    isk = o.IskCost,
                    required_items = o.RequiredItems.Count == 0 ? null
                        : o.RequiredItems.Select(r => $"{sde.TypeName(r.TypeId)} x{r.Quantity}").ToList(),
                    isk_per_lp_instant_sell = PerLp(q?.BestBuy),
                    isk_per_lp_sell_order = PerLp(q?.BestSell),
                    daily_volume_30d = Math.Round(daily, 1),
                    liquidity = daily >= 50 * o.Quantity ? "good" : daily >= 5 * o.Quantity ? "ok" : "thin",
                    affordable_now = balance is { } b ? b / o.LpCost : (long?)null
                };
            })
            .OrderByDescending(r => r.liquidity == "thin" ? 0 : 1)
            .ThenByDescending(r => r.isk_per_lp_instant_sell ?? r.isk_per_lp_sell_order ?? 0)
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
