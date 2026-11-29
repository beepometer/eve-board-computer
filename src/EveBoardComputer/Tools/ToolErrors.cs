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
        => (request, ct) => ToolRunner.TrackErrorsAsync(() => next(request, ct));
}
