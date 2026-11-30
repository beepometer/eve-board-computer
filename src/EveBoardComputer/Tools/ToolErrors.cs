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
