using System.ComponentModel;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class MissionTools
{
    [McpServerTool(Name = "eve_mission_plan"), Description("Plan a mission before undocking using EVE University NPC tables and your current fit. Give its name, level and faction to select a variant. Reports the waves, triggers and paper combat estimates.")]
    public static Task<string> PlanMission(
        MissionService missions,
        [Description("Mission name, e.g. 'The Blockade'")] string name,
        [Description("Optional mission level 1–5")] int? level = null,
        [Description("Optional: enemy faction for missions with several, e.g. 'Blood Raiders'")] string? faction = null,
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (level is < 1 or > 5)
                throw new ArgumentException("Mission level must be 1–5.");
            return await missions.AnalyzeAsync(name, level ?? 0, faction, character, ct);
        });
}
