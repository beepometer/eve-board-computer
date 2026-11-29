using System.ComponentModel;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools for routes, industry, sovereignty, dogma, and loyalty stores.
/// The galaxy-wide feeds (industry indices ≈ 2 MB, sov map ≈ 400 KB, sov
/// structures ≈ 640 KB) are filtered server-side; they never go out whole.
/// </summary>
[McpServerToolType]
public static class InfrastructureTools
{
    private const int MaxRouteLookups = 8;

    /// <summary>EVE's bands use the true value: high ≥ 0.45 (shown as 0.5), low &gt; 0.0, null ≤ 0.0.</summary>
    internal static string SecurityBand(double security)
        => security >= 0.45 ? "high" : security > 0.0 ? "low" : "null";

    [McpServerTool(Name = "eve_get_route"), Description("Plan a route between two solar systems. Returns each jump with system name and security status, plus counts of high/low/null-sec systems on the way.")]
    public static Task<string> GetRoute(
        InfrastructureService svc,
        UniverseService universe,
        [Description("Origin solar system ID")] long originId,
        [Description("Destination solar system ID")] long destinationId,
        [Description("'shortest' (default), 'secure' (prefer high-sec) or 'insecure' (prefer low/null-sec)")] string flag = "shortest",
        [Description("Optional: comma-separated solar system IDs to avoid")] string? avoid = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var avoidIds = ToolRunner.ParseIds(avoid, nameof(avoid), 100);
            var route = await svc.GetRouteAsync(originId, destinationId, flag, avoidIds, ct);
            if (route is null)
                return null;

            // System details are cached by ESI for about a day, so repeated routes are cheap
            using var gate = new SemaphoreSlim(MaxRouteLookups);
            var systems = await Task.WhenAll(route.Select(async id =>
            {
                await gate.WaitAsync(ct);
                try { return await universe.GetSystemAsync(id, ct); }
                finally { gate.Release(); }
            }));

            var hops = route.Zip(systems, (id, s) => new
            {
                system_id = id,
                name = s?.Name,
                // Displayed value, as the game shows it (0.45 → 0.5)
                security = s is null ? (double?)null : Math.Round(s.SecurityStatus, 1, MidpointRounding.AwayFromZero),
                band = s is null ? null : SecurityBand(s.SecurityStatus)
            }).ToList();

            return new
            {
                flag,
                jumps = Math.Max(0, hops.Count - 1),
                // Counts of systems on the route, origin and destination included
                highsec_systems = hops.Count(h => h.band == "high"),
                lowsec_systems = hops.Count(h => h.band == "low"),
                nullsec_systems = hops.Count(h => h.band == "null"),
                route = hops
            };
        }, "Could not calculate route (no path, or a system ID is wrong).");

    [McpServerTool(Name = "eve_get_industry_facilities"), Description("Public (NPC station) industry facilities in a region or in given solar systems.")]
    public static Task<string> GetIndustryFacilities(
        InfrastructureService svc,
        [Description("Optional: region ID")] long? regionId = null,
        [Description("Optional: comma-separated solar system IDs, max 100")] string? systemIds = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(async () =>
        {
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 100);
            if (ids.Count == 0 && regionId is null)
                throw new ArgumentException("Give regionId and/or systemIds (the full list is ~250 KB).");
            var wanted = ids.ToHashSet();
            return (await svc.GetIndustryFacilitiesAsync(ct) ?? [])
                .Where(f => (regionId is null || f.RegionId == regionId)
                            && (wanted.Count == 0 || wanted.Contains(f.SolarSystemId)))
                .Take(300)
                .ToList();
        });

    [McpServerTool(Name = "eve_get_industry_systems"), Description("Industry cost indices (job cost multiplier per activity: manufacturing, research, copying, invention, reaction) for the given solar systems.")]
    public static Task<string> GetIndustrySystems(
        InfrastructureService svc,
        [Description("Comma-separated solar system IDs, max 100")] string systemIds,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 100);
            if (ids.Count == 0)
                throw new ArgumentException("systemIds is required (the full list is ~2 MB).", nameof(systemIds));
            var wanted = ids.ToHashSet();
            return (await svc.GetIndustrySystemsAsync(ct) ?? []).Where(s => wanted.Contains(s.SolarSystemId)).ToList();
        });

    [McpServerTool(Name = "eve_get_sovereignty"), Description("Sovereignty per solar system: owning alliance/corp or NPC faction (or unclaimed), claim date, capital system, sovereignty hub with its vulnerability window, and development levels (military/industrial/strategic, defense multiplier). Filter by systems; with allianceId only, returns that alliance's holdings.")]
    public static Task<string> GetSovereignty(
        InfrastructureService svc,
        SearchService search,
        [Description("Optional: comma-separated solar system IDs, max 200")] string? systemIds = null,
        [Description("Optional: alliance ID, to list the systems it holds")] long? allianceId = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 200);
            if (ids.Count == 0 && allianceId is null)
                throw new ArgumentException("Give systemIds and/or allianceId (the full list is ~5,500 systems).");
            var wanted = ids.ToHashSet();
            var rows = (await svc.GetSovereigntySystemsAsync(ct) ?? [])
                .Where(s => (wanted.Count == 0 || wanted.Contains(s.SolarSystemId))
                            && (allianceId is null || s.Claim?.Alliance?.AllianceId == allianceId))
                .ToList();

            var names = await search.TryGetNamesAsync(rows.SelectMany(r => new long?[]
            {
                r.SolarSystemId, r.Claim?.Alliance?.AllianceId, r.Claim?.Faction?.FactionId
            }.OfType<long>()), ct);

            object Row(Models.SovereigntySystem s)
            {
                var a = s.Claim?.Alliance;
                var f = s.Claim?.Faction;
                return new
                {
                    system_id = s.SolarSystemId,
                    system = names.GetValueOrDefault(s.SolarSystemId),
                    owner = a is not null ? "alliance" : f is not null ? "faction" : "unclaimed",
                    alliance_id = a?.AllianceId,
                    alliance = a is null ? null : names.GetValueOrDefault(a.AllianceId),
                    corporation_id = a?.CorporationId,
                    faction_id = f?.FactionId,
                    faction = f is null ? null : names.GetValueOrDefault(f.FactionId),
                    claimed_since = a?.ClaimedSince,
                    capital = a?.IsCapitalSystem == true ? true : (bool?)null,
                    hub_id = a?.SovereigntyHub?.Id,
                    vulnerable_from = a?.SovereigntyHub?.VulnerabilityWindow?.Start,
                    vulnerable_until = a?.SovereigntyHub?.VulnerabilityWindow?.End,
                    development = a?.Development
                };
            }

            if (ids.Count == 0)
            {
                // Holdings overview stays compact (~40 bytes/system); details via systemIds
                return new
                {
                    alliance_id = allianceId,
                    alliance = names.GetValueOrDefault(allianceId!.Value),
                    systems_held = rows.Count,
                    capital = rows.Where(r => r.Claim?.Alliance?.IsCapitalSystem == true)
                        .Select(r => names.GetValueOrDefault(r.SolarSystemId) ?? r.SolarSystemId.ToString()).FirstOrDefault(),
                    systems = rows.Take(500).Select(r => new
                    {
                        id = r.SolarSystemId,
                        name = names.GetValueOrDefault(r.SolarSystemId)
                    }).ToList(),
                    note = "pass systemIds for hub, vulnerability window and development details"
                };
            }
            return rows.Select(Row).ToList();
        });

    [McpServerTool(Name = "eve_get_dogma_attribute"), Description("Get details about a specific dogma attribute (name, description, default value, high/low is good, etc.).")]
    public static Task<string> GetDogmaAttribute(
        InfrastructureService svc,
        [Description("The dogma attribute ID")] long attributeId,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(() => svc.GetDogmaAttributeAsync(attributeId, ct), "Dogma attribute not found.");

    [McpServerTool(Name = "eve_get_dogma_effect"), Description("Get details about a specific dogma effect.")]
    public static Task<string> GetDogmaEffect(
        InfrastructureService svc,
        [Description("The dogma effect ID")] long effectId,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(() => svc.GetDogmaEffectAsync(effectId, ct), "Dogma effect not found.");

    [McpServerTool(Name = "eve_get_loyalty_store_offers"), Description("Get loyalty store offers for a specific corporation, including required LP, ISK, and items.")]
    public static Task<string> GetLoyaltyStoreOffers(
        InfrastructureService svc,
        [Description("The corporation ID")] long corporationId,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(() => svc.GetLoyaltyStoreOffersAsync(corporationId, ct));
}
