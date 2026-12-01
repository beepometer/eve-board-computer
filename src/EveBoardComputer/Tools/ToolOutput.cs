using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tools;

internal static class ToolOutput
{
    public const int ByteBudget = 8192;
    public const string OversizedMessage = "Tool output exceeds 8192 bytes.";

    // Page candidates are serialized once, using the same options as other tool results.
    internal sealed record PagePayload(string Json);

    public static int ByteCount(string text) => Encoding.UTF8.GetByteCount(text);

    public static string Serialize(object? value) => value is PagePayload page
        ? page.Json
        : JsonSerializer.Serialize(value, CompactJson.Options);

    public static string Excerpt(string text, int length)
        => text.Length <= length ? text
            : text[..(char.IsSurrogatePair(text, length - 1) ? length - 1 : length)] + "…";

    public static string BoundError(string message)
    {
        if (ByteCount(message) <= ByteBudget)
            return message;
        const string suffix = " …";
        int length = FitPrefix(message, 0, count => ByteCount(suffix)
            + Encoding.UTF8.GetByteCount(message.AsSpan(0, count)) <= ByteBudget);
        return message[..length] + suffix;
    }

    public static int Limit(int? limit, int defaultLimit, int maximum = 100)
        => limit switch
        {
            null => defaultLimit,
            > 0 when limit <= maximum => limit.Value,
            _ => throw new ArgumentException($"limit must be between 1 and {maximum}.", nameof(limit))
        };

    internal sealed class Cursor
    {
        private const int Size = 24;
        private readonly byte[] _scope;
        private readonly int _scopeStart;
        private readonly string? _prefix;

        public Cursor(object scope, string? token, bool upstream = false, string? prefix = null)
        {
            _scope = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(prefix is null ? scope : new { scope, prefix }, CompactJson.Options));
            _scopeStart = upstream ? 12 : 8;
            _prefix = prefix is null ? null : prefix + ".";
            if (token is null)
                return;
            if (_prefix is not null)
            {
                if (!token.StartsWith(_prefix, StringComparison.Ordinal))
                    throw InvalidCursor();
                token = token[_prefix.Length..];
            }

            Span<byte> bytes = stackalloc byte[Size];
            if (token.Length != 32 || !Convert.TryFromBase64String(token, bytes, out int written)
                || written != Size || !bytes[_scopeStart..].SequenceEqual(_scope.AsSpan(0, Size - _scopeStart)))
                throw InvalidCursor();

            Offset = BinaryPrimitives.ReadInt32BigEndian(bytes);
            FragmentOffset = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]);
            PageIndex = upstream ? BinaryPrimitives.ReadInt32BigEndian(bytes[8..]) : 0;
            if (Offset < 0 || FragmentOffset < 0 || PageIndex is < 0 or int.MaxValue
                || (Offset == 0 && FragmentOffset == 0 && PageIndex == 0))
                throw InvalidCursor();
        }

        public int Offset { get; }
        public int FragmentOffset { get; }
        public int PageIndex { get; }

        public string Encode(int offset, int fragmentOffset = 0, int? pageIndex = null)
        {
            Span<byte> bytes = stackalloc byte[Size];
            BinaryPrimitives.WriteInt32BigEndian(bytes, offset);
            BinaryPrimitives.WriteInt32BigEndian(bytes[4..], fragmentOffset);
            if (_scopeStart == 12)
                BinaryPrimitives.WriteInt32BigEndian(bytes[8..], pageIndex ?? PageIndex);
            _scope.AsSpan(0, Size - _scopeStart).CopyTo(bytes[_scopeStart..]);
            return _prefix + Convert.ToBase64String(bytes);
        }
    }

    public static ArgumentException InvalidCursor()
        => new("cursor must come from a previous page of this request.", "cursor");

    /// <summary>Return as many complete entries as fit, or null if the first entry needs a smaller projection.</summary>
    public static PagePayload? Page(int total, int limit, Cursor cursor,
        Func<int, string?, object> project, CancellationToken ct)
    {
        if ((cursor.Offset > 0 || cursor.FragmentOffset > 0) && cursor.Offset >= total)
            throw InvalidCursor();
        if (cursor.FragmentOffset != 0)
            return null;

        int maximum = Math.Min(limit, total - cursor.Offset);
        PagePayload? page = null;
        for (int count = Math.Min(1, maximum); count <= maximum; count++)
        {
            ct.ThrowIfCancellationRequested();
            int next = cursor.Offset + count;
            string json = Serialize(project(count, next < total ? cursor.Encode(next) : null));
            if (ByteCount(json) > ByteBudget)
                break;
            page = new PagePayload(json);
        }
        return page;
    }

    /// <summary>Page text by UTF-16 offset, keeping surrogate pairs together and fitting the serialized envelope.</summary>
    public static PagePayload TextPage(string text, int offset, Func<string, int, object> project, CancellationToken ct)
    {
        if (offset >= text.Length)
            throw InvalidCursor();

        string SerializePrefix(int count)
        {
            ct.ThrowIfCancellationRequested();
            return Serialize(project(text.Substring(offset, count), offset + count));
        }

        int remaining = text.Length - offset;
        if (remaining <= ByteBudget)
        {
            string complete = SerializePrefix(remaining);
            if (ByteCount(complete) <= ByteBudget)
                return new PagePayload(complete);
        }

        int length = FitPrefix(text, offset, count => ByteCount(SerializePrefix(count)) <= ByteBudget);
        if (length == 0)
            throw new ToolUserException(OversizedMessage);
        return new PagePayload(SerializePrefix(length));
    }

    private static int FitPrefix(string text, int offset, Func<int, bool> fits)
    {
        int low = 0, high = Math.Min(ByteBudget, text.Length - offset);
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (fits(middle)) low = middle;
            else high = middle - 1;
        }
        int end = offset + low;
        return low > 0 && end < text.Length && char.IsSurrogatePair(text, end - 1) ? low - 1 : low;
    }

    /// <summary>Select a nested value by JSON Pointer. An empty pointer selects the root.</summary>
    public static JsonElement Detail(JsonElement data, string? detail)
    {
        if (string.IsNullOrEmpty(detail))
            return data;
        if (detail[0] != '/')
            throw new ArgumentException("detail must be a JSON Pointer such as /0/title.", nameof(detail));

        foreach (string part in detail[1..].Split('/'))
        {
            for (int i = 0; i < part.Length; i++)
                if (part[i] == '~' && (++i == part.Length || part[i] is not ('0' or '1')))
                    throw new ArgumentException("detail contains an invalid JSON Pointer escape.", nameof(detail));

            string key = part.Replace("~1", "/").Replace("~0", "~");
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var field))
                data = field;
            else if (data.ValueKind == JsonValueKind.Array && (key == "0" || key.Length > 0 && key[0] is >= '1' and <= '9')
                && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < data.GetArrayLength())
                data = data[index];
            else
                throw new ArgumentException("detail does not select a value.", nameof(detail));
        }
        return data;
    }
}
