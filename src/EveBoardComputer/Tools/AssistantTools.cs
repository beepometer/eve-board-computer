using System.ComponentModel;
using EveBoardComputer.Computer;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType]
public static class AssistantTools
{
    [McpServerTool(Name = "eve_board_save"), ToolSafety(ToolSafety.LocalChange, Idempotent = true),
        Description("Save an evidenced fight debrief or haul plan on the board. Hauls require a quote, its evidence time and positive floorPrice and maxSpend. Identical retries return the same ID. New terms need a new dedupeKey.")]
    public static Task<string> Save(
        IBoardComputerView computer,
        [Description("fight_debrief | haul_plan")] string kind,
        [Description("Encounter ID, fight share ID, or quote_id from eve_haul_planner")] string objectRef,
        [Description("Max 320 characters.")] string conclusion,
        [Description("Evidence IDs (killmail, capture, quote).")] string[] evidenceRefs,
        [Description("UTC. For hauls use evidence_at from the quote.")] DateTimeOffset evidenceAt,
        [Description("Stable retry key for this answer and evidence")] string dedupeKey,
        [Description("EVE character ID. Omit only when using a fight share ID.")] long? pilotId = null,
        [Description("UTC expiry.")] DateTimeOffset? expiresAt = null,
        [Description("Hauls: quote's haul_route (hub keys, typeId, units).")] HaulBoardRoute? haulRoute = null,
        [Description("Minimum gross sale ISK/unit across executable destination depth.")] decimal? floorPrice = null,
        [Description("Maximum total buy cost (ISK).")] decimal? maxSpend = null,
        McpServer? server = null, CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () => new
        {
            id = await computer.BoardSaveAsync(new(kind, pilotId ?? 0, objectRef, conclusion, evidenceRefs, evidenceAt,
                dedupeKey, expiresAt, haulRoute, floorPrice, maxSpend), McpAssistant.Actor(server), ct)
        });
}
