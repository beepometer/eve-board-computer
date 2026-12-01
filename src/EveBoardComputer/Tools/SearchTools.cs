using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    [JsonConverter(typeof(JsonStringEnumConverter<ResolveDirection>))]
    public enum ResolveDirection
    {
        [JsonStringEnumMemberName("names")] Names,
        [JsonStringEnumMemberName("ids")] Ids
    }

    [McpServerTool(Name = "eve_resolve"), Description("Resolve exact public names to IDs or IDs to names.")]
    public static Task<string> Resolve(
        SearchService svc,
        [Description("Lookup input type.")] ResolveDirection direction,
        [Description("Comma-separated values. Up to 500 names or 1000 IDs.")] string values,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (values is null)
                throw new ArgumentException("Give comma-separated values.", nameof(values));

            var page = new ReferencePage(new { tool = "eve_resolve", direction, values }, limit, cursor, ct);
            switch (direction)
            {
                case ResolveDirection.Names:
                    var names = values.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    if (names.Count > MaxNames)
                        throw new ArgumentException($"Too many names ({names.Count}). ESI accepts at most {MaxNames} per request.", nameof(values));
                    if (names.Count == 0)
                        throw new ArgumentException("Give at least one name.", nameof(values));

                    var lookup = await svc.ResolveNamesToIdsAsync(names, ct)
                        ?? throw new HttpRequestException("ESI name lookup returned no response.");
                    var matching = JsonSerializer.SerializeToElement(lookup, CompactJson.Options).EnumerateObject()
                        .Where(group => group.Name != "unresolved")
                        .SelectMany(group => group.Value.EnumerateArray().OrderBy(row => row.GetProperty("id").GetInt64())
                            .ThenBy(row => row.GetProperty("name").GetString(), StringComparer.Ordinal)
                            .Select(row => new ResolveRow(group.Name, row))).ToArray();
                    var unresolved = lookup.Unresolved ?? [];
                    return page.Rows(matching.Concat(unresolved.Select(n => new ResolveRow("unresolved", n))).ToArray(),
                        new { matched_count = matching.Length, unresolved_count = unresolved.Length },
                        untrusted: true, project: GroupRows);

                case ResolveDirection.Ids:
                    var rejected = new List<string>();
                    var requested = ParseIdBatch(values, nameof(values), SearchService.MaxIdsPerRequest, "ID value", "IDs", rejected)
                        .Distinct().ToArray();
                    var reverse = await svc.LookupPublicNamesAsync(requested, ct);
                    var missing = requested.Where(id => !reverse.Entries.ContainsKey(id)).ToArray();
                    var unavailable = reverse.Unavailable ?? [];
                    var rows = requested.Where(reverse.Entries.ContainsKey).Select(id => new ResolveRow("names", reverse.Entries[id]))
                        .Concat(missing.Select(id => new ResolveRow("unresolved_ids", id)))
                        .Concat(rejected.Select(value => new ResolveRow("rejected", value)))
                        .Concat(unavailable.Select(reason => new ResolveRow("unavailable", reason))).ToArray();
                    return page.Rows(rows, new { matched_count = requested.Length - missing.Length,
                        unresolved_count = missing.Length, rejected_count = rejected.Count },
                        untrusted: true, project: GroupRows);

                default:
                    throw new ArgumentException("Choose names or ids.", nameof(direction));
            }
        }, cancellationToken: ct);

    private sealed record ResolveRow(string Group, object Value);

    private static object GroupRows(IReadOnlyList<ResolveRow> rows)
        => rows.GroupBy(row => row.Group).ToDictionary(group => group.Key, group => group.Select(row => row.Value).ToArray());

    internal static List<long> ParseIdBatch(string csv, string parameter, int max, string singular, string plural, List<string>? rejected = null)
    {
        var parts = csv.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length > max)
            throw new ArgumentException($"Too many {plural} ({parts.Length}). ESI accepts at most {max} per request.", parameter);
        var ids = new List<long>(parts.Length);
        foreach (var part in parts)
        {
            if (long.TryParse(part, out var id) && id > 0)
                ids.Add(id);
            else if (rejected is not null)
                rejected.Add(part);
            else
                throw new ArgumentException($"Invalid {singular}: '{part}'. Give positive numeric IDs.", parameter);
        }
        return ids;
    }
}
