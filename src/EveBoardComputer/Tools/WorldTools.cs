using EveBoardComputer.Computer;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;
using static EveBoardComputer.Services.HaulPlanning;

namespace EveBoardComputer.Tools;

/// <summary>Faction warfare status, epic arcs, and a hub-to-hub hauling planner.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class WorldTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- faction warfare ----

    [McpServerTool(Name = "eve_fw_status"), Description("Read faction occupancy, yesterday’s stats and nearby contested systems.")]
    public static Task<string> FwStatus(
        SdeService sdeService, CharacterDataService me, SearchService search, FuzzworkClient fuzzwork, Esi.EsiClient esi,
        [Description("Jumps around the character to list contested systems (default 10)")] int maxJumps = 10,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var systemsFeed = await esi.GetAsync<List<FwSystem>>("/fw/systems", ct);
            var systems = systemsFeed ?? [];
            var statsFeed = await esi.GetAsync<List<JsonElement>>("/fw/stats", ct);
            var stats = statsFeed ?? [];
            var names = await search.TryGetNamesAsync(systems.Select(s => s.OccupierFactionId).Concat(systems.Select(s => s.OwnerFactionId))
                .Concat(stats.Select(s => s.GetProperty("faction_id").GetInt64())), ct);

            long? pilotId = null;
            Dictionary<long, int>? dist = null;
            try
            {
                var who = me.ResolveCharacter(character);
                pilotId = who.CharacterId;
                if (await me.GetAsync<CharLocation>(who, "location", ct) is { } loc)
                    dist = Galaxy.Distances(sde, loc.SolarSystemId, Math.Clamp(maxJumps, 1, 40), false);
            }
            catch (NotLoggedInException) { /* not logged in */ }

            var page = new ReferencePage(new { tool = "eve_fw_status", maxJumps, pilotId, detail }, limit, cursor, ct);
            return ToolProjection.Decision(new
            {
                systems_available = systemsFeed is not null,
                stats_available = statsFeed is not null,
                pilot_location_available = dist is not null,
                factions = systemsFeed is null ? null : systems.GroupBy(s => s.OccupierFactionId).Select(g => new
                {
                    faction = names.GetValueOrDefault(g.Key, g.Key.ToString()),
                    systems = g.Count(),
                    contested = g.Count(s => s.Contested != "uncontested"),
                    taken_from_owner = g.Count(s => s.OwnerFactionId != s.OccupierFactionId)
                }).OrderByDescending(f => f.systems).ToList(),
                stats = statsFeed is null ? null : stats.Select(s => new
                {
                    faction = names.GetValueOrDefault(s.GetProperty("faction_id").GetInt64(), s.GetProperty("faction_id").GetInt64().ToString()),
                    pilots = s.TryGetProperty("pilots", out var p) ? p.GetInt32() : 0,
                    kills_yesterday = s.GetProperty("kills").GetProperty("yesterday").GetInt32(),
                    victory_points_yesterday = s.GetProperty("victory_points").GetProperty("yesterday").GetInt32()
                }).ToList(),
                contested_near_you = dist is null || systemsFeed is null ? null : systems
                    .Where(s => s.Contested != "uncontested" && dist.ContainsKey(s.SolarSystemId))
                    .OrderBy(s => dist[s.SolarSystemId])
                    .ThenBy(s => s.SolarSystemId)
                    .Select(s => new
                    {
                        system = sde.Systems.GetValueOrDefault(s.SolarSystemId)?.Name,
                        jumps = dist[s.SolarSystemId],
                        occupier = names.GetValueOrDefault(s.OccupierFactionId),
                        status = s.Contested,
                        contested_pct = s.VictoryPointsThreshold > 0 ? Math.Round(100.0 * s.VictoryPoints / s.VictoryPointsThreshold, 1) : 0
                    }).ToList()
            }, page, detail, "contested_near_you", preview: ["/factions", "/stats"]);
        }, cancellationToken: ct);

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

    [McpServerTool(Name = "eve_epic_arcs"), Description("List epic arcs, starting agents, restart intervals and distance from the pilot.")]
    public static Task<string> EpicArcs(
        SdeService sdeService, EpicArcStore epicArcs, CharacterDataService me, SearchService search,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var arcs = await epicArcs.GetAsync(ct);
            long? pilotId = null;
            Dictionary<long, int>? dist = null;
            try
            {
                var who = me.ResolveCharacter(character);
                pilotId = who.CharacterId;
                if (await me.GetAsync<CharLocation>(who, "location", ct) is { } loc)
                    dist = Galaxy.Distances(sde, loc.SolarSystemId, 200, false);
            }
            catch (NotLoggedInException) { /* not logged in */ }
            var factions = await search.TryGetNamesAsync(arcs.Select(a => a.FactionId).OfType<long>(), ct);
            var agents = sde.Agents.ToDictionary(a => a.Id);

            var rows = arcs.Select(a =>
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
            }).OrderBy(a => a.jumps ?? int.MaxValue).ThenBy(a => a.arc, StringComparer.Ordinal).ToArray();
            var page = new ReferencePage(new { tool = "eve_epic_arcs", pilotId }, limit, cursor, ct);
            return page.Rows(rows, new { pilot_location_available = dist is not null }, field: "arcs");
        }, cancellationToken: ct);

    // ---- hauling ----

    [McpServerTool(Name = "eve_haul_planner"), Description("Find executable hub hauls within cargo and budget, or refresh an exact quote.")]
    public static Task<string> HaulPlanner(
        SdeService sdeService, MarketService market, CharacterDataService me, FuzzworkClient fuzzwork, HaulQuoteIds quoteIds,
        [Description("Origin hub: jita, amarr, dodixie, rens, hek")] string from = "jita",
        [Description("Destination hub")] string to = "amarr",
        [Description("Cargo capacity in m³ (default 5000)")] double cargo = 5000,
        [Description("Budget in ISK (default 100,000,000)")] double budget = 100_000_000,
        [Description("Minimum margin % after tax (default 8)")] double minMargin = 8,
        [Description("Minimum profit per deal in ISK (default 1,000,000)")] double minProfit = 1_000_000,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description("Refresh the identical load from this returned quote_id")] string? quoteId = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!string.IsNullOrWhiteSpace(quoteId))
            {
                if (cursor is not null)
                    throw new ArgumentException("A quote refresh does not page.", nameof(cursor));
                return await RefreshHaulQuoteAsync(market, quoteIds, quoteId.Trim(), ct);
            }

            var sde = await sdeService.GetAsync(ct);
            var a = MarketAdvisorTools.ResolveHub(from);
            var b = MarketAdvisorTools.ResolveHub(to);
            if (a.Key == b.Key) throw new ArgumentException("from and to must differ.");
            if (!double.IsFinite(cargo) || cargo < 0) throw new ArgumentException("cargo must be finite and nonnegative.");
            if (!double.IsFinite(budget) || budget < 0) throw new ArgumentException("budget must be finite and nonnegative.");
            if (!double.IsFinite(minMargin) || !double.IsFinite(minProfit))
                throw new ArgumentException("minMargin and minProfit must be finite.");

            var accounting = 0;
            long? pilotId = null;
            try
            {
                var who = me.ResolveCharacter(character);
                pilotId = who.CharacterId;
                accounting = (await SkillService.LoadSkillsAsync(me, who, ct)).Levels.Active.GetValueOrDefault(16622);
            }
            catch (NotLoggedInException) { /* default tax */ }
            var tax = (double)TradingFeeService.SalesTaxRate(accounting);

            var page = new ReferencePage(new { tool = "eve_haul_planner", from = a.Key, to = b.Key,
                cargo, budget, minMargin, minProfit, pilotId }, limit, cursor, ct);
            var shortlist = await ShortlistHaulsAsync(sde, market, fuzzwork, a, b, cargo, budget, tax,
                minMargin, minProfit, 50, ct);
            var matches = new List<VerifiedHaul>();
            var rejections = new Dictionary<string, int>();
            VerifiedHaul? nearMiss = null;
            var checkedBooks = 0;
            var verifiedBooks = 0;
            // Keep the existing ceiling of 50 pairs (up to three pages per hub) even with backfill.
            var batchSize = 30;
            while (checkedBooks < shortlist.Ids.Count && matches.Count == 0)
            {
                var ids = shortlist.Ids.Skip(checkedBooks).Take(batchSize).ToList();
                var asks = await MarketQuotes.QuoteAsync(market, a, ids, ct);
                var bids = await MarketQuotes.QuoteAsync(market, b, ids, ct);
                checkedBooks += ids.Count;
                batchSize = 10;
                var now = DateTimeOffset.UtcNow;
                foreach (var id in ids)
                {
                    var origin = asks[id];
                    var destination = bids[id];
                    if (!origin.Fresh(now, requireBids: false) || !destination.Fresh(now))
                    {
                        Reject("books_unavailable");
                        continue;
                    }

                    verifiedBooks++;
                    var volume = CargoVolume(sde, id)!.Value;
                    var evaluation = EvaluateHaul(origin, destination, UnitCapacity(cargo, volume), budget, tax, minMargin, minProfit);
                    if (evaluation.Deal is { } deal)
                    {
                        matches.Add(new(id, volume, deal, origin.ObservedAt!.Value, destination.ObservedAt!.Value));
                        continue;
                    }
                    if (evaluation.BestFill is not { } fill)
                    {
                        Reject(evaluation.NoFillReason!);
                        continue;
                    }
                    Reject(ThresholdMiss(fill, minMargin, minProfit));
                    if (nearMiss is null || fill.Profit > nearMiss.Fill.Profit)
                        nearMiss = new(id, volume, fill, origin.ObservedAt!.Value, destination.ObservedAt!.Value);
                }
            }

            var deals = matches.OrderByDescending(row => row.Fill.Profit).ThenBy(row => row.TypeId).ToArray();
            object Describe(VerifiedHaul match)
            {
                var (id, volume, fill, originAt, destinationAt) = match;
                var route = new HaulBoardRoute(a.Key, b.Key, id, fill.Units);
                return new
                {
                    quote_id = quoteIds.Issue(route, originAt, destinationAt),
                    haul_route = route,
                    evidence_at = match.EvidenceAt,
                    item = ToolOutput.Excerpt(sde.TypeName(id), 160),
                    units = fill.Units,
                    executable_buy_units = fill.BuyDepth,
                    executable_sell_units = fill.SellDepth,
                    m3 = Math.Round(fill.Units * volume, 1),
                    cost = Math.Round(fill.Cost),
                    gross_proceeds = Math.Round(fill.Proceeds),
                    profit = Math.Round(fill.Profit),
                    margin_pct = Math.Round(fill.Margin, 1),
                    isk_per_m3 = Math.Round(fill.Profit / (fill.Units * volume)),
                    origin_coverage = "complete",
                    destination_coverage = "complete"
                };
            }
            var reason = deals.Length > 0 ? null
                : shortlist.Scanned == 0 ? "no_eligible_types"
                : shortlist.Priced == 0 ? "no_two_sided_prices"
                : checkedBooks == 0 ? "no_candidate_fits_budget"
                : verifiedBooks == 0 ? "no_fresh_books"
                : nearMiss is null ? "no_executable_load"
                : "below_thresholds";
            var summary = new
            {
                from = a.Name,
                to = b.Name,
                origin_station_id = a.StationId,
                destination_station_id = b.StationId,
                sales_tax_pct = Math.Round(tax * 100, 2),
                items_scanned = shortlist.Scanned,
                candidate_types = shortlist.Affordable,
                books_checked = checkedBooks,
                books_verified = verifiedBooks,
                items_with_incomplete_books = checkedBooks > verifiedBooks ? checkedBooks - verifiedBooks : (int?)null,
                no_deal_reason = reason,
                rejections = reason is not null && rejections.Count > 0 ? rejections : null,
                best_near_miss = deals.Length == 0 && nearMiss is { } miss ? new
                {
                    type_id = miss.TypeId,
                    item = ToolOutput.Excerpt(sde.TypeName(miss.TypeId), 160),
                    evidence_at = miss.EvidenceAt,
                    units = miss.Fill.Units,
                    m3 = miss.Fill.Units * miss.Volume,
                    cost = Math.Round(miss.Fill.Cost, 2),
                    gross_proceeds = Math.Round(miss.Fill.Proceeds, 2),
                    profit = Math.Round(miss.Fill.Profit, 2),
                    margin_pct = Math.Round(miss.Fill.Margin, 2),
                    min_profit = Format.IskAmount(minProfit),
                    min_margin_pct = minMargin,
                    reason = ThresholdMiss(miss.Fill, minMargin, minProfit)
                } : null,
                route_risk = "Look up separately with eve_route_danger."
            };

            return page.Rows(deals, summary, 5, project: rows => rows.Select(Describe).ToArray(), field: "deals");

            void Reject(string reason) => rejections[reason] = rejections.GetValueOrDefault(reason) + 1;
        }, cancellationToken: ct);
}
