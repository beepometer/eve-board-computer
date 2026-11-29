using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Faction warfare status, epic arcs, and a hub-to-hub hauling planner.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class WorldTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- faction warfare ----

    [McpServerTool(Name = "eve_fw_status"), Description("Faction warfare overview: systems held per faction in each warzone, how many are contested, faction kill/VP stats, and contested systems near the character (jumps, victory points progress, occupier).")]
    public static Task<string> FwStatus(
        SdeService sdeService, CharacterDataService me, SearchService search, IHttpClientFactory httpFactory, Esi.EsiClient esi,
        [Description("Jumps around the character to list contested systems (default 10)")] int maxJumps = 10,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var systems = await esi.GetAsync<List<FwSystem>>("/fw/systems", ct) ?? [];
            var stats = await esi.GetAsync<List<JsonElement>>("/fw/stats", ct) ?? [];
            var names = await search.TryGetNamesAsync(systems.Select(s => s.OccupierFactionId).Concat(systems.Select(s => s.OwnerFactionId))
                .Concat(stats.Select(s => s.GetProperty("faction_id").GetInt64())), ct);

            Dictionary<long, int>? dist = null;
            try
            {
                var who = me.ResolveCharacter(character);
                if (await me.GetAsync<CharLocation>(who, "location", ct) is { } loc)
                    dist = Galaxy.Distances(sde, loc.SolarSystemId, Math.Clamp(maxJumps, 1, 40), false);
            }
            catch (NotLoggedInException) { /* not logged in */ }

            return new
            {
                factions = systems.GroupBy(s => s.OccupierFactionId).Select(g => new
                {
                    faction = names.GetValueOrDefault(g.Key, g.Key.ToString()),
                    systems = g.Count(),
                    contested = g.Count(s => s.Contested != "uncontested"),
                    taken_from_owner = g.Count(s => s.OwnerFactionId != s.OccupierFactionId)
                }).OrderByDescending(f => f.systems).ToList(),
                stats = stats.Select(s => new
                {
                    faction = names.GetValueOrDefault(s.GetProperty("faction_id").GetInt64(), s.GetProperty("faction_id").GetInt64().ToString()),
                    pilots = s.TryGetProperty("pilots", out var p) ? p.GetInt32() : 0,
                    kills_yesterday = s.GetProperty("kills").GetProperty("yesterday").GetInt32(),
                    victory_points_yesterday = s.GetProperty("victory_points").GetProperty("yesterday").GetInt32()
                }).ToList(),
                contested_near_you = dist is null ? null : systems
                    .Where(s => s.Contested != "uncontested" && dist.ContainsKey(s.SolarSystemId))
                    .OrderBy(s => dist[s.SolarSystemId])
                    .Take(15)
                    .Select(s => new
                    {
                        system = sde.Systems.GetValueOrDefault(s.SolarSystemId)?.Name,
                        jumps = dist[s.SolarSystemId],
                        occupier = names.GetValueOrDefault(s.OccupierFactionId),
                        status = s.Contested,
                        contested_pct = s.VictoryPointsThreshold > 0 ? Math.Round(100.0 * s.VictoryPoints / s.VictoryPointsThreshold, 1) : 0
                    }).ToList()
            };
        });

    private sealed class FwSystem
    {
        [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
        [JsonPropertyName("occupier_faction_id")] public long OccupierFactionId { get; set; }
        [JsonPropertyName("owner_faction_id")] public long OwnerFactionId { get; set; }
        [JsonPropertyName("contested")] public string Contested { get; set; } = "";
        [JsonPropertyName("victory_points")] public long VictoryPoints { get; set; }
        [JsonPropertyName("victory_points_threshold")] public long VictoryPointsThreshold { get; set; }
    }

    // ---- epic arcs ----

    [McpServerTool(Name = "eve_epic_arcs"), Description("Epic mission arcs from CCP's static data: name, faction, number of missions, the starting agent (level, corporation, system) and jumps from the character, restart interval. Epic arcs are long story chains with good rewards and standing gains.")]
    public static Task<string> EpicArcs(
        SdeService sdeService, EpicArcStore epicArcs, CharacterDataService me, SearchService search,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var arcs = await epicArcs.GetAsync(ct);
            Dictionary<long, int>? dist = null;
            try
            {
                var who = me.ResolveCharacter(character);
                if (await me.GetAsync<CharLocation>(who, "location", ct) is { } loc)
                    dist = Galaxy.Distances(sde, loc.SolarSystemId, 200, false);
            }
            catch (NotLoggedInException) { /* not logged in */ }
            var factions = await search.TryGetNamesAsync(arcs.Select(a => a.FactionId).OfType<long>(), ct);
            var agents = sde.Agents.ToDictionary(a => a.Id);

            return arcs.Select(a =>
            {
                var agent = a.FirstAgentId is { } id ? agents.GetValueOrDefault(id) : null;
                var system = agent is null ? 0 : sde.StationSystem.GetValueOrDefault(agent.LocationId);
                return new
                {
                    arc = a.Name,
                    faction = a.FactionId is { } f ? factions.GetValueOrDefault(f) : null,
                    missions = a.Missions,
                    start_agent = agent?.Name,
                    agent_level = agent?.Level,
                    corporation = agent is null ? null : sde.CorpNames.GetValueOrDefault(agent.CorporationId),
                    system = sde.Systems.GetValueOrDefault(system)?.Name,
                    security = sde.Systems.TryGetValue(system, out var s) ? Math.Round(s.Security, 1, MidpointRounding.AwayFromZero) : (double?)null,
                    jumps = dist is not null && dist.TryGetValue(system, out var j) ? j : (int?)null,
                    restart_days = a.RestartSeconds is { } r ? Math.Round(r / 86400.0, 1) : (double?)null
                };
            }).OrderBy(a => a.jumps ?? int.MaxValue).ToList();
        });

    // ---- hauling ----

    [McpServerTool(Name = "eve_haul_planner"), Description("Hauling/trade planner between two trade hubs: scans thousands of market items (Fuzzwork bulk prices) for goods to buy at the origin hub and sell instantly into buy orders at the destination, after sales tax (from the character's Accounting skill). Fits results to cargo m³ and budget; reports profit, ISK/m³, units and depth. Check route risk separately with eve_route_danger.")]
    public static Task<string> HaulPlanner(
        SdeService sdeService, MarketService market, CharacterDataService me, IHttpClientFactory httpFactory,
        [Description("Origin hub: jita, amarr, dodixie, rens, hek")] string from = "jita",
        [Description("Destination hub")] string to = "amarr",
        [Description("Cargo capacity in m³ (default 5000)")] double cargo = 5000,
        [Description("Budget in ISK (default 100,000,000)")] double budget = 100_000_000,
        [Description("Minimum margin % after tax (default 8)")] double minMargin = 8,
        [Description("Minimum profit per deal in ISK (default 1,000,000)")] double minProfit = 1_000_000,
        [Description("Results (default 15)")] int top = 15,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var a = MarketAdvisorTools.ResolveHub(from);
            var b = MarketAdvisorTools.ResolveHub(to);
            if (a.Key == b.Key) throw new ArgumentException("from and to must differ.");

            var accounting = 0;
            try { accounting = (await SkillService.LoadSkillsAsync(me, me.ResolveCharacter(character), ct)).Levels.Active.GetValueOrDefault(16622); }
            catch (NotLoggedInException) { /* default tax */ }
            var tax = (double)TradingFeeService.SalesTaxRate(accounting);

            // Candidates: published market items whose CCP reference price makes a haul worthwhile
            var reference = await market.ReferencePricesAsync(PriceBasis.Estimate, ct);
            var candidates = reference.Where(kv => kv.Value >= 50_000).Select(kv => kv.Key).Where(t => !MarketService.TradesGlobally(t) && sde.Types.TryGetValue(t, out var ty) && ty.Published && (ty.Volume ?? 0) > 0 && ty.Volume <= cargo).ToList();

            using var http = ThirdPartyHttp.Create(httpFactory);
            var origin = await FuzzworkClient.AggregatesAsync(http, a.StationId, candidates, ct);
            var dest = await FuzzworkClient.AggregatesAsync(http, b.StationId, candidates, ct);

            var limit = Math.Clamp(top, 1, 50);
            var shortlist = candidates.Where(t => origin.TryGetValue(t, out var o) && o.SellPrice > 0
                && dest.TryGetValue(t, out var d) && d.BuyPrice > 0)
                .Select(t =>
                {
                    var o = origin[t];
                    var d = dest[t];
                    var volume = sde.Types[t].Volume!.Value;
                    var units = Math.Min(Math.Min(o.SellVolume, d.BuyVolume), Math.Min(cargo / volume, budget / o.SellPrice));
                    return (TypeId: t, EstimatedProfit: units * (d.BuyPrice * (1 - tax) - o.SellPrice));
                })
                .OrderByDescending(t => t.EstimatedProfit).Take(Math.Min(50, limit * 2)).ToList();
            var ids = shortlist.Select(t => t.TypeId).ToList();
            var asks = await MarketAdvisorTools.QuoteAsync(market, a, ids, ct);
            var bids = await MarketAdvisorTools.QuoteAsync(market, b, ids, ct);
            var deals = ids.Select(id =>
            {
                var volume = sde.Types[id].Volume!.Value;
                var fill = VerifyHaul(asks[id], bids[id], (long)Math.Floor(cargo / volume), budget, tax, minMargin, minProfit);
                if (fill is null) return null;
                return new
                {
                    item = sde.TypeName(id),
                    units = fill.Units,
                    m3 = Math.Round(fill.Units * volume, 1),
                    cost = Math.Round(fill.Cost),
                    gross_proceeds = Math.Round(fill.Proceeds),
                    profit = Math.Round(fill.Profit),
                    margin_pct = Math.Round(fill.Margin, 1),
                    isk_per_m3 = Math.Round(fill.Profit / (fill.Units * volume)),
                    origin_coverage = asks[id].Coverage,
                    destination_coverage = bids[id].Coverage
                };
            }).Where(row => row is not null).OrderByDescending(row => row!.profit).Take(limit).ToList();
            return new
            {
                from = a.Name,
                to = b.Name,
                sales_tax_pct = Math.Round(tax * 100, 2),
                items_scanned = candidates.Count,
                deals,
                books_checked = ids.Count,
                route_risk = "Look up separately with eve_route_danger."
            };
        });


    internal sealed record HaulFill(long Units, double Cost, double Proceeds, double Profit, double Margin);

    internal static HaulFill? VerifyHaul(MarketAdvisorTools.Quote origin, MarketAdvisorTools.Quote destination,
        long capacity, double budget, double tax, double minMargin, double minProfit)
    {
        var max = origin.BuyNow(capacity, budget).Quantity;
        var quantities = new HashSet<long> { max };
        // Try depth tiers as smaller alternatives when a full hold would erode the margin.
        foreach (var orders in new[] { origin.Asks, destination.Bids })
        {
            long depth = 0;
            foreach (var order in orders)
            {
                depth += Math.Min(order.VolumeRemain, max - depth);
                quantities.Add(depth);
                if (depth == max) break;
            }
        }

        HaulFill? best = null;
        foreach (var quantity in quantities.Where(q => q > 0))
        {
            var buy = origin.BuyNow(quantity, budget);
            var sell = destination.InstantSell(buy.Quantity);
            if (sell.Quantity == 0) continue;
            if (sell.Quantity != buy.Quantity)
            {
                buy = origin.BuyNow(sell.Quantity, budget);
                if (buy.Quantity != sell.Quantity) continue;
            }
            var profit = sell.Total * (1 - tax) - buy.Total;
            var margin = profit / buy.Total * 100;
            if (margin >= minMargin && profit >= minProfit && (best is null || profit > best.Profit))
                best = new HaulFill(buy.Quantity, buy.Total, sell.Total, profit, margin);
        }
        return best;
    }
}
