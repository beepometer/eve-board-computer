using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Decision tools that combine the character's data with CCP's static data
/// (SDE) and kill activity: ship skills, nearby agents, and route danger.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class StrategyTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- ships the character can use ----

    [McpServerTool(Name = "eve_me_can_fly"), Description("For ships in the character inventory: can they fly it right now, and can they use every fitted module? Lists what blocks each one and whether that is an Alpha-clone cap (trained but inactive) or untrained skills.")]
    public static Task<string> CanFly(
        SdeService sdeService,
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description("Number of ship stacks to skip")] int offset = 0,
        [Description("Max stacks (default 60, max 300)")] int limit = 60)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var planner = new SkillPlanner(sde);
            var who = me.ResolveCharacter(character);
            var (levels, _) = await SkillService.LoadSkillsAsync(me, who, ct);
            var inventory = await me.GetAssetsAsync(who, ct);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);

            bool IsShip(long typeId) => sde.Types.TryGetValue(typeId, out var t) && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId == 6;
            var ships = inventory.Ships(IsShip);
            var fitItems = inventory.Rows.Where(a => Eft.IsFitFlag(a.LocationFlag) && a.LocationFlag != "Cargo").ToLookup(a => a.LocationId);

            object Blockers(List<SkillPlanner.Missing> m) => m.Select(x => new
            {
                skill = $"{x.Skill} {Format.Roman(x.Need)}",
                trained = x.Trained,
                active = x.Active,
                fix = x.Trained >= x.Need ? "Omega (already trained)" : x.Need <= x.AlphaCap ? "train (Alpha can)" : "train as Omega"
            }).ToList();

            var rows = ships.Select(s =>
            {
                var shipMissing = planner.MissingFor(s.TypeId, levels);
                var modules = fitItems[s.ItemId]
                    .Select(a => a.TypeId).Distinct()
                    .Select(t => (Type: t, Missing: planner.MissingFor(t, levels)))
                    .Where(x => x.Missing.Count > 0)
                    .ToList();
                return new
                {
                    ship = planner.Name(s.TypeId),
                    location_id = s.LocationId,
                    quantity = s.Quantity,
                    can_fly_now = shipMissing.Count == 0,
                    ship_blockers = shipMissing.Count > 0 ? Blockers(shipMissing) : null,
                    unusable_modules = inventory.Complete && modules.Count > 0
                        ? modules.Select(m => new { module = planner.Name(m.Type), blockers = Blockers(m.Missing) }).ToList()
                        : null
                };
            }).OrderByDescending(r => r.can_fly_now).ToList();

            var listed = rows.Skip(offset).Take(Math.Clamp(limit, 1, 300)).ToArray();
            var names = await me.LookupNamesAsync(who, listed.Select(s => s.location_id), ct);
            return new
            {
                character = who.Name,
                alpha_clone = SkillService.LooksAlpha(levels),
                inventory_complete = inventory.Complete,
                pages_read = inventory.PagesRead,
                total_pages = inventory.TotalPages,
                flyable = inventory.Complete ? rows.Where(r => r.can_fly_now).Sum(r => r.quantity) : (long?)null,
                total = inventory.Complete ? rows.Sum(r => r.quantity) : (long?)null,
                next_offset = (long)offset + listed.Length < rows.Count ? offset + listed.Length : (int?)null,
                ships = listed.Select(r => new { r.ship, location = names.DisplayName(r.location_id), r.quantity, r.can_fly_now, r.ship_blockers, r.unusable_modules }),
                unavailable = names.Unavailable
            };
        });

    // ---- agents ----

    private static double RequiredStanding(int level) => 2 * level - 3;

    internal static (double Best, bool Blocked, bool Usable) AgentAccess(int level, double? agent, double? corporation, double? faction)
    {
        var best = Math.Max(agent ?? 0, Math.Max(corporation ?? 0, faction ?? 0));
        var blocked = level > 1 && (agent <= -2 || corporation <= -2 || faction <= -2);
        return (best, blocked, level == 1 || !blocked && best >= RequiredStanding(level));
    }

    [McpServerTool(Name = "eve_find_agents"), Description("Mission agents the character can use now, nearest first, using their standings (agent, corporation or faction; Connections/Diplomacy applied) and jump distance from where they are (optionally high-sec-only routes). Also lists the closest agents one level up and the standing still needed.")]
    public static Task<string> FindAgents(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Division: 'Security' (combat, default), 'Distribution' (hauling), 'Mining', or any division name")] string division = "Security",
        [Description("Optional: only this agent level (1-5); default: the highest level the character can use")] int? level = null,
        [Description("Max jumps from the character's current system (default 10, max 30)")] int maxJumps = 10,
        [Description("Only routes through high-sec (default true)")] bool highSecOnly = true,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (level is < 1 or > 5)
                throw new ArgumentOutOfRangeException(nameof(level), "Agent level must be 1–5.");
            var sde = await sdeService.GetAsync(ct);
            var who = me.ResolveCharacter(character);
            var location = await me.GetAsync<CharLocation>(who, "location", ct)
                           ?? throw new ArgumentException("Could not read the character's location.");
            var standings = await me.GetAsync<List<Standing>>(who, "standings", ct) ?? [];
            var (levels, _) = await SkillService.LoadSkillsAsync(me, who, ct);

            const long connections = 3359, diplomacy = 3357;
            double Effective(double raw) => raw >= 0
                ? raw + (10 - raw) * 0.04 * levels.Active.GetValueOrDefault(connections)
                : raw + (10 - raw) * 0.04 * levels.Active.GetValueOrDefault(diplomacy);
            var byId = standings.ToDictionary(s => s.FromId, s => Effective(s.Value));
            double? S(long id) => byId.TryGetValue(id, out var v) ? v : null;

            var divisionId = sde.Divisions.FirstOrDefault(d => d.Value.Equals(division.Trim(), StringComparison.OrdinalIgnoreCase)).Key;
            if (divisionId == 0)
                throw new ArgumentException($"Unknown division '{division}'. Known: {string.Join(", ", sde.Divisions.Values.Distinct().Order())}.");

            var dist = Galaxy.Distances(sde, location.SolarSystemId, Math.Clamp(maxJumps, 0, 30), highSecOnly);

            var candidates = sde.Agents
                .Where(a => a.DivisionId == divisionId && a.AgentTypeId == 2) // BasicAgent: regular mission agents
                .Select(a =>
                {
                    var system = sde.StationSystem.GetValueOrDefault(a.LocationId);
                    sde.CorpFaction.TryGetValue(a.CorporationId, out var faction);
                    var access = AgentAccess(a.Level, S(a.Id), S(a.CorporationId), S(faction));
                    return (Agent: a, System: system, Best: access.Best, Blocked: access.Blocked, Usable: access.Usable,
                        Jumps: dist.TryGetValue(system, out var j) ? j : (int?)null);
                })
                .Where(x => x.Jumps is not null && x.System != 0)
                .ToList();

            var usable = candidates.Where(x => x.Usable).ToList();
            var topLevel = level ?? (usable.Count > 0 ? usable.Max(x => x.Agent.Level) : 1);

            object Row((SdeAgent Agent, long System, double Best, bool Blocked, bool Usable, int? Jumps) x) => new
            {
                agent = x.Agent.Name,
                level = x.Agent.Level,
                corporation = sde.CorpNames.GetValueOrDefault(x.Agent.CorporationId),
                system = sde.Systems.TryGetValue(x.System, out var s) ? s.Name : x.System.ToString(),
                security = s is null ? (double?)null : Math.Round(s.Security, 1, MidpointRounding.AwayFromZero),
                jumps = x.Jumps,
                station_id = x.Agent.LocationId,
                best_standing = Math.Round(x.Best, 2),
                locator = x.Agent.IsLocator ? true : (bool?)null
            };

            var now = usable.Where(x => x.Agent.Level == topLevel).OrderBy(x => x.Jumps).ThenByDescending(x => x.Best).Take(15).ToList();
            var next = candidates.Where(x => x.Agent.Level == topLevel + 1 && !x.Blocked && x.Best < RequiredStanding(x.Agent.Level))
                .OrderByDescending(x => x.Best).ThenBy(x => x.Jumps).Take(8)
                .Select(x => new { gap = Math.Round(RequiredStanding(x.Agent.Level) - x.Best, 2), row = Row(x) }).ToList();

            return new
            {
                character = who.Name,
                from = sde.Systems.GetValueOrDefault(location.SolarSystemId)?.Name,
                division = sde.Divisions[divisionId],
                routes = highSecOnly ? "high-sec only" : "any security",
                level_shown = topLevel,
                usable_by_level = usable.GroupBy(x => x.Agent.Level).OrderBy(g => g.Key).ToDictionary(g => $"L{g.Key}", g => g.Count()),
                agents = now.Select(Row).ToList(),
                next_level_closest_to_unlock = next.Count > 0 ? next : null,
                skills_applied = new { connections = levels.Active.GetValueOrDefault(connections), diplomacy = levels.Active.GetValueOrDefault(diplomacy) },
                note = "Standing needed: L2 1.0, L3 3.0, L4 5.0, L5 7.0 (agent, corp or faction). L2–L5 also require each applicable standing above -2."
            };
        });

    // ---- route danger ----

    [McpServerTool(Name = "eve_route_danger"), Description("Plan a stargate route (shortest/secure/insecure) and check PvP activity, gate camps and usual activity per system. Supply character to return a checked_route for eve_set_destination.")]
    public static Task<string> RouteDanger(
        SdeService sdeService,
        InfrastructureService infra,
        UniverseService universe,
        SearchService search,
        ZkillClient zkill,
        HazardPriorService hazard,
        CharacterDataService me,
        [Description("Origin system name or ID")] string origin,
        [Description("Destination system or NPC station name or ID, or structure ID")] string destination,
        [Description("'shortest' (default), 'secure' or 'insecure'")] string flag = "shortest",
        [Description("Hours of kill history to check (1-24, default 3)")] int hours = 3,
        [Description("Name or ID of the pilot who will fly this route")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var from = sde.ResolveSystem(origin);
            var pilot = character is null ? null : me.ResolveCharacter(character);
            var target = await RouteService.ResolveAsync(destination, sde, search, requireSystem: true, ct, me, pilot);
            var to = target.SystemId ?? throw new ArgumentException("Destination system unavailable.");
            var route = await infra.GetRouteAsync(from, to, flag, null, ct)
                        ?? throw new ArgumentException("No route between those systems.");
            var window = Math.Clamp(hours, 1, 24);

            var hourly = await UniverseService.ActivityAsync(() => universe.GetSystemKillsPageAsync(ct), k => k.SystemId, ct);
            var coverage = await CheckRouteKillsAsync(zkill, route,
                id => !Galaxy.IsHighSec(sde, id) || HasHourlyKills(hourly?.GetValueOrDefault(id)), window, ct);
            // Weekly hour-of-week profiles share the REST cooldown.
            var throttled = coverage.Values.Any(result => result.Coverage == "throttled");
            if (!throttled)
            {
                var checkedIds = coverage.Where(kv => kv.Value.Coverage is "complete" or "partial").Select(kv => kv.Key);
                try { await hazard.EnsureAsync(checkedIds, 6, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or ZkillBusyException or OperationCanceledException) { }
            }
            var now = DateTime.UtcNow;

            var groupIds = coverage.Values.SelectMany(r => r.Page?.Kills ?? []).SelectMany(k => k.Attackers)
                .Select(a => a.AllianceId ?? a.CorporationId ?? 0).Where(id => id > 0);
            var names = await search.TryGetNamesAsync(groupIds.GroupBy(i => i).OrderByDescending(g => g.Count()).Take(50).Select(g => g.Key), ct);

            var systems = route.Select((id, i) =>
            {
                var s = sde.Systems.GetValueOrDefault(id);
                var row = coverage[id];
                var hour = hourly?.GetValueOrDefault(id);
                var hasHourly = s is not null && hourly is not null;
                var pvp = row.PlayerKills;
                var onGates = pvp.Where(k => k.Zkb?.LocationId is >= 50_000_000 and < 60_000_000).ToList();
                var recent = pvp.Count > 0 ? pvp.Max(k => k.KillmailTime) : (DateTime?)null;
                var risk = RouteRisk(pvp.Count, onGates, row.Coverage == "complete", hour, now);
                var prior = hazard.Store.Get(id);
                return new
                {
                    jump = i,
                    system = s?.Name ?? id.ToString(),
                    security = s is null ? (double?)null : Math.Round(s.Security, 1, MidpointRounding.AwayFromZero),
                    risk,
                    usually = prior?.Usually(now),
                    usual_kills_per_hour = prior is null ? (double?)null : Math.Round(prior.At(now), 2),
                    ship_kills_last_hour = hasHourly ? hour?.ShipKills ?? 0 : (long?)null,
                    pod_kills_last_hour = hasHourly ? hour?.PodKills ?? 0 : (long?)null,
                    window_coverage = row.Coverage,
                    totals_are_lower_bounds = row.TotalsAreLowerBounds,
                    pvp_kills_window = row.KillCount,
                    kills_on_stargates = row.Page is null ? (int?)null : onGates.Count,
                    last_kill = recent,
                    isk_lost = row.IskLost,
                    attackers = pvp.Count == 0 ? null : pvp.SelectMany(k => k.Attackers)
                        .GroupBy(a => a.AllianceId ?? a.CorporationId ?? 0).Where(g => g.Key > 0)
                        .OrderByDescending(g => g.Count()).Take(3)
                        .Select(g => names.GetValueOrDefault(g.Key, g.Key.ToString())).ToList(),
                    attacker_ships = pvp.Count == 0 ? null : pvp.SelectMany(k => k.Attackers).Select(a => a.ShipTypeId ?? 0)
                        .Where(t => t > 0).GroupBy(t => t).OrderByDescending(g => g.Count()).Take(4)
                        .Select(g => sde.TypeName(g.Key)).ToList()
                };
            }).ToList();

            return new
            {
                from = sde.Systems[from].Name,
                to = target.Name,
                flag,
                jumps = route.Count - 1,
                checked_route = pilot is null ? null : new ActionTools.CheckedRoute(pilot.CharacterId, target.Id, route),
                window_hours = window,
                kill_feed = hourly is null ? "unavailable" : "available",
                worst = systems.Where(s => s.risk is "likely gate camp" or "high").Select(s => $"{s.system} ({s.risk})").ToList(),
                usually_busy_now = systems.Where(s => s.usually == "usually busy at this hour").Select(s => $"{s.system} (about {s.usual_kills_per_hour:0.#} kills an hour)").ToList(),
                systems,
                window_coverage = systems.All(s => s.window_coverage == "complete") ? "complete" : "partial"
            };
        });

    internal sealed record RouteKills(string Coverage, ZkillRecentKills? Page = null)
    {
        public List<ZkillKill> PlayerKills { get; } = (Page?.Kills ?? []).Where(k => k.Zkb?.Npc != true).ToList();
        public bool TotalsAreLowerBounds => Page?.IsPartial == true;
        public int? KillCount => Page is null ? null : PlayerKills.Count;
        public double? IskLost => Page is null ? null : Math.Round(PlayerKills.Sum(k => k.Zkb?.TotalValue ?? 0));
    }

    internal static async Task<Dictionary<long, RouteKills>> CheckRouteKillsAsync(ZkillClient zkill, IEnumerable<long> route,
        Func<long, bool> eligible, int window, CancellationToken ct)
    {
        var results = new Dictionary<long, RouteKills>();
        var selected = 0;
        var throttled = false;
        foreach (var id in route.Distinct())
        {
            if (!eligible(id)) results[id] = new("skipped");
            else if (selected++ >= 20) results[id] = new("capped");
            else if (throttled) results[id] = new("throttled");
            else
            {
                try
                {
                    var page = await zkill.RecentKillsAsync(id, window * 3600, ct);
                    results[id] = new(page.IsPartial ? "partial" : "complete", page);
                }
                catch (ZkillBusyException)
                {
                    throttled = true;
                    results[id] = new("throttled");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
                {
                    results[id] = new("failed");
                }
            }
        }
        return results;
    }

    private static bool HasHourlyKills(SystemKills? hour) => hour is { ShipKills: > 0 } or { PodKills: > 0 };

    internal static string RouteRisk(int pvp, IReadOnlyList<ZkillKill> onGates, bool complete, SystemKills? hour, DateTime now)
    {
        var freshSince = now.AddHours(-1);
        if (onGates.GroupBy(k => k.Zkb!.LocationId).Any(g => g.Count() >= 2 && g.Any(k => k.KillmailTime >= freshSince)))
            return "likely gate camp";
        if (pvp >= 5) return "high";
        if (pvp > 0 || HasHourlyKills(hour)) return "some activity";
        return complete ? "quiet" : "unknown";
    }

    // ---- helpers ----

    internal static (string Text, int? Level) SplitLevel(string raw)
    {
        var parts = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            var last = parts[^1].ToUpperInvariant();
            int? lvl = last switch { "I" or "1" => 1, "II" or "2" => 2, "III" or "3" => 3, "IV" or "4" => 4, "V" or "5" => 5, _ => null };
            if (lvl is not null)
                return (string.Join(' ', parts[..^1]), lvl);
        }
        return (raw.Trim(), null);
    }

    public sealed class Standing
    {
        [JsonPropertyName("from_id")] public long FromId { get; set; }
        [JsonPropertyName("from_type")] public string FromType { get; set; } = "";
        [JsonPropertyName("standing")] public double Value { get; set; }
    }
}
