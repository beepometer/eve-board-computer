namespace EveBoardComputer;

/// <summary>
/// An error the pilot can act on (log in, fix a name, wait for a service). <see cref="Tools.ToolRunner"/>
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
