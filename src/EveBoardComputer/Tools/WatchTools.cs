using System.ComponentModel;
using EveBoardComputer.Computer;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType]
public static class WatchTools
{
    [McpServerTool(Name = "eve_watch_propose"), ToolSafety(ToolSafety.LocalChange, Idempotent = true, OpenWorld = false),
        Description("Propose an alert-only Assistant watch for the current trip. Read eve_computer route first. The pilot arms the proposal on Route. The watch ends with the trip or at the expiry, whichever comes first.")]
    public static Task<string> Propose(IBoardComputerView computer,
        [Description("pilot_id from eve_computer route; confirm it is the pilot the user asked for")] long pilotId,
        [Description("trip_id from eve_computer route")] Guid tripId,
        [Description("fresh_camp: likely gate camp or gate-specific hostile report under five minutes old")] string trigger,
        [Description("Number of upcoming gate crossings to check, 1–10")] int maxJumps,
        [Description("desktop | phone (paired board) | both")] string delivery,
        [Description("Optional UTC cutoff, within 24 hours. Defaults to three hours from proposal.")] DateTimeOffset? expiresAt = null,
        McpServer? server = null, CancellationToken ct = default)
        => ToolRunner.RunAsync(async () => await computer.WatchProposeAsync(new(pilotId, tripId, trigger, maxJumps, delivery, expiresAt),
            McpAssistant.Actor(server), ct));
}
