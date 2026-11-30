using System.ComponentModel;
using EveBoardComputer.Computer;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType]
public static class AssistantTools
{
    [McpServerTool(Name = "eve_board_save"), ToolSafety(ToolSafety.LocalChange),
        Description("Save a short, evidence-backed fight debrief or haul plan on the local board. Returns its ID. Retrying the same dedupe key returns the original ID.")]
    public static Task<string> Save(
        IBoardComputerView computer,
        [Description("fight_debrief | haul_plan")] string kind,
        [Description("EVE character ID for the encounter or haul")] long pilotId,
        [Description("Encounter ID or quote_id from eve_haul_planner")] string objectRef,
        [Description("One short conclusion, up to 320 characters")] string conclusion,
        [Description("References to the evidence used, such as a killmail, capture, or quote ID")] string[] evidenceRefs,
        [Description("UTC time of the evidence")] DateTimeOffset evidenceAt,
        [Description("Stable retry key for this answer and evidence")] string dedupeKey,
        [Description("Optional UTC expiry")] DateTimeOffset? expiresAt = null,
        [Description("For a haul plan, the quote's haul_route (from/to hub keys, typeId, units)")] HaulBoardRoute? haulRoute = null,
        [Description("Minimum gross sale price per unit in ISK across the executable destination depth")] decimal? floorPrice = null,
        [Description("Maximum total acquisition cost in ISK for the quoted units")] decimal? maxSpend = null,
        McpServer? server = null, CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () => new
        {
            id = await computer.BoardSaveAsync(new(kind, pilotId, objectRef, conclusion, evidenceRefs, evidenceAt,
                dedupeKey, expiresAt, haulRoute, floorPrice, maxSpend), McpAssistant.Actor(server), ct)
        });
}
