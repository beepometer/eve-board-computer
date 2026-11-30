using EveBoardComputer.Computer;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

internal static class McpAssistant
{
    internal static string Actor(McpServer? server) => AssistantActivity.Actor(server?.ClientInfo?.Name);

    internal static McpMessageHandler TrackUse(McpMessageHandler next)
        => (context, ct) =>
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: not "initialize" })
                context.Services?.GetService<AssistantActivity>()?.Used(Actor(context.Server));
            return next(context, ct);
        };
}
