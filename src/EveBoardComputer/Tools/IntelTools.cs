using System.ComponentModel;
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

    [McpServerTool(Name = "eve_intel_pilots"), Description("Threat assessment of pilots: paste the Local member list (select all in Local, Ctrl+C) or a list of names. For each pilot: corp/alliance, your standing toward them, zKillboard 7-day kills, danger and gang ratios, solo kills, ships they fly recently, time zone — with a threat rating, plus a summary by alliance. Max 40 pilots get zKill detail; the first 15 also get EVE-KILL's behaviour profile (cyno deaths, bait, awoxing, FC, capital pilot).")]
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
        [Description("Optional: your character (for contacts/standings)")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            // The red list lives in the board computer's settings; without a running engine, check without it
            List<string> red;
            try { red = (await computer.ConfigAsync(ct)).RedList; }
            catch (InvalidOperationException) { red = []; }
            var a = await new PilotIntelService(search, chars, me, zkill, sdeService, esi, httpFactory).AssessAsync(pilots, character, red, ct);
            return new
            {
                pilots = a.Pilots,
                not_found = a.NotFound,
                friendly = a.Friendly,
                hostile_by_standing = a.HostileByStanding,
                dangerous = a.Dangerous,
                by_alliance = a.ByAlliance.Select(g => new { group = g.Group, pilots = g.Pilots, kills_7d = g.Kills7d }).ToList(),
                pilots_detail = a.Detail.Select(r => new
                {
                    name = r.Name,
                    threat = r.Threat,
                    score = r.Score,
                    flags = r.Flags.Count > 0 ? r.Flags : null,
                    age_days = r.AgeDays,
                    corps_last_90d = r.CorpsLast90d,
                    corp = r.Corporation,
                    alliance = r.Alliance,
                    your_standing = r.Standing != 0 ? r.Standing : (double?)null,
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
                }).ToList(),
                zkill_checked = a.ZkillChecked,
                note = "score 1-10 combines zKill activity (7-day kills, danger ratio), your red list and standings, flashy security, cyno/cloaky/tackle ships, character age and corp hopping. Friendly = your corp/alliance or positive standing."
            };
        });

    [McpServerTool(Name = "eve_redlist"), ToolSafety(ToolSafety.LocalChange), Description("Your own KOS/red list used by eve_intel_pilots (and shown as RED LIST): add or remove pilot, corporation or alliance names, or list them.")]
    public static Task<string> RedList(
        Computer.IBoardComputerView computer,
        [Description("'list' (default), 'add' or 'remove'")] string action = "list",
        [Description("add/remove: comma-separated names")] string? names = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var list = new System.Text.Json.Nodes.JsonArray((names ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(n => (System.Text.Json.Nodes.JsonNode)n).ToArray());
            var settings = action.Trim().ToLowerInvariant() switch
            {
                // Applied inside the engine in one step, so a change made meanwhile in the tray is kept
                "add" => await computer.ConfigureAsync(new System.Text.Json.Nodes.JsonObject { ["_redlistAdd"] = list }, ct),
                "remove" => await computer.ConfigureAsync(new System.Text.Json.Nodes.JsonObject { ["_redlistRemove"] = list }, ct),
                "list" => await computer.ConfigAsync(ct),
                _ => throw new ArgumentException("action must be list, add or remove.", nameof(action))
            };
            return new { red_list = settings.RedList };
        });

    // ---- d-scan ----

    [McpServerTool(Name = "eve_dscan"), Description("Analyze a d-scan result (select all in the Directional Scanner window, Ctrl+C, paste): counts by ship class, threats (bubbles, tackle, cloaky recons, bombers, capitals, probes, logistics), ships on grid (< 1 AU) vs far, structures and deployables, and an overall read.")]
    public static Task<string> DScan(
        SdeService sdeService,
        [Description("D-scan copy-paste")] string scan,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var r = DScanAnalyzer.Analyze(scan, await sdeService.GetAsync(ct));
            return new
            {
                read = r.Read,
                ships = r.Ships,
                ships_on_grid = r.ShipsOnGrid,
                threats = r.Threats.Select(t => new { threat = t.Threat, count = t.Count, types = t.Types }).ToList(),
                by_class = r.ByClass.Select(g => new { @class = g.Class, count = g.Count, types = g.Types }).ToList(),
                pilot_named_ships = r.PilotNamedShips,
                structures = r.Structures,
                nearest_ship_au = r.NearestShipAu,
                unknown_types = r.UnknownTypes
            };
        });
}
