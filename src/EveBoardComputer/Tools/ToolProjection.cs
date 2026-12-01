using System.Text.Json;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tools;

/// <summary>Project growing collections and text at the MCP boundary.</summary>
internal static class ToolProjection
{
    internal const string DetailParam = "Detail path from detail_fields (JSON Pointer).";
    internal const string LimitParam = "Rows per page (max 100).";
    internal const string CursorParam = "next_cursor from the same request.";

    /// <summary>Keep named decision fields at the top level and page the selected collection.</summary>
    internal static object Decision(object record, ReferencePage page, string? detail, string? collection = null,
        int defaultLimit = 10, bool untrusted = false, string[]? preview = null, string[]? detailOnly = null,
        bool completeWhenSmall = false, int previewBudget = 3072, Func<JsonElement, string, object>? projectRow = null,
        Func<JsonElement, string, object>? projectDetailRow = null)
    {
        var data = record is JsonElement element ? element : JsonSerializer.SerializeToElement(record, CompactJson.Options);
        if (completeWhenSmall && detail is null && ToolOutput.ByteCount(data.GetRawText()) <= ToolOutput.ByteBudget)
            return page.Record(data, untrusted)!;
        var summary = Summary(data, preview, detailOnly, previewBudget);
        if (detail is not null)
        {
            summary["detail_path"] = detail;
            return ReadDetail(data, summary, page, detail, defaultLimit, untrusted, projectDetailRow);
        }
        if (collection is null || !data.TryGetProperty(collection, out var rows) || rows.ValueKind != JsonValueKind.Array)
            return page.Record(summary, untrusted)!;
        var collectionPath = "/" + Escape(collection);
        var items = rows.EnumerateArray().Select((row, index) => projectRow?.Invoke(row,
            collectionPath + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)) ?? row).ToArray();
        return page.Rows(items, summary, defaultLimit, untrusted, field: collection);
    }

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
            return page.Record(summary, untrusted)!;

        return ReadDetail(data, summary, page, pointer, defaultLimit, untrusted);
    }

    private static object ReadDetail(JsonElement data, Dictionary<string, object?> summary, ReferencePage page,
        string pointer, int defaultLimit, bool untrusted, Func<JsonElement, string, object>? projectRow = null)
    {
        var selected = ToolOutput.Detail(data, pointer);
        return selected.ValueKind switch
        {
            JsonValueKind.Array => page.Rows(selected.EnumerateArray().Select((row, index) => projectRow?.Invoke(row,
                pointer + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)) ?? row).ToArray(),
                summary, defaultLimit, untrusted),
            JsonValueKind.String => page.Text(selected.GetString(), summary, untrusted),
            JsonValueKind.Object => page.Rows(selected.EnumerateObject().ToArray(), summary, defaultLimit, untrusted,
                project: fields => fields.ToDictionary(field => field.Name, field => field.Value)),
            _ => page.Rows(new[] { selected }, summary, defaultLimit, untrusted)
        };
    }

    internal static Dictionary<string, object?> Summary(JsonElement data, string[]? inlineCollections = null,
        string[]? detailOnly = null, int previewBudget = int.MaxValue, string rowPath = "")
    {
        var details = new Dictionary<string, int>();
        var summary = Project(data, "");
        if (details.Count > 0)
            summary["detail_fields"] = details;
        return summary;

        bool Preview(string pointer, JsonElement field)
        {
            if (inlineCollections?.Contains(pointer) != true)
                return false;
            var size = ToolOutput.ByteCount(field.GetRawText());
            if (size > 2048 || size > previewBudget)
                return false;
            previewBudget -= size;
            return true;
        }

        Dictionary<string, object?> Project(JsonElement value, string path)
        {
            var fields = new Dictionary<string, object?>();
            foreach (var property in value.EnumerateObject())
            {
                var pointer = path + "/" + Escape(property.Name);
                var field = property.Value;
                if (Preview(pointer, field))
                    fields[property.Name] = field;
                else if (detailOnly?.Contains(pointer) == true)
                    details[rowPath + pointer] = field.ValueKind switch
                    {
                        JsonValueKind.Array => field.GetArrayLength(),
                        JsonValueKind.Object => field.EnumerateObject().Count(),
                        JsonValueKind.String => field.GetString()!.Length,
                        _ => 1
                    };
                else if (field.ValueKind == JsonValueKind.Array)
                    details[rowPath + pointer] = field.GetArrayLength();
                else if (field.ValueKind == JsonValueKind.String && field.GetString()!.Length > 256)
                    details[rowPath + pointer] = field.GetString()!.Length;
                else if (field.ValueKind == JsonValueKind.Object)
                    fields[property.Name] = Project(field, pointer);
                else
                    fields[property.Name] = field;
            }
            return fields;
        }
    }

    private static string Escape(string segment) => segment.Replace("~", "~0").Replace("/", "~1");
}
