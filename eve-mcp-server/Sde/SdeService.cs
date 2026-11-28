using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace eve_mcp_server.Sde;

/// <summary>Where CCP's static data export (SDE, JSONL zip) lives. Bound from the "Sde" section.</summary>
public sealed class SdeOptions
{
    /// <summary>Folder holding sde.zip (download: developers.eveonline.com/static-data). Default %LOCALAPPDATA%\eve-mcp-server\sde.</summary>
    public string? Path { get; set; }

    public string Folder => string.IsNullOrWhiteSpace(Path)
        ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "eve-mcp-server", "sde")
        : Path;
}

public sealed record SdeType(string Name, long GroupId, bool Published, double? Volume);
public sealed record SdeGroup(string Name, long CategoryId);
public sealed record SdeReq(long SkillId, int Level);
public sealed record SdeSkill(int Rank, int Primary, int Secondary);
public sealed record SdeSystem(string Name, double Security, long RegionId, long ConstellationId);
public sealed record SdeAgent(long Id, string Name, long CorporationId, long LocationId, int Level, int DivisionId, int AgentTypeId, bool IsLocator);

/// <summary>The slice of the SDE the strategy tools need, small enough to load in a moment.</summary>
public sealed class SdeLite
{
    public int Build { get; set; }
    public Dictionary<long, SdeType> Types { get; set; } = [];
    public Dictionary<long, SdeGroup> Groups { get; set; } = [];
    public Dictionary<long, string> Categories { get; set; } = [];
    public Dictionary<long, List<SdeReq>> Requirements { get; set; } = [];
    public Dictionary<long, SdeSkill> Skills { get; set; } = [];
    public Dictionary<long, int> AlphaCaps { get; set; } = [];
    public Dictionary<long, SdeSystem> Systems { get; set; } = [];
    public Dictionary<long, List<long>> Gates { get; set; } = [];
    public Dictionary<long, long> StationSystem { get; set; } = [];
    public List<SdeAgent> Agents { get; set; } = [];
    public Dictionary<long, string> Divisions { get; set; } = [];
    public Dictionary<long, string> AgentTypes { get; set; } = [];
    public Dictionary<long, string> CorpNames { get; set; } = [];
    public Dictionary<long, long> CorpFaction { get; set; } = [];
    public Dictionary<long, string> RegionNames { get; set; } = [];

    [JsonIgnore] public Dictionary<string, long> TypeByName { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore] public Dictionary<string, long> SystemByName { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public void Index()
    {
        TypeByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, t) in Types.Where(kv => kv.Value.Published).OrderBy(kv => kv.Key))
            TypeByName.TryAdd(t.Name, id);
        SystemByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, s) in Systems)
            SystemByName.TryAdd(s.Name, id);
    }
}

/// <summary>
/// Loads the SDE subset, building sde-lite.json.gz from sde.zip on first use
/// (or when the zip is newer). Read-only; never downloads by itself.
/// </summary>
public sealed class SdeService
{
    // Dogma attribute IDs
    private const int PrimaryAttribute = 180, SecondaryAttribute = 181, SkillRank = 275;
    private static readonly (int Skill, int Level)[] RequiredSkillAttrs =
        [(182, 277), (183, 278), (184, 279), (1285, 1286), (1289, 1287), (1290, 1288)];

    private readonly SdeOptions _options;
    private readonly ILogger<SdeService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SdeLite? _data;

    public SdeService(SdeOptions options, ILogger<SdeService> logger)
    {
        _options = options;
        _logger = logger;
    }

    public string ZipPath => Path.Combine(_options.Folder, "sde.zip");
    private string LitePath => Path.Combine(_options.Folder, "sde-lite.json.gz");

    public async Task<SdeLite> GetAsync(CancellationToken ct = default)
    {
        if (_data is not null)
            return _data;
        await _lock.WaitAsync(ct);
        try
        {
            if (_data is not null)
                return _data;
            if (!File.Exists(ZipPath) && !File.Exists(LitePath))
                throw new ArgumentException(
                    $"EVE static data not found. Download https://developers.eveonline.com/static-data/eve-online-static-data-latest-jsonl.zip to {ZipPath}.");

            var fresh = File.Exists(LitePath) && (!File.Exists(ZipPath) || File.GetLastWriteTimeUtc(LitePath) >= File.GetLastWriteTimeUtc(ZipPath));
            var data = fresh ? await LoadLiteAsync(ct) : null;
            if (data is null)
            {
                data = await Task.Run(() => BuildFromZip(ct), ct);
                await SaveLiteAsync(data, ct);
            }
            data.Index();
            return _data = data;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<SdeLite?> LoadLiteAsync(CancellationToken ct)
    {
        try
        {
            await using var file = File.OpenRead(LitePath);
            await using var gz = new GZipStream(file, CompressionMode.Decompress);
            return await JsonSerializer.DeserializeAsync<SdeLite>(gz, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
        {
            _logger.LogWarning(ex, "SDE cache unreadable; rebuilding");
            return null;
        }
    }

    private async Task SaveLiteAsync(SdeLite data, CancellationToken ct)
    {
        var tmp = LitePath + ".tmp";
        await using (var file = File.Create(tmp))
        await using (var gz = new GZipStream(file, CompressionLevel.Optimal))
            await JsonSerializer.SerializeAsync(gz, data, cancellationToken: ct);
        File.Move(tmp, LitePath, overwrite: true);
    }

    internal static SdeLite BuildFromZip(string zipPath, CancellationToken ct)
    {
        var d = new SdeLite();
        using var zip = ZipFile.OpenRead(zipPath);

        IEnumerable<JsonElement> Rows(string name)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"{name} missing from the SDE zip.");
            using var reader = new StreamReader(entry.Open());
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (line.Length == 0)
                    continue;
                using var doc = JsonDocument.Parse(line);
                yield return doc.RootElement.Clone();
            }
        }

        static string En(JsonElement e, string prop)
            => e.TryGetProperty(prop, out var n)
                ? n.ValueKind == JsonValueKind.Object ? (n.TryGetProperty("en", out var en) ? en.GetString() ?? "" : "") : n.GetString() ?? ""
                : "";
        static long Key(JsonElement e) => e.GetProperty("_key").GetInt64();
        static long L(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
        static bool B(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;

        foreach (var r in Rows("_sde.jsonl"))
            d.Build = (int)L(r, "buildNumber");

        foreach (var r in Rows("categories.jsonl"))
            d.Categories[Key(r)] = En(r, "name");
        foreach (var r in Rows("groups.jsonl"))
            d.Groups[Key(r)] = new SdeGroup(En(r, "name"), L(r, "categoryID"));
        foreach (var r in Rows("types.jsonl"))
        {
            double? volume = r.TryGetProperty("volume", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
            d.Types[Key(r)] = new SdeType(En(r, "name"), L(r, "groupID"), B(r, "published"), volume);
        }

        foreach (var r in Rows("typeDogma.jsonl"))
        {
            if (!r.TryGetProperty("dogmaAttributes", out var attrs))
                continue;
            var values = new Dictionary<int, double>();
            foreach (var a in attrs.EnumerateArray())
                values[a.GetProperty("attributeID").GetInt32()] = a.GetProperty("value").GetDouble();

            var reqs = RequiredSkillAttrs
                .Where(p => values.ContainsKey(p.Skill) && values[p.Skill] > 0)
                .Select(p => new SdeReq((long)values[p.Skill], (int)values.GetValueOrDefault(p.Level, 1)))
                .ToList();
            var id = Key(r);
            if (reqs.Count > 0)
                d.Requirements[id] = reqs;
            if (values.TryGetValue(SkillRank, out var rank) && values.ContainsKey(PrimaryAttribute))
                d.Skills[id] = new SdeSkill((int)rank, (int)values[PrimaryAttribute], (int)values.GetValueOrDefault(SecondaryAttribute));
        }

        // All four Alpha grades are identical today; take the maximum per skill to be safe
        foreach (var r in Rows("cloneGrades.jsonl"))
            foreach (var s in r.GetProperty("skills").EnumerateArray())
            {
                var skill = s.GetProperty("typeID").GetInt64();
                var level = s.GetProperty("level").GetInt32();
                d.AlphaCaps[skill] = Math.Max(level, d.AlphaCaps.GetValueOrDefault(skill));
            }

        foreach (var r in Rows("mapRegions.jsonl"))
            d.RegionNames[Key(r)] = En(r, "name");
        foreach (var r in Rows("mapSolarSystems.jsonl"))
            d.Systems[Key(r)] = new SdeSystem(En(r, "name"), r.TryGetProperty("securityStatus", out var sec) ? sec.GetDouble() : 0,
                L(r, "regionID"), L(r, "constellationID"));
        foreach (var r in Rows("mapStargates.jsonl"))
        {
            var from = L(r, "solarSystemID");
            var to = r.GetProperty("destination").GetProperty("solarSystemID").GetInt64();
            if (!d.Gates.TryGetValue(from, out var list))
                d.Gates[from] = list = [];
            if (!list.Contains(to))
                list.Add(to);
        }
        foreach (var r in Rows("npcStations.jsonl"))
            d.StationSystem[Key(r)] = L(r, "solarSystemID");

        foreach (var r in Rows("npcCorporations.jsonl"))
        {
            d.CorpNames[Key(r)] = En(r, "name");
            if (L(r, "factionID") is > 0 and var f)
                d.CorpFaction[Key(r)] = f;
        }
        foreach (var r in Rows("npcCorporationDivisions.jsonl"))
            d.Divisions[Key(r)] = En(r, "name");
        foreach (var r in Rows("agentTypes.jsonl"))
            d.AgentTypes[Key(r)] = r.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        foreach (var r in Rows("npcCharacters.jsonl"))
        {
            if (!r.TryGetProperty("agent", out var a))
                continue;
            d.Agents.Add(new SdeAgent(Key(r), En(r, "name"), L(r, "corporationID"), L(r, "locationID"),
                (int)L(a, "level"), (int)L(a, "divisionID"), (int)L(a, "agentTypeID"), B(a, "isLocator")));
        }
        return d;
    }

    private SdeLite BuildFromZip(CancellationToken ct)
    {
        _logger.LogInformation("Building SDE cache from {Zip}", ZipPath);
        return BuildFromZip(ZipPath, ct);
    }
}
