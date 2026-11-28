using System.ComponentModel;
using eve_mcp_server.Services;
using ModelContextProtocol.Server;

namespace eve_mcp_server.Tools;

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
                highsec = hops.Count(h => h.band == "high"),
                lowsec = hops.Count(h => h.band == "low"),
                nullsec = hops.Count(h => h.band == "null"),
                route = hops
            };
        }, "Could not calculate route (no path, or a system ID is wrong).");

    [McpServerTool(Name = "eve_get_industry_facilities"), Description("Get public industry facilities that can be used for manufacturing, research, etc.")]
    public static Task<string> GetIndustryFacilities(InfrastructureService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetIndustryFacilitiesAsync(ct));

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

    [McpServerTool(Name = "eve_get_sovereignty_map"), Description("Who holds sovereignty: filter by solar systems and/or an alliance. With allianceId only, returns that alliance's system count and IDs.")]
    public static Task<string> GetSovereigntyMap(
        InfrastructureService svc,
        [Description("Optional: comma-separated solar system IDs, max 200")] string? systemIds = null,
        [Description("Optional: alliance ID, to list the systems it holds")] long? allianceId = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 200);
            if (ids.Count == 0 && allianceId is null)
                throw new ArgumentException("Give systemIds and/or allianceId (the full map is ~400 KB).");
            var wanted = ids.ToHashSet();
            var rows = (await svc.GetSovereigntyMapAsync(ct) ?? [])
                .Where(s => (wanted.Count == 0 || wanted.Contains(s.SystemId))
                            && (allianceId is null || s.AllianceId == allianceId))
                .ToList();
            if (ids.Count == 0)
                return new { alliance_id = allianceId, systems_held = rows.Count, system_ids = rows.Select(r => r.SystemId).ToList() };
            return rows;
        });

    [McpServerTool(Name = "eve_get_sovereignty_structures"), Description("Sovereignty structures (TCUs, IHubs) with vulnerability (ADM) levels, filtered by alliance and/or solar systems.")]
    public static Task<string> GetSovereigntyStructures(
        InfrastructureService svc,
        [Description("Optional: comma-separated solar system IDs, max 200")] string? systemIds = null,
        [Description("Optional: alliance ID")] long? allianceId = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 200);
            if (ids.Count == 0 && allianceId is null)
                throw new ArgumentException("Give systemIds and/or allianceId (the full list is ~640 KB).");
            var wanted = ids.ToHashSet();
            return (await svc.GetSovereigntyStructuresAsync(ct) ?? [])
                .Where(s => (wanted.Count == 0 || wanted.Contains(s.SolarSystemId))
                            && (allianceId is null || s.AllianceId == allianceId))
                .Take(500)
                .ToList();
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
