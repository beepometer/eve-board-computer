using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;

namespace EveBoardComputer.Sde;

/// <summary>
/// Record-level access to CCP's static data export (the JSONL tables in sde.zip).
/// Replaces ESI's static /universe/* routes, which CCP removed at compatibility date 2026-11-19.
/// Small tables are indexed in memory on first use; the large ones (types, typeDogma,
/// planets, moons) are streamed per lookup and the hits cached.
/// </summary>
public sealed class SdeTables
{
    private static readonly HashSet<string> Streamed = ["types", "typeDogma", "mapPlanets", "mapMoons"];
    private readonly SdeService _sde;
    private sealed class TableCaches
    {
        internal readonly ConcurrentDictionary<string, Lazy<Dictionary<long, string>>> Indexed = new();
        internal readonly ConcurrentDictionary<(string, long), string?> Hits = new();
    }

    private TableCaches _caches = new();

    private readonly Func<DateTime> _now;

    public SdeTables(SdeService sde) : this(sde, () => DateTime.UtcNow) { }

    internal SdeTables(SdeService sde, Func<DateTime> now)
    {
        _sde = sde;
        _now = now;
        sde.Invalidated += () =>
        {
            lock (_stampLock) _stampCheckedAt = DateTime.MinValue; // look at the zip again on the next lookup
        };
    }

    /// <summary>How often the zip's time stamp is looked at (an update replaces the zip rarely; lookups are frequent).</summary>
    internal static readonly TimeSpan StampCheckInterval = TimeSpan.FromSeconds(30);

    private readonly object _stampLock = new();
    private string? _zipStamp;
    private DateTime _stampCheckedAt = DateTime.MinValue;

    /// <summary>Drop caches when the SDE zip was replaced (after an update); checked at most every 30 s.</summary>
    private TableCaches GetCaches()
    {
        var now = _now();
        lock (_stampLock)
        {
            if (now - _stampCheckedAt < StampCheckInterval && now >= _stampCheckedAt) return _caches;
            _stampCheckedAt = now;
            var stamp = _sde.ZipStamp;
            if (stamp == _zipStamp) return _caches;
            _zipStamp = stamp;
            return _caches = new TableCaches();
        }
    }

    /// <summary>One record by its key, or null.</summary>
    public JsonElement? Find(string table, long key)
    {
        var caches = GetCaches();
        string? raw;
        if (Streamed.Contains(table))
            raw = caches.Hits.GetOrAdd((table, key), k => Scan(k.Item1, k.Item2));
        else
            Index(caches, table).TryGetValue(key, out raw);
        return raw is null ? null : JsonDocument.Parse(raw).RootElement.Clone();
    }

    /// <summary>Every record of a small table.</summary>
    public IEnumerable<JsonElement> All(string table)
    {
        if (Streamed.Contains(table))
            throw new InvalidOperationException($"{table} is too large to enumerate.");
        foreach (var raw in Index(GetCaches(), table).Values)
            yield return JsonDocument.Parse(raw).RootElement.Clone();
    }

    /// <summary>Records of a large table whose keys are in <paramref name="keys"/> (one pass).</summary>
    public Dictionary<long, JsonElement> FindMany(string table, IEnumerable<long> keys)
    {
        var wanted = keys.ToHashSet();
        var found = new Dictionary<long, JsonElement>();
        if (wanted.Count == 0) return found;
        foreach (var line in Lines(table))
        {
            var key = KeyOf(line);
            if (key is { } k && wanted.Contains(k))
            {
                found[k] = JsonDocument.Parse(line).RootElement.Clone();
                if (found.Count == wanted.Count) break;
            }
        }
        return found;
    }

    /// <summary>Every record of a table whose keys are not numbers (e.g. campaign UUIDs). Small tables only.</summary>
    public List<JsonElement> Rows(string table)
        => Lines(table).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

    /// <summary>Records of any table whose raw line contains <paramref name="text"/> (cheap pre-filter, one pass).</summary>
    public IEnumerable<JsonElement> Containing(string table, string text)
    {
        foreach (var line in Lines(table))
            if (line.Contains(text, StringComparison.Ordinal))
                yield return JsonDocument.Parse(line).RootElement.Clone();
    }

    /// <summary>English text of a localized field ({"en": …}) or a plain string.</summary>
    public static string? Text(JsonElement e, string property)
    {
        if (!e.TryGetProperty(property, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Object when v.TryGetProperty("en", out var en) => en.GetString(),
            _ => null
        };
    }

    public static long? Long(JsonElement e, string property)
        => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    public static double? Double(JsonElement e, string property)
        => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public static List<long> Longs(JsonElement e, string property)
        => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetInt64()).ToList()
            : [];

    private Dictionary<long, string> Index(TableCaches caches, string table)
        => caches.Indexed.GetOrAdd(table, t => new Lazy<Dictionary<long, string>>(() =>
        {
            var map = new Dictionary<long, string>();
            foreach (var line in Lines(t))
                if (KeyOf(line) is { } k)
                    map[k] = line;
            return map;
        }, LazyThreadSafetyMode.PublicationOnly)).Value; // a failed read is retried, not cached

    private string? Scan(string table, long key)
    {
        foreach (var line in Lines(table))
            if (KeyOf(line) == key)
                return line;
        return null;
    }

    private IEnumerable<string> Lines(string table)
    {
        var zipPath = _sde.ZipPath;
        if (!File.Exists(zipPath))
            throw new InvalidOperationException("EVE static data is not installed yet (it downloads on first start).");
        using var archive = SdeService.OpenArchive(zipPath);
        using var zip = new ZipArchive(archive);
        var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals(table + ".jsonl", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"The static data has no {table} table.");
        using var reader = new StreamReader(entry.Open());
        while (reader.ReadLine() is { } line)
            if (line.Length > 0)
                yield return line;
    }

    /// <summary>The "_key" at the start of a JSONL line without parsing the whole record.</summary>
    private static long? KeyOf(string line)
    {
        const string marker = "\"_key\":";
        var i = line.IndexOf(marker, StringComparison.Ordinal);
        if (i < 0 || i > 4) return null; // the key always leads the record
        i += marker.Length;
        while (i < line.Length && line[i] == ' ') i++;
        var end = i;
        while (end < line.Length && (char.IsDigit(line[end]) || line[end] == '-')) end++;
        return long.TryParse(line.AsSpan(i, end - i), out var k) ? k : null;
    }
}
