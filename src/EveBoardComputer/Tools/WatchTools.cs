using System.ComponentModel;
using EveBoardComputer.Computer;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType]
public static class WatchTools
{
    [McpServerTool(Name = "eve_watch_propose"), ToolSafety(ToolSafety.LocalChange, Idempotent = true, OpenWorld = false),
        Description("Propose a trip alert. Get trip_id from eve_computer route. Pilot arms on Route. Ends at trip end or expiry.")]
    public static Task<string> Propose(IBoardComputerView computer,
        [Description("pilot_id from eve_computer route. Confirm it is the requested pilot.")] long pilotId,
        Guid tripId,
        [Description("fresh_camp: likely camp or hostile gate report under 5 min.")] string trigger,
        [Description("Upcoming crossings to check (1–10).")] int maxJumps,
        [Description("desktop | phone (paired board) | both")] string delivery,
        [Description("UTC cutoff (max 24h, default 3h from proposal).")] DateTimeOffset? expiresAt = null,
        McpServer? server = null, CancellationToken ct = default)
        => ToolRunner.RunAsync(async () => await computer.WatchProposeAsync(new(pilotId, tripId, trigger, maxJumps, delivery, expiresAt),
            McpAssistant.Actor(server), ct));
}
