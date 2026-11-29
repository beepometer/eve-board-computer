using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// An error the pilot can act on (log in, fix a name, wait for a service). <see cref="ToolRunner"/>
/// returns its message as the whole tool output, marked as an MCP error. It derives from
/// <see cref="ArgumentException"/> on purpose: the many "works without a login too" fallbacks
/// (<c>catch (ArgumentException)</c>) and the callers outside the tools keep catching it.
/// </summary>
public class ToolUserException(string message, Exception? inner = null) : ArgumentException(message, inner);

/// <summary>No usable character login: SSO not configured, nobody logged in, or the wrong/ambiguous character.</summary>
public sealed class NotLoggedInException(string message) : ToolUserException(message);

/// <summary>A name that matches nothing in the static data, with the closest names when there are some.</summary>
public sealed class NotFoundException(string kind, string query, IReadOnlyList<string> suggestions)
    : ToolUserException(Text(kind, query, suggestions))
{
    public string Kind { get; } = kind;
    public string Query { get; } = query;
    public IReadOnlyList<string> Suggestions { get; } = suggestions;

    private static string Text(string kind, string query, IReadOnlyList<string> suggestions)
        => $"Unknown {kind} '{query.Trim()}'." + (suggestions.Count > 0 ? $" Did you mean: {string.Join(", ", suggestions)}?" : "");
}

/// <summary>A third-party service (zKillboard, Fuzzwork, ...) is busy or down; worth trying again later.</summary>
public class UpstreamUnavailableException(string service, string message, int? status = null, TimeSpan? retryAfter = null, Exception? inner = null)
    : ToolUserException(message, inner)
{
    public string Service { get; } = service;
    public int? Status { get; } = status;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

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
