using System.ComponentModel;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools for the EVE Universe: regions, systems, types, factions, activity, etc.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class UniverseTools
{
    [McpServerTool(Name = "eve_get_regions"), Description("Get a list of all EVE Online region IDs.")]
    public static Task<string> GetRegions(UniverseService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetRegionsAsync(ct));

    [McpServerTool(Name = "eve_get_region"), Description("Get details about a specific EVE Online region including its name, description, and constellation IDs.")]
    public static Task<string> GetRegion(
        UniverseService svc,
        [Description("The EVE region ID")] long regionId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetRegionAsync(regionId, ct), "Region not found.");

    [McpServerTool(Name = "eve_get_constellation"), Description("Get details about a specific constellation including its name, region, and system IDs.")]
    public static Task<string> GetConstellation(
        UniverseService svc,
        [Description("The EVE constellation ID")] long constellationId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetConstellationAsync(constellationId, ct), "Constellation not found.");

    [McpServerTool(Name = "eve_get_solar_system"), Description("Get details about a specific solar system including its name, security status, constellation, stations, stargates, and planets.")]
    public static Task<string> GetSolarSystem(
        UniverseService svc,
        [Description("The EVE solar system ID")] long systemId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetSystemAsync(systemId, ct), "Solar system not found.");

    [McpServerTool(Name = "eve_get_star"), Description("Get details about a star (type, name, luminosity, temperature, etc.).")]
    public static Task<string> GetStar(
        UniverseService svc,
        [Description("The EVE star ID")] long starId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetStarAsync(starId, ct), "Star not found.");

    [McpServerTool(Name = "eve_get_station"), Description("Get details about an NPC station (name, owner, type, services, etc.).")]
    public static Task<string> GetStation(
        UniverseService svc,
        [Description("The EVE station ID")] long stationId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetStationAsync(stationId, ct), "Station not found.");

    [McpServerTool(Name = "eve_get_stargate"), Description("Get details about a stargate (name, destination system/stargate).")]
    public static Task<string> GetStargate(
        UniverseService svc,
        [Description("The EVE stargate ID")] long stargateId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetStargateAsync(stargateId, ct), "Stargate not found.");

    [McpServerTool(Name = "eve_get_planet"), Description("Get details about a planet (name, type, position).")]
    public static Task<string> GetPlanet(
        UniverseService svc,
        [Description("The EVE planet ID")] long planetId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetPlanetAsync(planetId, ct), "Planet not found.");

    [McpServerTool(Name = "eve_get_moon"), Description("Get details about a moon (name, position).")]
    public static Task<string> GetMoon(
        UniverseService svc,
        [Description("The EVE moon ID")] long moonId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetMoonAsync(moonId, ct), "Moon not found.");

    [McpServerTool(Name = "eve_get_type"), Description("Get detailed info about an EVE item type (name, description, mass, volume, capacity, dogma attributes/effects, etc.).")]
    public static Task<string> GetType(
        UniverseService svc,
        [Description("The EVE type ID")] long typeId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetTypeAsync(typeId, ct), "Type not found.");

    [McpServerTool(Name = "eve_get_item_group"), Description("Get details about an item group (name, category, type IDs).")]
    public static Task<string> GetItemGroup(
        UniverseService svc,
        [Description("The item group ID")] long groupId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetGroupAsync(groupId, ct), "Group not found.");

    [McpServerTool(Name = "eve_get_categories"), Description("Get a list of all item category IDs.")]
    public static Task<string> GetCategories(UniverseService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetCategoriesAsync(ct));

    [McpServerTool(Name = "eve_get_category"), Description("Get details about an item category (name, group IDs).")]
    public static Task<string> GetCategory(
        UniverseService svc,
        [Description("The item category ID")] long categoryId,
        CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetCategoryAsync(categoryId, ct), "Category not found.");

    [McpServerTool(Name = "eve_get_factions"), Description("Get all EVE Online factions with their details (name, description, station systems, corporation, militia).")]
    public static Task<string> GetFactions(UniverseService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetFactionsAsync(ct));

    [McpServerTool(Name = "eve_get_races"), Description("Get all EVE Online playable races with their details.")]
    public static Task<string> GetRaces(UniverseService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetRacesAsync(ct));

    [McpServerTool(Name = "eve_get_bloodlines"), Description("Get all EVE Online playable bloodlines with their details.")]
    public static Task<string> GetBloodlines(UniverseService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetBloodlinesAsync(ct));

    [McpServerTool(Name = "eve_get_ancestries"), Description("Get all EVE Online playable ancestries with their details.")]
    public static Task<string> GetAncestries(UniverseService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetAncestriesAsync(ct));

    [McpServerTool(Name = "eve_get_system_jumps"), Description("Ship jumps in the last hour, for given solar systems or (without systemIds) the busiest systems. Systems with zero jumps are simply absent from ESI's data.")]
    public static Task<string> GetSystemJumps(
        UniverseService svc,
        SearchService search,
        [Description("Optional: comma-separated solar system IDs, max 200")] string? systemIds = null,
        [Description("Without systemIds: how many of the busiest systems to return (default 20, max 100)")] int top = 20,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 200);
            var map = ids.Count == 0 ? null : await svc.LiteAsync(ct) ?? throw new ArgumentException("Static system map unavailable.");
            var all = await UniverseService.ActivityAsync(() => svc.GetSystemJumpsPageAsync(ct), j => j.SystemId, ct);
            var selected = ids.Count > 0 ? ids : all?.Values.OrderByDescending(j => j.ShipJumps)
                .Take(Math.Clamp(top, 1, 100)).Select(j => j.SystemId).ToList() ?? [];
            var names = await search.TryGetNamesAsync(selected.Where(id => map is null), ct);
            return new
            {
                feed = all is null ? "unavailable" : "available",
                systems = selected.Select(id => new
                {
                    system_id = id,
                    name = map is null ? names.GetValueOrDefault(id) : map.Systems.GetValueOrDefault(id)?.Name,
                    status = map is not null && !map.Systems.ContainsKey(id) ? "unknown_system" : null,
                    ship_jumps = all is null || map is not null && !map.Systems.ContainsKey(id)
                        ? (long?)null : all.GetValueOrDefault(id)?.ShipJumps ?? 0
                })
            };
        });

    [McpServerTool(Name = "eve_get_system_kills"), Description("Ship, pod and NPC kills in the last hour, for given solar systems or (without systemIds) the systems with the most player ship kills. Systems with no kills are absent from ESI's data.")]
    public static Task<string> GetSystemKills(
        UniverseService svc,
        SearchService search,
        [Description("Optional: comma-separated solar system IDs, max 200")] string? systemIds = null,
        [Description("Without systemIds: how many systems to return (default 20, max 100)")] int top = 20,
        [Description("Without systemIds: rank by 'ship' (default), 'pod' or 'npc' kills")] string sortBy = "ship",
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 200);
            Func<Models.SystemKills, long> key = sortBy?.Trim().ToLowerInvariant() switch
            {
                "ship" or null => k => k.ShipKills,
                "pod" => k => k.PodKills,
                "npc" => k => k.NpcKills,
                _ => throw new ArgumentException("sortBy must be 'ship', 'pod' or 'npc'.", nameof(sortBy))
            };
            var map = ids.Count == 0 ? null : await svc.LiteAsync(ct) ?? throw new ArgumentException("Static system map unavailable.");
            var all = await UniverseService.ActivityAsync(() => svc.GetSystemKillsPageAsync(ct), k => k.SystemId, ct);
            var selected = ids.Count > 0 ? ids : all?.Values.OrderByDescending(key)
                .Take(Math.Clamp(top, 1, 100)).Select(k => k.SystemId).ToList() ?? [];
            var names = await search.TryGetNamesAsync(selected.Where(id => map is null), ct);
            return new
            {
                feed = all is null ? "unavailable" : "available",
                systems = selected.Select(id =>
                {
                    var known = map is null || map.Systems.ContainsKey(id);
                    var kills = all?.GetValueOrDefault(id);
                    var covered = known && all is not null;
                    return new
                    {
                        system_id = id,
                        name = map is null ? names.GetValueOrDefault(id) : map.Systems.GetValueOrDefault(id)?.Name,
                        status = known ? null : "unknown_system",
                        ship_kills = covered ? kills?.ShipKills ?? 0 : (long?)null,
                        pod_kills = covered ? kills?.PodKills ?? 0 : (long?)null,
                        npc_kills = covered ? kills?.NpcKills ?? 0 : (long?)null
                    };
                })
            };
        });
}
