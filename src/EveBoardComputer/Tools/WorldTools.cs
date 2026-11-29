using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Faction warfare status, epic arcs, and a hub-to-hub hauling planner.</summary>
[McpServerToolType]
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
        SdeService sdeService, CharacterDataService me, SearchService search,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var arcs = await ReadArcs(sdeService, ct);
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

    private sealed record Arc(string Name, long? FactionId, int Missions, long? FirstAgentId, long? RestartSeconds);

    private static List<Arc>? _arcs;

    private static async Task<List<Arc>> ReadArcs(SdeService sdeService, CancellationToken ct)
    {
        if (_arcs is not null) return _arcs;
        await sdeService.GetAsync(ct);
        using var zip = System.IO.Compression.ZipFile.OpenRead(sdeService.ZipPath);
        var entry = zip.GetEntry("epicArcs.jsonl") ?? throw new ArgumentException("epicArcs.jsonl missing from the SDE.");
        using var reader = new StreamReader(entry.Open());
        var list = new List<Arc>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            var missions = r.TryGetProperty("missions", out var m) ? m.EnumerateArray().ToList() : [];
            list.Add(new Arc(
                r.TryGetProperty("name", out var n) && n.TryGetProperty("en", out var en) ? en.GetString() ?? "" : "",
                r.TryGetProperty("factionID", out var f) ? f.GetInt64() : null,
                missions.Count,
                missions.Count > 0 && missions[0].TryGetProperty("agentID", out var a) ? a.GetInt64() : null,
                r.TryGetProperty("arcRestartInterval", out var ri) ? ri.GetInt64() : null));
        }
        return _arcs = list;
    }

    // ---- hauling ----

    [McpServerTool(Name = "eve_haul_planner"), Description("Hauling/trade planner between two trade hubs: scans thousands of market items (Fuzzwork bulk prices) for goods to buy at the origin hub and sell instantly into buy orders at the destination, after sales tax (from the character's Accounting skill). Fits results to cargo m³ and budget; reports profit, ISK/m³, units and depth. Also shows the route danger hint.")]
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
            try { accounting = (await StrategyTools.LoadSkillsAsync(me, me.ResolveCharacter(character), ct)).Levels.Active.GetValueOrDefault(16622); }
            catch (NotLoggedInException) { /* default tax */ }
            var tax = 0.075 * (1 - 0.11 * accounting);

            // Candidates: published market items whose CCP average price makes a haul worthwhile
            var avg = (await market.GetPricesAsync(ct) ?? []).Where(p => (p.AveragePrice ?? 0) >= 50_000).ToDictionary(p => p.TypeId, p => p.AveragePrice!.Value);
            var candidates = avg.Keys.Where(t => !MarketService.TradesGlobally(t) && sde.Types.TryGetValue(t, out var ty) && ty.Published && (ty.Volume ?? 0) > 0 && ty.Volume <= cargo).ToList();

            using var http = httpFactory.CreateClient(nameof(ZkillClient));
            async Task<Dictionary<long, Fuzz>> Aggregates(long station)
            {
                var result = new Dictionary<long, Fuzz>();
                foreach (var chunk in candidates.Chunk(200))
                {
                    var url = $"https://market.fuzzwork.co.uk/aggregates/?station={station}&types={string.Join(',', chunk)}";
                    using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
                    foreach (var p in doc.RootElement.EnumerateObject())
                        result[long.Parse(p.Name)] = new Fuzz(D(p.Value, "buy", "percentile"), D(p.Value, "buy", "volume"), D(p.Value, "sell", "percentile"), D(p.Value, "sell", "volume"));
                    await Task.Delay(150, ct); // be gentle with a free community service
                }
                return result;
            }
            var origin = await Aggregates(a.StationId);
            var dest = await Aggregates(b.StationId);

            var deals = candidates.Select(t =>
            {
                if (!origin.TryGetValue(t, out var o) || !dest.TryGetValue(t, out var d) || o.SellPrice <= 0 || d.BuyPrice <= 0)
                    return null;
                var net = d.BuyPrice * (1 - tax);
                var unitProfit = net - o.SellPrice;
                var margin = unitProfit / o.SellPrice * 100;
                if (margin < minMargin) return null;
                var volume = sde.Types[t].Volume ?? 1;
                var units = (long)Math.Floor(new[] { o.SellVolume, d.BuyVolume, cargo / volume, budget / o.SellPrice }.Min());
                if (units < 1 || units * unitProfit < minProfit) return null;
                return new
                {
                    item = sde.Types[t].Name,
                    buy_at = Math.Round(o.SellPrice, 2),
                    sell_to_buy_orders_at = Math.Round(d.BuyPrice, 2),
                    margin_pct = Math.Round(margin, 1),
                    units,
                    m3 = Math.Round(units * volume, 1),
                    cost = Math.Round(units * o.SellPrice),
                    profit = Math.Round(units * unitProfit),
                    isk_per_m3 = Math.Round(unitProfit / volume),
                    depth_at_destination = (long)d.BuyVolume
                };
            }).OfType<object>().Select(x => (dynamic)x)
              .OrderByDescending(x => (double)x.profit).Take(Math.Clamp(top, 1, 50)).Cast<object>().ToList();

            return new
            {
                from = a.Name,
                to = b.Name,
                sales_tax_pct = Math.Round(tax * 100, 2),
                items_scanned = candidates.Count,
                deals,
                note = "Buy price = 5th percentile of origin sell orders, sell = 95th percentile of destination buy orders (Fuzzwork). Each deal is sized independently; check eve_route_danger before hauling, and that prices still hold (they move)."
            };
        });

    private sealed record Fuzz(double BuyPrice, double BuyVolume, double SellPrice, double SellVolume);

    private static double D(JsonElement e, string side, string field)
        => e.TryGetProperty(side, out var s) && s.TryGetProperty(field, out var v)
           && double.TryParse(v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
}
