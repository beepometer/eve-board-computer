using System.ComponentModel;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools for resolving EVE Online names ↔ IDs.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class SearchTools
{
    /// <summary>ESI caps /universe/ids/ at 500 names per request.</summary>
    private const int MaxNames = 500;

    /// <summary>ESI caps /universe/names/ at 1000 IDs per request.</summary>
    private const int MaxIds = 1000;

    [McpServerTool(Name = "eve_resolve_names_to_ids"), Description("Resolve EVE Online names to their IDs. Provide one or more names (characters, corporations, alliances, types, systems, regions, etc.) and get back the matching IDs grouped by category. Only exact matches are returned.")]
    public static Task<string> ResolveNamesToIds(
        SearchService svc,
        [Description("Comma-separated names to resolve (e.g., 'Jita,Tritanium,CCP Games')")] string names,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(() =>
        {
            var nameList = names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (nameList.Count > MaxNames)
                throw new ArgumentException($"Too many names ({nameList.Count}). ESI accepts at most {MaxNames} per request.", nameof(names));
            if (nameList.Count == 0)
                throw new ArgumentException("Give at least one name.", nameof(names));
            return svc.ResolveNamesToIdsAsync(nameList, ct);
        }, "No matches found.");

    [McpServerTool(Name = "eve_resolve_ids_to_names"), Description("Resolve EVE Online IDs to their names and categories. Give one or more IDs and get back the name and category (character, corporation, alliance, type, system, etc.).")]
    public static Task<string> ResolveIdsToNames(
        SearchService svc,
        [Description("Comma-separated IDs to resolve (e.g., '30000142,34,98000001')")] string ids,
        CancellationToken ct = default)
        => ToolRunner.RunAsync(() => svc.ResolveIdsToNamesAsync(ParseIdBatch(ids, nameof(ids), MaxIds, "ID value", "IDs"), ct));

    internal static List<long> ParseIdBatch(string csv, string parameter, int max, string singular, string plural)
    {
        var parts = csv.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length > max)
            throw new ArgumentException($"Too many {plural} ({parts.Length}). ESI accepts at most {max} per request.", parameter);
        var ids = new List<long>(parts.Length);
        foreach (var part in parts)
        {
            if (!long.TryParse(part, out var id) || id <= 0)
                throw new ArgumentException($"Invalid {singular}: '{part}'. Give positive numeric IDs.", parameter);
            ids.Add(id);
        }
        return ids;
    }
}
