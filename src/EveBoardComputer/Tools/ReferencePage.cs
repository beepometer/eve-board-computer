using System.Text.Json;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tools;

internal sealed class ReferencePage
{
    private readonly ToolOutput.Cursor _position;
    private readonly int? _limit;
    private readonly CancellationToken _ct;

    public ReferencePage(object scope, int? limit, string? cursor, CancellationToken ct,
        bool upstream = false, string? cursorPrefix = null)
    {
        _position = new ToolOutput.Cursor(scope, cursor, upstream, cursorPrefix);
        _limit = limit is null ? null : ToolOutput.Limit(limit, 20);
        _ct = ct;
    }

    public int Offset => _position.Offset;

    public int PageSize(int defaultLimit) => _limit ?? defaultLimit;

    public int UpstreamPage => _position.PageIndex + 1;

    public object? Record(object? record, bool untrusted = false, long? id = null, params string[] exclude)
    {
        if (record is null)
            return null;
        var summary = Fields(record, untrusted, exclude);
        if (id is not null)
            summary["id"] = id;
        if (ToolOutput.ByteCount(ToolOutput.Serialize(summary)) <= ToolOutput.ByteBudget)
        {
            if (_position.Offset != 0 || _position.FragmentOffset != 0)
                throw ToolOutput.InvalidCursor();
            return summary;
        }
        return Rows(summary.ToArray(), new { id }, defaultLimit: 10, untrusted: untrusted,
            project: fields => fields.ToDictionary(field => field.Key, field => field.Value));
    }

    public ToolOutput.PagePayload Rows<T>(IReadOnlyList<T> rows, object? summary = null, int defaultLimit = 20,
        bool untrusted = false, bool totalKnown = true, bool moreUpstream = false,
        Func<IReadOnlyList<T>, object>? project = null, string? field = null)
    {
        var offset = _position.Offset;
        var namedSummary = field is null || summary is null ? [] : Fields(summary, false, []);
        string? EndOfPage() => moreUpstream ? _position.Encode(0, pageIndex: UpstreamPage) : null;
        object Envelope(int count, string? next, object? data = null, string? fragment = null)
        {
            if (field is null)
                return new
                {
                    summary,
                    untrusted = untrusted ? true : (bool?)null,
                    offset,
                    returned = count,
                    total = totalKnown ? rows.Count : (int?)null,
                    next_cursor = next,
                    data,
                    fragment,
                    fragment_offset = fragment is null ? (int?)null : _position.FragmentOffset
                };

            var output = new Dictionary<string, object?>(namedSummary);
            if (untrusted) output["untrusted"] = true;
            output["offset"] = offset;
            output["returned"] = count;
            if (totalKnown) output.TryAdd("total", rows.Count);
            if (next is not null) output["next_cursor"] = next;
            if (data is not null) output[field] = data;
            if (fragment is not null)
            {
                output["fragment"] = fragment;
                output["fragment_offset"] = _position.FragmentOffset;
            }
            return output;
        }
        object Slice(int count)
        {
            var slice = rows.Skip(offset).Take(count).ToArray();
            return project is null ? slice : project(slice);
        }

        var page = ToolOutput.Page(rows.Count, PageSize(defaultLimit), _position,
            (count, next) => Envelope(count, next ?? EndOfPage(), Slice(count)), _ct);
        if (page is not null)
            return page;
        if (rows.Count == 0)
            throw new ToolUserException(ToolOutput.OversizedMessage);

        var value = ToolOutput.Serialize(Slice(1));
        return ToolOutput.TextPage(value, _position.FragmentOffset, (fragment, end) =>
        {
            if (end < value.Length)
                return Envelope(0, _position.Encode(offset, end), fragment: fragment);
            var next = offset + 1 < rows.Count ? _position.Encode(offset + 1) : EndOfPage();
            return Envelope(1, next, fragment: fragment);
        }, _ct);
    }

    public ToolOutput.PagePayload Text(string? text, object summary, bool untrusted = false)
    {
        if (_position.Offset != 0)
            throw ToolOutput.InvalidCursor();
        text ??= "";
        object Envelope(string data, int end) => new
        {
            summary,
            untrusted = untrusted ? true : (bool?)null,
            offset = _position.FragmentOffset,
            returned = data.Length,
            total = text.Length,
            next_cursor = end < text.Length ? _position.Encode(0, end) : null,
            data
        };
        return text.Length == 0 && _position.FragmentOffset == 0
            ? new ToolOutput.PagePayload(ToolOutput.Serialize(Envelope("", 0)))
            : ToolOutput.TextPage(text, _position.FragmentOffset, Envelope, _ct);
    }

    private static Dictionary<string, object?> Fields(object record, bool untrusted, string[] exclude)
    {
        var fields = JsonSerializer.SerializeToElement(record, CompactJson.Options).EnumerateObject()
            .Where(field => !exclude.Contains(field.Name))
            .ToDictionary(field => field.Name, field => (object?)field.Value);
        if (untrusted)
            fields["untrusted"] = true;
        return fields;
    }
}
