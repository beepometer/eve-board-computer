using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Esi;
using ModelContextProtocol.Protocol;

namespace EveBoardComputer.Tools;

/// <summary>
/// Shared execution wrapper for MCP tools: serializes results, maps a null
/// result (404) to a "not found" message, and converts errors into readable
/// tool output in one place: the pilot's own mistakes and missing logins
/// (<see cref="ToolUserException"/>), ESI and third-party failures, local files.
/// This keeps an ESI outage from being reported to the model as "resource does
/// not exist". Over MCP a failed run is also flagged with <c>isError</c>
/// (<see cref="ToolErrorFilter"/>); the text stays the same for internal callers.
/// </summary>
internal static class ToolRunner
{
    // Compact output: every byte returned here lands in the model's context window
    internal static readonly JsonSerializerOptions OutputOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Parse a comma-separated list of numeric IDs (deduplicated, order kept).</summary>
    public static List<long> ParseIds(string? csv, string paramName, int max = 1000)
    {
        var ids = new List<long>();
        if (string.IsNullOrWhiteSpace(csv))
            return ids;
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(part, out var id))
                throw new ArgumentException($"'{part}' is not a numeric ID.", paramName);
            if (!ids.Contains(id))
                ids.Add(id);
        }
        if (ids.Count > max)
            throw new ArgumentException($"At most {max} IDs are accepted, got {ids.Count}.", paramName);
        return ids;
    }

    /// <summary>Set by the MCP filter for one tool call; the outermost <see cref="RunAsync{T}"/> reports a failure into it.</summary>
    private sealed class ErrorFlag
    {
        public bool Failed;
    }

    private static readonly AsyncLocal<ErrorFlag?> CurrentCall = new();

    /// <summary>Run one MCP tool call and flag its result as an error when the tool's run failed.</summary>
    internal static async ValueTask<CallToolResult> TrackErrorsAsync(Func<ValueTask<CallToolResult>> call)
    {
        var flag = new ErrorFlag();
        CurrentCall.Value = flag;
        var result = await call();
        if (flag.Failed)
            result.IsError = true;
        return result;
    }

    public static async Task<string> RunAsync<T>(Func<Task<T?>> action, string? notFoundMessage = null)
    {
        // Only the outermost run of a call reports: a tool that calls another tool and handles its error has not failed
        var flag = CurrentCall.Value;
        CurrentCall.Value = null;
        try
        {
            var result = await action();
            if (result is null && notFoundMessage is not null)
                return notFoundMessage;
            return JsonSerializer.Serialize(result, OutputOptions);
        }
        catch (Exception ex) when (Describe(ex) is { } message)
        {
            if (flag is not null)
                flag.Failed = true;
            return message;
        }
    }

    /// <summary>The tool output for an error the pilot should see, or null for a bug (left to the MCP server, which reports it as a failed call).</summary>
    internal static string? Describe(Exception ex) => ex switch
    {
        ToolUserException => ex.Message,
        EsiApiException => $"ESI request failed: {ex.Message}",
        ArgumentException => $"Invalid parameter: {ex.Message}",
        HttpRequestException http => $"A web service did not answer: {(http.StatusCode is { } code ? $"{(int)code} " : "")}{ex.Message}",
        TaskCanceledException => "A web service took too long to answer; try again.",
        JsonException => $"A web service sent something unreadable: {ex.Message}",
        Auth.SsoException => $"EVE login problem: {ex.Message}",
        InvalidOperationException when ex.Source == typeof(ToolRunner).Assembly.GetName().Name => $"Cannot do that right now: {ex.Message}",
        IOException or UnauthorizedAccessException => $"Could not read local file: {ex.Message}",
        _ => null
    };

    /// <summary>
    /// The JSON of another tool's output, for tools built on top of tools. Its error text (anything that
    /// is not a JSON object) is passed on unchanged as this tool's error.
    /// </summary>
    internal static JsonDocument ParseOutput(string output)
        => output.StartsWith('{') ? JsonDocument.Parse(output) : throw new ToolUserException(output);
}
