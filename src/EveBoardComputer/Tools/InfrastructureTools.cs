using System.ComponentModel;
using System.Text.Json.Serialization;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools for industry, sovereignty, and loyalty stores.
/// The galaxy-wide feeds (industry indices ≈ 2 MB, sov map ≈ 400 KB, sov
/// structures ≈ 640 KB) are filtered server-side; they never go out whole.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class InfrastructureTools
{
    [JsonConverter(typeof(JsonStringEnumConverter<IndustrySitesView>))]
    public enum IndustrySitesView
    {
        [JsonStringEnumMemberName("facilities")] Facilities,
        [JsonStringEnumMemberName("indices")] Indices
    }

    [McpServerTool(Name = "eve_industry_sites"), Description("List public industry facilities or per-activity job cost indices.")]
    public static Task<string> IndustrySites(
        InfrastructureService svc,
        [Description("Public facilities or system cost indices.")] IndustrySitesView view,
        [Description("Facilities only. Region ID.")] long? regionId = null,
        [Description("Comma-separated system IDs (max 100). Required for indices.")] string? systemIds = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 100).Order().ToArray();
            if (ids.Any(id => id <= 0))
                throw new ArgumentException("Give positive system IDs.", nameof(systemIds));
            if (view == IndustrySitesView.Indices && (ids.Length == 0 || regionId is not null))
                throw new ArgumentException("Indices require systemIds. regionId is for facilities.");
            if (view == IndustrySitesView.Facilities && (regionId is <= 0 || regionId is null && ids.Length == 0))
                throw new ArgumentException("Give a positive regionId and/or systemIds.");

            var page = new ReferencePage(new { tool = "eve_industry_sites", view, regionId, ids }, limit, cursor, ct);
            var wanted = ids.ToHashSet();
            if (view == IndustrySitesView.Indices)
            {
                var systems = await svc.GetIndustrySystemsAsync(ct);
                var indices = (systems ?? []).Where(s => wanted.Contains(s.SolarSystemId)).OrderBy(s => s.SolarSystemId).ToArray();
                return page.Rows(indices, new
                {
                    available = systems is not null,
                    systems_requested = ids.Length,
                    missing_system_ids = systems is null ? null : ids.Except(indices.Select(s => s.SolarSystemId)).ToArray()
                }, totalKnown: systems is not null);
            }

            var facilities = await svc.GetIndustryFacilitiesAsync(ct);
            var rows = (facilities ?? []).Where(f => (regionId is null || f.RegionId == regionId)
                    && (wanted.Count == 0 || wanted.Contains(f.SolarSystemId)))
                .OrderBy(f => f.FacilityId).ToArray();
            return page.Rows(rows, new { available = facilities is not null, region_id = regionId, systems_requested = ids.Length },
                totalKnown: facilities is not null);
        }, cancellationToken: ct);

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

    [McpServerTool(Name = "eve_get_loyalty_store_offers"), Description("Get loyalty store offers for a specific corporation, including required LP, ISK, and items.")]
    public static Task<string> GetLoyaltyStoreOffers(
        InfrastructureService svc,
        [Description("The corporation ID")] long corporationId,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(() => svc.GetLoyaltyStoreOffersAsync(corporationId, ct));
}
