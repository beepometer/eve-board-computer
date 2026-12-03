using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

internal sealed class CatalogueTools(ToolCatalogue catalogue)
{
    internal const string IndexName = "eve_tool_index";
    internal const string ReadName = "eve_catalog_read";
    internal const string DiscoveryHint = "For deferred reads or compact writes, look up the tool by name with eve_tool_index.";

    private static readonly JsonElement ReadSchema = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "description": "Deferred read name." },
            "arguments": { "type": "object", "description": "Use the schema from eve_tool_index." }
          },
          "required": ["name", "arguments"],
          "additionalProperties": false
        }
        """);

    private static readonly JsonElement WriteSchema = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "arguments": { "type": "object", "description": "Use the schema from eve_tool_index." }
          },
          "required": ["arguments"],
          "additionalProperties": false
        }
        """);

    internal McpServerPrimitiveCollection<McpServerTool> PublicTools(bool compact)
    {
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var entry in catalogue.Entries)
        {
            if (!compact || entry.Tier == ToolTier.Flight)
                tools.Add(entry.Tool);
        }
        if (compact)
        {
            tools.Add(McpServerTool.Create(Index, new McpServerToolCreateOptions
            {
                Name = IndexName,
                Title = "Tool Index",
                Description = "Find EVE tools by category or query. Give an exact name for its schema and invocation.",
                ReadOnly = true,
                Destructive = false,
                Idempotent = true,
                OpenWorld = false
            }));
            const string readTitle = "Read Catalogue Tool";
            tools.Add(new ForwardedTool(new Tool
            {
                Name = ReadName,
                Title = readTitle,
                Description = "Run a deferred read using its eve_tool_index schema.",
                Annotations = new ToolAnnotations
                {
                    Title = readTitle,
                    ReadOnlyHint = true,
                    DestructiveHint = false,
                    IdempotentHint = false,
                    OpenWorldHint = true
                },
                InputSchema = ReadSchema
            }, request =>
            {
                var name = request.Params.Arguments!["name"];
                return name.ValueKind == JsonValueKind.String && catalogue.Find(name.GetString()) is { DeferredRead: true } target
                    ? target : null;
            }));
            foreach (var entry in catalogue.Entries)
            {
                if (entry.Tier != ToolTier.Flight && entry.Safety != ToolSafety.ReadOnly)
                {
                    tools.Add(new ForwardedTool(new Tool
                    {
                        Name = entry.Name,
                        Title = entry.Tool.ProtocolTool.Title,
                        Description = entry.Description,
                        Annotations = entry.Tool.ProtocolTool.Annotations,
                        InputSchema = WriteSchema
                    }, _ => entry));
                }
            }
        }
        return tools;
    }

    private Task<string> Index(
        [Description("Exact canonical tool name.")] string? name = null,
        [Description("Category from the index.")] string? category = null,
        [Description("Words to match in names, descriptions and categories.")] string? query = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(() =>
        {
            if (name is not null)
            {
                if (category is not null || query is not null || limit is not null || cursor is not null)
                    throw new ArgumentException("Give name by itself for a schema.");
                var entry = catalogue.Find(name) ?? throw new ToolUserException("Unknown or disabled tool.");
                var tool = entry.Tool.ProtocolTool;
                bool wrapped = entry.Tier != ToolTier.Flight;
                return Task.FromResult<object?>(new
                {
                    name = entry.Name, category = entry.Category, tier = entry.Tier.ToString(), effect = entry.Safety.ToString(),
                    description = tool.Description,
                    input_schema = tool.InputSchema,
                    annotations = tool.Annotations,
                    invocation = new
                    {
                        tool = entry.DeferredRead ? ReadName : entry.Name,
                        argument_wrapper = wrapped ? "arguments" : null,
                        name = entry.DeferredRead ? entry.Name : null
                    }
                });
            }

            category = category?.Trim().ToLowerInvariant();
            query = query?.Trim().ToLowerInvariant();
            if (category is null && query is null && limit is null && cursor is null)
                return Task.FromResult<object?>(new
                {
                    total = catalogue.Entries.Count,
                    categories = catalogue.Entries.GroupBy(entry => entry.Category, StringComparer.Ordinal)
                        .OrderBy(group => group.Key, StringComparer.Ordinal)
                        .Select(group => new { category = group.Key, count = group.Count(), examples = group.Take(2).Select(entry => entry.Name) })
                });

            var words = query?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray() ?? [];
            var candidates = catalogue.Entries.Where(entry => category is null || category == entry.Category)
                .Select(entry =>
                {
                    var nameMatches = words.Count(word => entry.Name.Contains(word, StringComparison.OrdinalIgnoreCase));
                    var wordMatches = words.Count(word => entry.Name.Contains(word, StringComparison.OrdinalIgnoreCase)
                        || entry.Description.Contains(word, StringComparison.OrdinalIgnoreCase)
                        || entry.Category.Contains(word, StringComparison.OrdinalIgnoreCase));
                    return (Entry: entry, Words: wordMatches, Name: nameMatches);
                }).ToArray();
            var minimum = candidates.Any(candidate => candidate.Words == words.Length) ? words.Length : 1;
            var matches = candidates.Where(candidate => candidate.Words >= minimum)
                .OrderByDescending(candidate => candidate.Words)
                .ThenByDescending(candidate => candidate.Name)
                .Select(candidate => candidate.Entry).ToArray();
            var page = new ToolOutput.Cursor(new { tool = IndexName, category, query }, cursor);
            var payload = ToolOutput.Page(matches.Length, ToolOutput.Limit(limit, 15), page, (count, next) => new
            {
                total = matches.Length,
                returned = count,
                next_cursor = next,
                tools = matches.Skip(page.Offset).Take(count).Select(entry => new
                {
                    name = entry.Name, category = entry.Category, description = entry.Description,
                    tier = entry.Tier.ToString(), effect = entry.Safety.ToString()
                })
            }, ct);
            return Task.FromResult<object?>(payload ?? throw ToolOutput.InvalidCursor());
        }, cancellationToken: ct);

    private sealed class ForwardedTool(Tool tool, Func<RequestContext<CallToolRequestParams>, ToolCatalogue.Entry?> resolve)
        : McpServerTool
    {
        public override Tool ProtocolTool => tool;
        public override IReadOnlyList<object> Metadata => [];

        public override ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct = default)
        {
            var call = request.Params;
            if (call.Arguments!["arguments"].ValueKind != JsonValueKind.Object)
                return ValueTask.FromResult(ToolErrorFilter.Error("arguments must be an object."));
            if (resolve(request) is not { } target)
                return ValueTask.FromResult(ToolErrorFilter.Error("Unknown, disabled or non-deferred read tool."));

            var forwarded = new RequestContext<CallToolRequestParams>(request.Server, request.JsonRpcRequest, new()
            {
                Name = target.Name,
                Arguments = call.Arguments["arguments"].Deserialize<Dictionary<string, JsonElement>>(),
                Meta = call.Meta,
                InputResponses = call.InputResponses,
                RequestState = call.RequestState
            })
            {
                MatchedPrimitive = target.Tool,
                Services = request.Services
            };
            if (ToolErrorFilter.ValidateArguments(forwarded) is { } error)
                return ValueTask.FromResult(error);
            // The outer call already tracks errors and bounds the result.
            return target.Tool.InvokeAsync(forwarded, ct);
        }
    }
}
