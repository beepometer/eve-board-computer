using System.IO.Compression;
using System.Text.Json;

namespace EveBoardComputer.Sde;

/// <summary>An epic mission arc from CCP's static data (epicArcs.jsonl).</summary>
public sealed record EpicArc(string Name, long? FactionId, int Missions, long? FirstAgentId, long? RestartSeconds);

/// <summary>The epic arcs, read from sde.zip once per static-data version.</summary>
public sealed class EpicArcStore : IStaticDataCache
{
    private readonly SdeService _sde;
    private readonly StampedCache<List<EpicArc>> _cache;

    public EpicArcStore(SdeService sde)
    {
        _sde = sde;
        _cache = new StampedCache<List<EpicArc>>(() => FileStamp.Of(_sde.ZipPath), () => Read(_sde.ZipPath));
        sde.Invalidated += Reset;
    }

    public StaticDataKind Kind => StaticDataKind.Sde;

    /// <summary>Every arc; throws when the static data is not installed.</summary>
    public async Task<List<EpicArc>> GetAsync(CancellationToken ct)
    {
        if (_cache.Peek() is { } known) return known;
        if (!File.Exists(_sde.ZipPath))
            await _sde.GetAsync(ct); // the usual "static data not found" message
        return await Task.Run(() => _cache.Get(), ct)
               ?? throw new ArgumentException("EVE static data is not installed yet (it downloads on first start).");
    }

    public void Reset() => _cache.Reset();

    internal static List<EpicArc> Read(string zipPath)
    {
        using var archive = SdeService.OpenArchive(zipPath);
        using var zip = new ZipArchive(archive);
        var entry = zip.GetEntry("epicArcs.jsonl") ?? throw new ArgumentException("epicArcs.jsonl missing from the SDE.");
        using var reader = new StreamReader(entry.Open());
        var list = new List<EpicArc>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            var missions = r.TryGetProperty("missions", out var m) ? m.EnumerateArray().ToList() : [];
            list.Add(new EpicArc(
                r.TryGetProperty("name", out var n) && n.TryGetProperty("en", out var en) ? en.GetString() ?? "" : "",
                r.TryGetProperty("factionID", out var f) ? f.GetInt64() : null,
                missions.Count,
                missions.Count > 0 && missions[0].TryGetProperty("agentID", out var a) ? a.GetInt64() : null,
                r.TryGetProperty("arcRestartInterval", out var ri) ? ri.GetInt64() : null));
        }
        return list;
    }
}
