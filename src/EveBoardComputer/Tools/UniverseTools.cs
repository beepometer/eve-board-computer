using System.ComponentModel;
using System.Text.Json.Serialization;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools for the EVE Universe: regions, systems, types, factions, activity, etc.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class UniverseTools
{
    [JsonConverter(typeof(JsonStringEnumConverter<MapKind>))]
    public enum MapKind
    {
        [JsonStringEnumMemberName("region")] Region,
        [JsonStringEnumMemberName("constellation")] Constellation,
        [JsonStringEnumMemberName("system")] System,
        [JsonStringEnumMemberName("star")] Star,
        [JsonStringEnumMemberName("station")] Station,
        [JsonStringEnumMemberName("stargate")] Stargate,
        [JsonStringEnumMemberName("planet")] Planet,
        [JsonStringEnumMemberName("moon")] Moon
    }

    [McpServerTool(Name = "eve_map"), Description("List regions or look up a map object.")]
    public static Task<string> Map(
        UniverseService universe,
        [Description("Map object kind.")] MapKind kind,
        [Description("Object ID. Omit to list regions.")] long? id = null,
        [Description("children for region, constellation or system. description for region.")] string? detail = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var page = new ReferencePage(new { tool = "eve_map", kind, id, detail }, limit, cursor, ct);
            if (id is null && kind == MapKind.Region && detail is null)
                return page.Rows((await universe.GetRegionsAsync(ct) ?? []).Order().ToArray(), defaultLimit: 50);
            if (id is not > 0)
                throw new ArgumentException("Give a positive map object ID.", nameof(id));
            if (detail is not null && (kind, detail) is not
                ((MapKind.Region, "description" or "children") or (MapKind.Constellation or MapKind.System, "children")))
                throw new ArgumentException("detail is unavailable for this kind.", nameof(detail));

            var key = id.Value;
            if (kind == MapKind.Region && await universe.GetRegionAsync(key, ct) is { } region)
            {
                var summary = new { region_id = key, name = region.Name, constellation_count = region.Constellations.Count };
                return detail switch
                {
                    "children" => page.Rows(region.Constellations.Order().ToArray(), summary, defaultLimit: 50),
                    "description" => page.Text(region.Description, summary),
                    _ => page.Record(summary)
                };
            }
            if (kind == MapKind.Constellation && await universe.GetConstellationAsync(key, ct) is { } constellation)
            {
                var summary = new { constellation_id = key, name = constellation.Name, region_id = constellation.RegionId,
                    position = constellation.Position, system_count = constellation.Systems.Count };
                return detail == "children"
                    ? page.Rows(constellation.Systems.Order().ToArray(), summary, defaultLimit: 50)
                    : page.Record(summary);
            }
            if (kind == MapKind.System && await universe.GetSystemAsync(key, ct, details: detail == "children") is { } system)
            {
                var summary = new
                {
                    system_id = key, name = system.Name, constellation_id = system.ConstellationId,
                    security_status = system.SecurityStatus, security_class = system.SecurityClass,
                    star_id = system.StarId, position = system.Position, stargate_count = system.Stargates?.Count
                };
                return detail == "children" ? page.Rows(SystemChildren(system).ToArray(), summary) : page.Record(summary);
            }

            if (kind is MapKind.Region or MapKind.Constellation or MapKind.System)
                return null;
            object? record = kind switch
            {
                MapKind.Star => await universe.GetStarAsync(key, ct),
                MapKind.Station => await universe.GetStationAsync(key, ct),
                MapKind.Stargate => await universe.GetStargateAsync(key, ct),
                MapKind.Planet => await universe.GetPlanetAsync(key, ct),
                MapKind.Moon => await universe.GetMoonAsync(key, ct),
                _ => throw new ArgumentException("Choose a map kind from the schema.", nameof(kind))
            };
            return page.Record(record, id: kind == MapKind.Star ? key : null);
        }, "Map object not found.", cancellationToken: ct);

    private sealed record MapChild(string kind, long id, long? planet_id = null);

    private static IEnumerable<MapChild> SystemChildren(SolarSystem system)
    {
        foreach (var id in (system.Stargates ?? []).Order())
            yield return new("stargate", id);
        foreach (var id in (system.Stations ?? []).Order())
            yield return new("station", id);
        foreach (var planet in (system.Planets ?? []).OrderBy(p => p.PlanetId))
        {
            yield return new("planet", planet.PlanetId);
            foreach (var id in (planet.Moons ?? []).Order())
                yield return new("moon", id, planet.PlanetId);
            foreach (var id in (planet.AsteroidBelts ?? []).Order())
                yield return new("asteroid_belt", id, planet.PlanetId);
        }
    }

    [JsonConverter(typeof(JsonStringEnumConverter<ItemKind>))]
    public enum ItemKind
    {
        [JsonStringEnumMemberName("type")] Type,
        [JsonStringEnumMemberName("group")] Group,
        [JsonStringEnumMemberName("category")] Category,
        [JsonStringEnumMemberName("market_group")] MarketGroup,
        [JsonStringEnumMemberName("dogma_attribute")] DogmaAttribute,
        [JsonStringEnumMemberName("dogma_effect")] DogmaEffect
    }

    [McpServerTool(Name = "eve_item_catalog"), Description("List item categories or look up a type, group or dogma definition.")]
    public static Task<string> ItemCatalog(
        UniverseService universe,
        MarketService market,
        InfrastructureService infrastructure,
        [Description("Catalogue kind. group and market_group use separate IDs.")] ItemKind kind,
        [Description("Record ID. Omit to list categories.")] long? id = null,
        [Description("children for groups or categories. dogma for types. description for types, market groups and dogma definitions.")] string? detail = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var page = new ReferencePage(new { tool = "eve_item_catalog", kind, id, detail }, limit, cursor, ct);
            if (id is null && kind == ItemKind.Category && detail is null)
                return page.Rows(await universe.GetCategoriesAsync(ct) ?? [], defaultLimit: 50);
            if (id is not > 0)
                throw new ArgumentException("Give a positive catalogue ID.", nameof(id));
            if (detail is not null && (kind, detail) is not
                ((ItemKind.Type, "dogma" or "description") or (ItemKind.Category or ItemKind.Group, "children")
                or (ItemKind.MarketGroup, "children" or "description") or (ItemKind.DogmaAttribute or ItemKind.DogmaEffect, "description")))
                throw new ArgumentException("detail is unavailable for this kind.", nameof(detail));

            var key = id.Value;
            switch (kind)
            {
                case ItemKind.Type:
                    var item = await universe.GetTypeAsync(key, detail == "dogma", ct);
                    if (item is null) return null;
                    if (detail == "dogma")
                    {
                        var rows = (item.DogmaAttributes ?? []).OrderBy(a => a.AttributeId).Cast<object>()
                            .Concat((item.DogmaEffects ?? []).OrderBy(e => e.EffectId)).ToArray();
                        return page.Rows(rows, new { type_id = key, name = item.Name,
                            attribute_count = item.DogmaAttributes?.Count ?? 0, effect_count = item.DogmaEffects?.Count ?? 0 });
                    }
                    return detail == "description"
                        ? page.Text(item.Description, new { type_id = key, name = item.Name })
                        : page.Record(item, exclude: ["description", "dogma_attributes", "dogma_effects"]);
                case ItemKind.Group:
                    var group = await universe.GetGroupAsync(key, detail == "children", ct);
                    if (group is null) return null;
                    return detail == "children"
                        ? page.Rows(group.Types, new { group_id = key, name = group.Name, category_id = group.CategoryId }, defaultLimit: 50)
                        : page.Record(group, exclude: ["types"]);
                case ItemKind.Category:
                    var category = await universe.GetCategoryAsync(key, ct);
                    if (category is null) return null;
                    return detail == "children"
                        ? page.Rows(category.Groups, new { category_id = key, name = category.Name }, defaultLimit: 50)
                        : page.Record(category, exclude: ["groups"]);
                case ItemKind.MarketGroup:
                    var marketGroup = await market.GetMarketGroupAsync(key, ct);
                    if (marketGroup is null) return null;
                    var summary = new { market_group_id = key, name = marketGroup.Name, parent_group_id = marketGroup.ParentGroupId,
                        type_count = marketGroup.Types.Count };
                    return detail switch
                    {
                        "children" => page.Rows(marketGroup.Types.Order().ToArray(), summary, defaultLimit: 50),
                        "description" => page.Text(marketGroup.Description, summary),
                        _ => page.Record(summary)
                    };
                case ItemKind.DogmaAttribute:
                    var attribute = await infrastructure.GetDogmaAttributeAsync(key, ct);
                    return detail == "description" && attribute is not null
                        ? page.Text(attribute.Description, new { attribute_id = key, name = attribute.Name })
                        : page.Record(attribute, exclude: ["description"]);
                case ItemKind.DogmaEffect:
                    var effect = await infrastructure.GetDogmaEffectAsync(key, ct);
                    return detail == "description" && effect is not null
                        ? page.Text(effect.Description, new { effect_id = key, name = effect.Name })
                        : page.Record(effect, exclude: ["description"]);
                default:
                    throw new ArgumentException("Choose a catalogue kind from the schema.", nameof(kind));
            }
        }, "Catalogue record not found.", cancellationToken: ct);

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
