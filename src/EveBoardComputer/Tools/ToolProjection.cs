using System.Text.Json;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tools;

/// <summary>Project growing collections and text at the MCP boundary.</summary>
internal static class ToolProjection
{
    internal static object Read(object record, ReferencePage page, string? detail, string? defaultCollection = null,
        int defaultLimit = 20, int? sourceLimit = null, bool untrusted = false, string[]? inlineCollections = null)
    {
        var data = JsonSerializer.SerializeToElement(record, CompactJson.Options);
        var list = data.ValueKind == JsonValueKind.Array;
        var summary = list ? new Dictionary<string, object?>() : Summary(data, inlineCollections);
        if (sourceLimit is not null)
            summary["source_limit"] = sourceLimit;
        var pointer = detail ?? (list ? "" : defaultCollection);
        if (pointer is null)
            return page.Record(summary)!;

        var selected = ToolOutput.Detail(data, pointer);
        return selected.ValueKind switch
        {
            JsonValueKind.Array => page.Rows(selected.EnumerateArray().ToArray(), summary, defaultLimit, untrusted),
            JsonValueKind.String => page.Text(selected.GetString(), summary, untrusted),
            JsonValueKind.Object => page.Rows(selected.EnumerateObject().ToArray(), summary, defaultLimit, untrusted,
                project: fields => fields.ToDictionary(field => field.Name, field => field.Value)),
            _ => page.Rows(new[] { selected }, summary, defaultLimit, untrusted)
        };
    }

    internal static Dictionary<string, object?> Summary(JsonElement data, string[]? inlineCollections = null)
    {
        var details = new Dictionary<string, int>();
        var summary = Project(data, "");
        if (details.Count > 0)
            summary["detail_fields"] = details;
        return summary;

        Dictionary<string, object?> Project(JsonElement value, string path)
        {
            var fields = new Dictionary<string, object?>();
            foreach (var property in value.EnumerateObject())
            {
                var pointer = path + "/" + property.Name.Replace("~", "~0").Replace("/", "~1");
                var field = property.Value;
                if (field.ValueKind == JsonValueKind.Array
                    && !(inlineCollections?.Contains(pointer) == true && ToolOutput.ByteCount(field.GetRawText()) <= 2048))
                    details[pointer] = field.GetArrayLength();
                else if (field.ValueKind == JsonValueKind.String && field.GetString()!.Length > 256)
                    details[pointer] = field.GetString()!.Length;
                else if (field.ValueKind == JsonValueKind.Object)
                    fields[property.Name] = Project(field, pointer);
                else
                    fields[property.Name] = field;
            }
            return fields;
        }
    }
}
