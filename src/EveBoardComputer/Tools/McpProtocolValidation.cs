using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

internal static class McpProtocolValidation
{
    internal static McpMessageHandler ValidateRequest(McpMessageHandler next) => (context, ct) =>
    {
        if (context.JsonRpcMessage is JsonRpcRequest { Context.ProtocolVersion: "2026-07-28" } request)
        {
            switch (request.Method)
            {
                case RequestMethods.ToolsCall:
                    // Check the RPC envelope before SDK binding. Tool arguments inside the object are validated by the tool pipeline.
                    if (request.Params is not JsonObject call || call["name"]?.GetValueKind() != JsonValueKind.String)
                        throw new McpProtocolException("tools/call requires a string 'name'.", McpErrorCode.InvalidParams);
                    if (call.TryGetPropertyValue("arguments", out var arguments) && arguments is not JsonObject)
                        throw new McpProtocolException("tools/call 'arguments' must be an object.", McpErrorCode.InvalidParams);
                    break;

                case RequestMethods.ToolsList:
                case RequestMethods.PromptsList:
                case RequestMethods.ResourcesList:
                case RequestMethods.ResourcesTemplatesList:
                    // These lists are returned in one page and never issue cursors.
                    if (request.Params is JsonObject list && list["cursor"] is not null)
                        throw new McpProtocolException("Invalid cursor. This list is returned in a single page.", McpErrorCode.InvalidParams);
                    break;
            }
        }
        return next(context, ct);
    };
}
