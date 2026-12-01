using System.ComponentModel;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class MissionTools
{
    [McpServerTool(Name = "eve_mission_plan"), Description("Model wiki mission waves, triggers and damage against the current fit.")]
    public static Task<string> PlanMission(
        MissionService missions,
        [Description("Mission name, e.g. 'The Blockade'")] string name,
        [Description("Optional mission level 1–5")] int? level = null,
        [Description("Optional: enemy faction for missions with several, e.g. 'Blood Raiders'")] string? faction = null,
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (level is < 1 or > 5)
                throw new ArgumentException("Mission level must be 1–5.");
            var (plan, pilotId) = await missions.AnalyzeAsync(name, level ?? 0, faction, character, ct);
            var page = new ReferencePage(new { tool = "eve_mission_plan", name, level, faction, pilotId, detail }, limit, cursor, ct);
            return ToolProjection.Decision(plan, page, detail, pilotId is null ? "variants" : "waves",
                5, untrusted: true,
                projectRow: (row, path) => ToolProjection.Summary(row, ["/npcs", "/ewar", "/kill_order"], rowPath: path));
        }, cancellationToken: ct);
}
