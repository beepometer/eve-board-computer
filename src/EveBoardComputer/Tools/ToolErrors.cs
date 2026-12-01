using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Mark tool failures and enforce the tool payload budget at the MCP boundary.
/// </summary>
public static class ToolErrorFilter
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> MarkErrors(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next)
        => async (request, ct) =>
        {
            if (ValidateArguments(request) is { } error)
                return error;
            try
            {
                var result = await ToolRunner.TrackErrorsAsync(() => next(request, ct));
                ct.ThrowIfCancellationRequested();
                long bytes = result.StructuredContent is { } structured ? ToolOutput.ByteCount(structured.GetRawText()) : 0;
                bytes += result.Content.Sum(block => (long)(block is TextContentBlock text
                    ? ToolOutput.ByteCount(text.Text)
                    : JsonSerializer.SerializeToUtf8Bytes(block, McpJsonUtilities.DefaultOptions).Length));
                return bytes > ToolOutput.ByteBudget
                    ? Error(ToolOutput.OversizedMessage)
                    : result;
            }
            catch (JsonException)
            {
                // Argument binding happens before the tool's own validation wrapper.
                return Error("Invalid argument type or format. Use the tool's input schema.");
            }
        };

    internal static CallToolResult? ValidateArguments(RequestContext<CallToolRequestParams> request)
    {
        if (request.Params is not { } call || request.MatchedPrimitive is not McpServerTool tool)
            return null;
        var schema = tool.ProtocolTool.InputSchema;
        if (schema.TryGetProperty("required", out var required))
        {
            var missing = required.EnumerateArray().Select(p => p.GetString()!)
                .Where(p => call.Arguments?.ContainsKey(p) != true).ToArray();
            if (missing.Length > 0)
                return Error($"Missing required argument(s): {string.Join(", ", missing)}.");
        }
        if (call.Arguments is { Count: > 0 } arguments)
        {
            bool hasProperties = schema.TryGetProperty("properties", out var properties);
            foreach (string key in arguments.Keys)
                if (!hasProperties || !properties.TryGetProperty(key, out _))
                    return Error($"Unknown argument '{key}'. Use the tool's input schema.");
        }
        return null;
    }

    internal static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = ToolOutput.BoundError(message) }]
    };
}
