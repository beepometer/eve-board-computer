using System.ComponentModel;
using System.Text.Json;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Pilot and scan intelligence: threat assessment of a pasted Local member
/// list (affiliation + zKillboard history + your contacts), and d-scan
/// analysis (ship classes, threats, tackle, capitals, probes, bubbles).
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class IntelTools
{
    // ---- pilot threat assessment ----

    [McpServerTool(Name = "eve_intel_pilots"), Description("Assess a Local roster using affiliations, standings, the red list and kill evidence.")]
    public static Task<string> Pilots(
        SearchService search,
        CharacterService chars,
        CharacterDataService me,
        ZkillClient zkill,
        SdeService sdeService,
        Esi.EsiClient esi,
        Computer.IBoardComputerView computer,
        IHttpClientFactory httpFactory,
        [Description("Pilot names, one per line (Local copy-paste) or comma-separated")] string pilots,
        [Description("Pilot for contacts and standings.")] string? character = null,
        CancellationToken ct = default,
        [Description("pilots for full evidence or alliances for group totals.")] string? detail = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (detail is not (null or "pilots" or "alliances"))
                throw new ArgumentException("detail must be pilots or alliances.", nameof(detail));
            Auth.StoredCharacter? pilot;
            try { pilot = me.ResolveCharacter(character); }
            catch (NotLoggedInException) { pilot = null; }
            var page = new ReferencePage(new { tool = "eve_intel_pilots", pilots, character, detail,
                pilot_id = pilot?.CharacterId, grant = pilot?.GrantId }, limit, cursor, ct);

            List<string>? red;
            try { red = (await computer.ConfigAsync(ct)).RedList; }
            catch (InvalidOperationException) { red = null; }
            var a = await new PilotIntelService(search, chars, me, zkill, sdeService, esi, httpFactory)
                .AssessAsync(pilots, pilot?.CharacterId.ToString() ?? character, red ?? [], ct);
            var summary = new
            {
                pilot_id = pilot?.CharacterId,
                pilots = a.Pilots,
                not_found = a.NotFound,
                friendly = a.Friendly,
                hostile_by_standing = a.HostileByStanding,
                standings_unavailable = a.Ranked.Count(r => r.Standing is null),
                dangerous = a.Dangerous,
                observed_at = DateTime.UtcNow,
                roster_limit = 500,
                zkill_checked = a.ZkillChecked,
                zkill_check_limit = 40,
                red_list_available = red is not null,
                alliance_limit = 10
            };
            if (detail == "alliances")
                return page.Rows(a.ByAlliance.OrderByDescending(g => g.Pilots).ThenBy(g => g.Group, StringComparer.Ordinal)
                    .Select(g => new { group = g.Group, pilots = g.Pilots, kills_7d = g.Kills7d }).ToArray(), summary);

            var ranked = a.Ranked.OrderByDescending(r => r.Score).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Id);
            if (detail is null)
                return page.Rows(ranked.Select(r => new
                {
                    pilot_id = r.Id, name = r.Name, threat = r.Threat, score = r.Score,
                    alliance = r.Alliance, kills_7d = r.Kills7d
                }).ToArray(), summary, defaultLimit: 10);

            // Preserve an explicit null standing in the compact tool output.
            object unknownStanding = JsonSerializer.SerializeToElement<double?>(null);
            return page.Rows(ranked.Select(r => new
            {
                pilot_id = r.Id,
                name = r.Name,
                threat = r.Threat,
                score = r.Score,
                flags = r.Flags.Count > 0 ? r.Flags : null,
                age_days = r.AgeDays,
                corps_last_90d = r.CorpsLast90d,
                corp = r.Corporation,
                alliance = r.Alliance,
                your_standing = (object?)r.Standing ?? unknownStanding,
                friendly = r.Friendly ? true : (bool?)null,
                kills_7d = r.Kills7d,
                danger_ratio = r.Danger,
                gang_ratio = r.Gang,
                solo_kills = r.SoloKills,
                ships_lost = r.Lost,
                recent_ships = r.RecentShips,
                timezone = r.Timezone,
                security = r.SecStatus,
                zkillboard = $"https://zkillboard.com/character/{r.Id}/"
            }).ToArray(), summary, defaultLimit: 5);
        });

    [McpServerTool(Name = "eve_redlist"), ToolSafety(ToolSafety.LocalChange, Destructive = true, OpenWorld = false),
        Description("List, add or remove entries in the local red list.")]
    public static Task<string> RedList(
        Computer.IBoardComputerView computer,
        [Description("list | add | remove")] string action = "list",
        [Description("Add/remove: comma-separated names.")] string? names = null,
        CancellationToken ct = default, McpServer? server = null,
        [Description("List only. Rows per page (max 100).")] int? limit = null,
        [Description("List only. next_cursor from the same request.")] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var op = action.Trim().ToLowerInvariant();
            if (op == "list")
            {
                if (names is not null)
                    throw new ArgumentException("names applies to add and remove.", nameof(names));
                var page = new ReferencePage(new { tool = "eve_redlist" }, limit, cursor, ct);
                var current = await computer.ConfigAsync(ct);
                return page.Rows(current.RedList.Order(StringComparer.OrdinalIgnoreCase).ToArray(), field: "red_list", untrusted: true);
            }
            if (op is not ("add" or "remove"))
                throw new ArgumentException("Use list, add or remove.", nameof(action));
            if (limit is not null || cursor is not null)
                throw new ArgumentException("limit and cursor apply only to list.");

            var targets = (names ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (targets.Length == 0)
                throw new ArgumentException("Give at least one name.", nameof(names));
            var list = new System.Text.Json.Nodes.JsonArray(targets.Select(name => (System.Text.Json.Nodes.JsonNode)name).ToArray());
            // Apply inside the engine so a concurrent tray edit is preserved.
            var key = op == "add" ? "_redlistAdd" : "_redlistRemove";
            var settings = await computer.ConfigureAsync(new System.Text.Json.Nodes.JsonObject { [key] = list }, ct, McpAssistant.Actor(server));
            return new { action = op, requested = targets.Length, total = settings.RedList.Count };
        }, cancellationToken: ct);

    // ---- d-scan ----

    [McpServerTool(Name = "eve_dscan"), ToolSafety(ToolSafety.ReadOnly, OpenWorld = false),
        Description("Analyze pasted d-scan results. Nearby ships are estimated from distances under 1,000,000 km.")]
    public static Task<string> DScan(
        SdeService sdeService,
        [Description("D-scan copy-paste.")] string scan,
        CancellationToken ct = default,
        [Description("JSON Pointer from detail_fields.")] string? detail = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var r = DScanAnalyzer.Analyze(scan, await sdeService.GetAsync(ct));
            var page = new ReferencePage(new { tool = "eve_dscan", scan, detail }, limit, cursor, ct);
            var result = new
            {
                read = r.Read,
                ships = r.Ships,
                nearby_ships = r.NearbyShips,
                threats = r.Threats.Select(t => new { threat = t.Threat, count = t.Count, types = t.Types }).ToList(),
                by_class = r.ByClass.Select(g => new { @class = g.Class, count = g.Count, types = g.Types }).ToList(),
                pilot_named_ships = r.PilotNamedShips,
                structures = r.Structures,
                nearest_ship_au = r.NearestShipAu,
                unknown_types = r.UnknownTypes
            };
            if (detail is null && ToolOutput.ByteCount(ToolOutput.Serialize(result)) <= ToolOutput.ByteBudget)
                return page.Record(result, untrusted: true);
            return ToolProjection.Read(result, page, detail, untrusted: true);
        });
}
