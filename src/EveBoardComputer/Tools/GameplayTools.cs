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

    [McpServerTool(Name = "eve_get_killmail"), Description("Read a public killmail by ID and hash, with attackers and cargo on request.")]
    public static Task<string> GetKillmail(
        GameplayService svc,
        [Description("Killmail ID.")] long killmailId,
        [Description("40-character hexadecimal killmail hash.")] string killmailHash,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var page = new ReferencePage(new { tool = "eve_get_killmail", killmailId, killmailHash, detail }, limit, cursor, ct);
            var mail = await svc.GetKillmailAsync(killmailId, killmailHash, ct);
            if (mail is null)
                return null;
            return ToolProjection.Read(mail, page, detail, defaultLimit: 10);
        }, "Killmail not found.", cancellationToken: ct);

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

    [McpServerTool(Name = "eve_get_incursions"), Description("List active incursions with staging and affected systems, influence, state and boss status.")]
    public static Task<string> GetIncursions(
        GameplayService svc, CancellationToken ct,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var page = new ReferencePage(new { tool = "eve_get_incursions" }, limit, cursor, ct);
            var incursions = await svc.GetIncursionsAsync(ct);
            if (incursions is null)
                throw new HttpRequestException("ESI incursions returned no response.");
            return page.Rows(incursions.OrderBy(row => row.ConstellationId).ThenBy(row => row.FactionId).ToArray(),
                defaultLimit: 5, field: "incursions");
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_get_insurance_prices"), Description("List insurance costs and payouts by level for ship type IDs.")]
    public static Task<string> GetInsurancePrices(
        GameplayService svc,
        [Description("Comma-separated ship type IDs, max 50")] string typeIds,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = ToolRunner.ParseIds(typeIds, nameof(typeIds), 50);
            if (ids.Count == 0)
                throw new ArgumentException("typeIds is required (the full list is ~200 KB).", nameof(typeIds));
            var page = new ReferencePage(new { tool = "eve_get_insurance_prices", ids }, limit, cursor, ct);
            var wanted = ids.ToHashSet();
            var prices = await svc.GetInsurancePricesAsync(ct);
            if (prices is null)
                throw new HttpRequestException("ESI insurance prices returned no response.");
            var rows = prices.Where(p => wanted.Contains(p.TypeId)).OrderBy(p => p.TypeId).Select(p => new
            {
                type_id = p.TypeId,
                levels = p.Levels.Select(l => new { cost = Format.IskAmount(l.Cost), name = l.Name, payout = Format.IskAmount(l.Payout) })
            }).ToArray();
            return page.Rows(rows, new { requested = ids.Count }, defaultLimit: 10, field: "prices");
        }, cancellationToken: ct);
}
