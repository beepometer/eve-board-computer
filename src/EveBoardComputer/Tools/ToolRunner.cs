using System.Text.Json;
using EveBoardComputer.Esi;
using ModelContextProtocol.Protocol;

namespace EveBoardComputer.Tools;

/// <summary>
/// Shared execution wrapper for MCP tools: serializes results, maps a null
/// result (404) to a structured lookup miss, and converts errors into readable
/// tool output in one place: the pilot's own mistakes and missing logins
/// (<see cref="ToolUserException"/>), ESI and third-party failures, local files.
/// This keeps an ESI outage from being reported to the model as "resource does
/// not exist". Over MCP a failed run is also flagged with <c>isError</c>
/// (<see cref="ToolErrorFilter"/>); the text stays the same for internal callers.
/// </summary>
internal static class ToolRunner
{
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

    /// <summary>The outermost <see cref="RunAsync{T}"/> reports a tool call's failure into this flag.</summary>
    private sealed class ErrorFlag
    {
        public bool Failed;
    }

    private static readonly AsyncLocal<ErrorFlag?> CurrentCall = new();

    /// <summary>Run one MCP tool call and flag its result as an error when the tool's run failed.</summary>
    internal static async ValueTask<CallToolResult> TrackErrorsAsync(Func<ValueTask<CallToolResult>> call)
    {
        var (result, failed) = await WithErrorTrackingAsync(call);
        if (failed)
            result.IsError = true;
        return result;
    }

    internal static async ValueTask<(T Result, bool Failed)> WithErrorTrackingAsync<T>(Func<ValueTask<T>> call)
    {
        var flag = new ErrorFlag();
        CurrentCall.Value = flag;
        var result = await call();
        return (result, flag.Failed);
    }

    public static async Task<string> RunAsync<T>(Func<Task<T?>> action, string? notFoundMessage = null,
        Func<Exception, object?>? errorPayload = null, CancellationToken cancellationToken = default)
    {
        // Only the outermost run of a call reports: a tool that calls another tool and handles its error has not failed
        var flag = CurrentCall.Value;
        CurrentCall.Value = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await action();
            cancellationToken.ThrowIfCancellationRequested();
            if (result is null && notFoundMessage is not null)
            {
                var miss = ToolOutput.Serialize(new { status = "not_found", message = notFoundMessage });
                return ToolOutput.ByteCount(miss) <= ToolOutput.ByteBudget ? miss : """{"status":"not_found"}""";
            }

            var json = ToolOutput.Serialize(result);
            // Direct callers can consume the full result. The budget is for the MCP payload.
            if (flag is null || ToolOutput.ByteCount(json) <= ToolOutput.ByteBudget)
                return json;
            flag.Failed = true;
            return ToolOutput.OversizedMessage;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && Describe(ex) is { } message)
        {
            if (flag is not null)
                flag.Failed = true;
            if (errorPayload?.Invoke(ex) is { } payload)
            {
                var json = ToolOutput.Serialize(payload);
                if (ToolOutput.ByteCount(json) <= ToolOutput.ByteBudget)
                    return json;
            }
            return ToolOutput.BoundError(message);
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
        TimeoutException => ex.Message,
        JsonException => $"A web service sent something unreadable: {ex.Message}",
        Auth.SsoException => $"EVE login problem: {ex.Message}",
        InvalidOperationException when ex.Source == typeof(ToolRunner).Assembly.GetName().Name => $"Cannot do that right now: {ex.Message}",
        IOException or InvalidDataException or UnauthorizedAccessException => $"Could not read local file: {ex.Message}",
        _ => null
    };
}
