using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP call-tool filter: a tool run that ended in an error (<see cref="ToolRunner.RunAsync{T}"/> mapped
/// an exception to a message) is returned with <c>isError: true</c>, so clients can tell a failure
/// from data. The tool text itself is unchanged, so internal callers that read it keep working.
/// </summary>
public static class ToolErrorFilter
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> MarkErrors(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next)
        => async (request, ct) =>
        {
            if (request.Params is { } call && request.MatchedPrimitive is McpServerTool tool
                && tool.ProtocolTool.InputSchema.TryGetProperty("required", out var required))
            {
                var missing = required.EnumerateArray().Select(p => p.GetString()!)
                    .Where(p => call.Arguments?.ContainsKey(p) != true).ToArray();
                if (missing.Length > 0)
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = $"Missing required argument(s): {string.Join(", ", missing)}." }]
                    };
            }
            try
            {
                return await ToolRunner.TrackErrorsAsync(() => next(request, ct));
            }
            catch (JsonException)
            {
                // Argument binding happens before the tool's own validation wrapper.
                return new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = "Invalid argument type or format. Use the tool's input schema." }]
                };
            }
        };
}
