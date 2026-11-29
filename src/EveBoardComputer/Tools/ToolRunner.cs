using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Esi;

namespace EveBoardComputer.Tools;

/// <summary>
/// Shared execution wrapper for MCP tools: serializes results, maps a null
/// result (404) to a "not found" message, and converts ESI/validation errors
/// into readable tool output instead of raw exceptions. This keeps an ESI
/// outage from being reported to the model as "resource does not exist".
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

    public static async Task<string> RunAsync<T>(Func<Task<T?>> action, string? notFoundMessage = null)
    {
        try
        {
            var result = await action();
            if (result is null && notFoundMessage is not null)
                return notFoundMessage;
            return JsonSerializer.Serialize(result, OutputOptions);
        }
        catch (EsiApiException ex)
        {
            return $"ESI request failed: {ex.Message}";
        }
        catch (ArgumentException ex)
        {
            return $"Invalid parameter: {ex.Message}";
        }
        catch (Tools.ZkillBusyException ex)
        {
            return $"zKillboard is busy right now ({ex.Status}); try again in a minute.";
        }
        catch (HttpRequestException ex)
        {
            return $"A web service did not answer: {(ex.StatusCode is { } code ? $"{(int)code} " : "")}{ex.Message}";
        }
        catch (TaskCanceledException)
        {
            return "A web service took too long to answer; try again.";
        }
        catch (JsonException ex)
        {
            return $"A web service sent something unreadable: {ex.Message}";
        }
        catch (EveBoardComputer.Auth.SsoException ex)
        {
            return $"EVE login problem: {ex.Message}";
        }
        catch (InvalidOperationException ex) when (ex.Source == typeof(ToolRunner).Assembly.GetName().Name)
        {
            return $"Cannot do that right now: {ex.Message}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Could not read local file: {ex.Message}";
        }
    }
}
