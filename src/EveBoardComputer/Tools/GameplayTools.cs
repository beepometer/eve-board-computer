using System.ComponentModel;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools for server status, killmails, wars, incursions, and insurance.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class GameplayTools
{
    [McpServerTool(Name = "eve_get_server_status"), Description("Get EVE Online server status including player count, server version, and start time.")]
    public static Task<string> GetServerStatus(GameplayService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetStatusAsync(ct), "Could not retrieve server status.");

    [McpServerTool(Name = "eve_get_killmail"), Description("Get details of a specific killmail by its ID and hash. Returns victim info, attackers, dropped/destroyed items, and solar system.")]
    public static Task<string> GetKillmail(
        GameplayService svc,
        [Description("The killmail ID")] long killmailId,
        [Description("The killmail hash (40-character hex, provided by zkillboard or other APIs)")] string killmailHash,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(() => svc.GetKillmailAsync(killmailId, killmailHash, ct), "Killmail not found.");

    [McpServerTool(Name = "eve_war"), Description("List recent wars or look up a war, allies or killmail references.")]
    public static Task<string> War(
        GameplayService svc,
        [Description("War ID. Omit for recent IDs.")] long? warId = null,
        [Description("allies or killmails. Requires warId.")] string? detail = null,
        [Description("List only IDs below this value.")] long? maxWarId = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            const int warWindowSize = 2000;
            if (warId is <= 0)
                throw new ArgumentException("Give a positive war ID.", nameof(warId));
            if (maxWarId is <= 0 || maxWarId is not null && warId is not null)
                throw new ArgumentException("maxWarId must be positive and applies only to the war list.", nameof(maxWarId));
            if (detail is not null && (warId is null || detail is not ("allies" or "killmails")))
                throw new ArgumentException("Use allies or killmails with a war ID.", nameof(detail));

            var page = new ReferencePage(new { tool = "eve_war", warId, detail, maxWarId }, limit, cursor, ct,
                upstream: detail == "killmails");
            if (warId is not long id)
            {
                var list = await svc.GetWarsAsync(maxWarId, ct);
                if (list is null)
                    throw new HttpRequestException("ESI war list returned no response.");
                var ids = list.OrderDescending().ToArray();
                return page.Rows(ids, new { window_count = ids.Length,
                    next_max_war_id = ids.Length >= warWindowSize ? ids[^1] : (long?)null },
                    defaultLimit: 50, totalKnown: false);
            }

            if (detail == "killmails")
            {
                int upstreamPage = page.UpstreamPage;
                var source = await svc.GetWarKillmailsPageAsync(id, upstreamPage, ct);
                if (source.Data is null) return null;
                return page.Rows(source.Data.OrderByDescending(row => row.KillmailId)
                    .ThenBy(row => row.KillmailHash, StringComparer.Ordinal).ToArray(), new
                    {
                        war_id = id, upstream_page = upstreamPage, total_pages = source.TotalPages,
                        upstream_count = source.Data.Count, observed_at = source.ObservedAt
                    },
                    totalKnown: source.TotalPages == 1, moreUpstream: upstreamPage < source.TotalPages);
            }

            var war = await svc.GetWarAsync(id, ct);
            if (war is null) return null;
            var summary = new
            {
                id = war.Id, declared = war.Declared, started = war.Started, finished = war.Finished,
                retracted = war.Retracted, mutual = war.Mutual, open_for_allies = war.OpenForAllies,
                aggressor = war.Aggressor, defender = war.Defender, ally_count = war.Allies.Count
            };
            return detail == "allies"
                ? page.Rows(war.Allies.OrderBy(ally => ally.AllianceId).ThenBy(ally => ally.CorporationId).ToArray(), summary, defaultLimit: 5)
                : page.Record(summary);
        }, "War not found.", cancellationToken: ct);

    [McpServerTool(Name = "eve_get_incursions"), Description("Get all current incursions including constellation, staging system, state, and influence.")]
    public static Task<string> GetIncursions(GameplayService svc, CancellationToken ct)
        => ToolRunner.RunAsync(() => svc.GetIncursionsAsync(ct));

    [McpServerTool(Name = "eve_get_insurance_prices"), Description("Insurance cost and payout per level (Basic → Platinum) for the given ship types.")]
    public static Task<string> GetInsurancePrices(
        GameplayService svc,
        [Description("Comma-separated ship type IDs, max 50")] string typeIds,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(async () =>
        {
            var ids = ToolRunner.ParseIds(typeIds, nameof(typeIds), 50);
            if (ids.Count == 0)
                throw new ArgumentException("typeIds is required (the full list is ~200 KB).", nameof(typeIds));
            var wanted = ids.ToHashSet();
            return (await svc.GetInsurancePricesAsync(ct) ?? []).Where(p => wanted.Contains(p.TypeId)).Select(p => new
            {
                type_id = p.TypeId,
                levels = p.Levels.Select(l => new { cost = Format.IskAmount(l.Cost), name = l.Name, payout = Format.IskAmount(l.Payout) })
            }).ToList();
        });
}
