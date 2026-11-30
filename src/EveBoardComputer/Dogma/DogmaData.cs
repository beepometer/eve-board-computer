using System.IO.Compression;
using System.Text.Json;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Dogma;

/// <summary>One dogma modifier, as in the SDE's dogmaEffects modifierInfo.</summary>
public sealed record DogmaModifier(string Func, string Domain, int Modified, int Modifying, int Operation, long? GroupId, long? SkillTypeId);

/// <param name="Chance">A booster side effect: only happens with some probability, off unless asked for.</param>
public sealed record DogmaEffect(string Name, int Category, List<DogmaModifier> Modifiers, bool Chance = false);

/// <param name="MaxAttributeId">Caps the value at another attribute of the same item (e.g. resonances at 1.0).</param>
public sealed record DogmaAttribute(string Name, double Default, bool Stackable, bool HighIsGood, int? MaxAttributeId = null);

/// <summary>
/// Everything the fitting engine needs from the SDE: per-type attributes and
/// effects (ships, modules, charges, drones, skills, implants, subsystems and
/// the character type), effect modifiers, attribute defaults and stacking flags.
/// Cached separately from the main SDE cache because it is larger.
/// </summary>
public sealed class DogmaData
{
    public const int CurrentVersion = 7; // 7: include Abyssal combat and weather data

    public int Version { get; set; }
    public string? Source { get; set; }
    public Dictionary<long, Dictionary<int, double>> TypeAttributes { get; set; } = [];
    public Dictionary<long, List<int>> TypeEffects { get; set; } = [];
    public Dictionary<int, DogmaEffect> Effects { get; set; } = [];
    public Dictionary<int, DogmaAttribute> Attributes { get; set; } = [];

    // Categories the engine models: ship, module, charge, skill, drone, implant, subsystem, fighter
    private static readonly HashSet<long> Categories = [6, 7, 8, 16, 18, 20, 32, 87];
    public const long CharacterTypeId = 1373;

    internal static DogmaData Build(string zipPath, SdeLite sde, CancellationToken ct)
    {
        using var archive = SdeService.OpenArchive(zipPath);
        var source = FileStamp.OfOpenFile(archive);
        if (source != sde.Source) throw new SdeGenerationChangedException();
        var d = new DogmaData { Version = CurrentVersion, Source = source };
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);

        IEnumerable<JsonElement> Rows(string name)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"{name} missing from the SDE zip.");
            using var reader = new StreamReader(entry.Open());
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (line.Length == 0) continue;
                using var doc = JsonDocument.Parse(line);
                yield return doc.RootElement.Clone();
            }
        }

        // Group 1306: tactical destroyer modes; group 920: system-wide effects (wormholes, incursions, storms)
        bool Wanted(long typeId) => typeId == CharacterTypeId
            || (sde.Types.TryGetValue(typeId, out var t) && (t.GroupId is 1306 or 920 or 1982 or 1997 or 1975 or 1882 or 1979
                || (sde.Groups.TryGetValue(t.GroupId, out var g) && Categories.Contains(g.CategoryId))));

        foreach (var r in Rows("dogmaAttributes.jsonl"))
        {
            var id = r.GetProperty("_key").GetInt32();
            d.Attributes[id] = new DogmaAttribute(
                r.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                r.TryGetProperty("defaultValue", out var dv) && dv.ValueKind == JsonValueKind.Number ? dv.GetDouble() : 0,
                !r.TryGetProperty("stackable", out var st) || st.ValueKind != JsonValueKind.False,
                !r.TryGetProperty("highIsGood", out var hg) || hg.ValueKind != JsonValueKind.False,
                r.TryGetProperty("maxAttributeID", out var mx) && mx.ValueKind == JsonValueKind.Number ? mx.GetInt32() : null);
        }

        foreach (var r in Rows("dogmaEffects.jsonl"))
        {
            var mods = new List<DogmaModifier>();
            if (r.TryGetProperty("modifierInfo", out var mi) && mi.ValueKind == JsonValueKind.Array)
                foreach (var m in mi.EnumerateArray())
                {
                    static int I(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
                    static long? L(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
                    var func = m.TryGetProperty("func", out var f) ? f.GetString() ?? "" : "";
                    if (func == "EffectStopper") continue;
                    mods.Add(new DogmaModifier(func, m.TryGetProperty("domain", out var dm) ? dm.GetString() ?? "itemID" : "itemID",
                        I(m, "modifiedAttributeID"), I(m, "modifyingAttributeID"), I(m, "operation"), L(m, "groupID"), L(m, "skillTypeID")));
                }
            d.Effects[r.GetProperty("_key").GetInt32()] = new DogmaEffect(
                r.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                r.TryGetProperty("effectCategoryID", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0,
                mods,
                r.TryGetProperty("fittingUsageChanceAttributeID", out var ch) && ch.ValueKind == JsonValueKind.Number);
        }

        foreach (var r in Rows("typeDogma.jsonl"))
        {
            var id = r.GetProperty("_key").GetInt64();
            if (!Wanted(id)) continue;
            if (r.TryGetProperty("dogmaAttributes", out var attrs))
                d.TypeAttributes[id] = attrs.EnumerateArray().ToDictionary(a => a.GetProperty("attributeID").GetInt32(), a => a.GetProperty("value").GetDouble());
            if (r.TryGetProperty("dogmaEffects", out var effs))
                d.TypeEffects[id] = effs.EnumerateArray().Select(e => e.GetProperty("effectID").GetInt32()).ToList();
        }

        // Mass, capacity, volume and radius live on the type record, not in typeDogma
        foreach (var r in Rows("types.jsonl"))
        {
            var id = r.GetProperty("_key").GetInt64();
            if (!d.TypeAttributes.TryGetValue(id, out var attrs)) continue;
            foreach (var (prop, attr) in new[] { ("mass", 4), ("capacity", 38), ("volume", 161), ("radius", 162) })
                if (r.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number)
                    attrs.TryAdd(attr, v.GetDouble());
        }

        // Effects referenced by no modelled type are dead weight
        var used = d.TypeEffects.Values.SelectMany(e => e).ToHashSet();
        foreach (var id in d.Effects.Keys.Where(k => !used.Contains(k)).ToList())
            d.Effects.Remove(id);
        return d;
    }
}

/// <summary>Loads (or builds from sde.zip) the dogma cache next to the SDE.</summary>
public sealed class DogmaService
{
    private readonly SdeService _sde;
    private readonly ILogger<DogmaService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile DogmaData? _data;

    public DogmaService(SdeService sde, ILogger<DogmaService> logger)
    {
        _sde = sde;
        _logger = logger;
        sde.Invalidated += Invalidate; // rebuilt from the new static data after an update
    }

    private string CachePath => Path.Combine(Path.GetDirectoryName(_sde.ZipPath)!, "sde-dogma.json.gz");

    internal async Task<DogmaData> GetAsync(SdeLite sde, CancellationToken ct)
    {
        if (_data is { } cached && cached.Source == sde.Source) return cached;
        await _lock.WaitAsync(ct);
        try
        {
            if (_data is { } loadedData && loadedData.Source == sde.Source) return loadedData;
            if (File.Exists(CachePath))
            {
                try
                {
                    await using var f = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    await using var gz = new GZipStream(f, CompressionMode.Decompress);
                    var loaded = await JsonSerializer.DeserializeAsync<DogmaData>(gz, cancellationToken: ct);
                    if (loaded is { Version: DogmaData.CurrentVersion } && loaded.Source == sde.Source)
                        return _data = ClientEffects.Patch(loaded);
                }
                catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Dogma cache unreadable; rebuilding");
                }
            }
            if (!File.Exists(_sde.ZipPath))
                throw new ArgumentException($"Fitting stats need the SDE zip at {_sde.ZipPath}.");
            _logger.LogInformation("Building dogma cache from {Zip}", _sde.ZipPath);
            var built = await Task.Run(() => DogmaData.Build(_sde.ZipPath, sde, ct), ct);
            await TryWriteCacheAsync(built, ct);
            return _data = ClientEffects.Patch(built);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task TryWriteCacheAsync(DogmaData data, CancellationToken ct)
    {
        var cache = CachePath;
        var tmp = $"{cache}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var gz = new GZipStream(file, CompressionLevel.Optimal))
                await JsonSerializer.SerializeAsync(gz, data, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            if (_sde.ZipStamp == data.Source)
                File.Move(tmp, cache, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Dogma cache not written");
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Invalidate() => _data = null;
}
