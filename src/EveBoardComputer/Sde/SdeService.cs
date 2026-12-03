using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Sde;

/// <summary>Where CCP's static data export (SDE, JSONL zip) lives. Bound from the "Sde" section.</summary>
public sealed class SdeOptions
{
    /// <summary>Folder holding sde.zip (download: developers.eveonline.com/static-data). Default <see cref="DataPaths.Sde"/>.</summary>
    public string? Path { get; set; }

    public string Folder => string.IsNullOrWhiteSpace(Path) ? DataPaths.Sde : Path;
}

public sealed record SdeType(string Name, long GroupId, bool Published, double? Volume, double? PackagedVolume = null,
    long? MarketGroupId = null, string? AbyssFaction = null);
public sealed record SdeGroup(string Name, long CategoryId);
public sealed record SdeReq(long SkillId, int Level);
public sealed record SdeSkill(int Rank, int Primary, int Secondary);
public sealed record SdeSystem(string Name, double Security, long RegionId, long ConstellationId);
public sealed record SdeAgent(long Id, string Name, long CorporationId, long LocationId, int Level, int DivisionId, int AgentTypeId, bool IsLocator);
public sealed record SdeMission(string Name, string Kind, long? DungeonId, long? FactionId, long? CourierTypeId, long? CourierQuantity,
    string? Briefing, long? RewardTypeId, long? RewardQuantity, long? BonusTypeId, long? BonusQuantity, int? BonusSeconds,
    List<long>? MentionedFactions = null);
public sealed record SdeDungeon(string Name, long? FactionId, string? Description, List<long> AllowedShipLists);
public sealed record SdeTypeList(string Name, List<long> Types, List<long> Groups);
/// <summary>Skill → required level per certificate grade (basic, standard, improved, advanced, elite).</summary>
public sealed record SdeCertificate(string Name, Dictionary<long, int[]> Skills);
public sealed record SdeMaterial(long TypeId, long Quantity);
/// <summary>A wormhole type: code (e.g. "H296"), destination class, lifetime, mass limits.</summary>
public sealed record SdeWormhole(string Code, int TargetClass, double LifetimeHours, double TotalMass, double JumpMass, double MassRegen);
/// <summary>Manufacturing recipe: blueprint, inputs per run, output per run, seconds per run.</summary>
public sealed record SdeBlueprint(long BlueprintId, List<SdeMaterial> Materials, long ProductQuantity, int Seconds);

/// <summary>
/// The tools part of the SDE subset: what only some tools read (missions, agents, reprocessing,
/// manufacturing, masteries, ...). Cached in its own file and loaded on first use, so the board
/// computer's start-up reads only the core part. Reach it through <see cref="SdeLite"/>'s properties.
/// </summary>
public sealed class SdeToolsPart
{
    public int Version { get; set; }
    /// <summary>The <see cref="SdeLite.Source"/> it was built with: both parts must come from the same sde.zip.</summary>
    public string? Source { get; set; }
    public Dictionary<long, SdeMission> Missions { get; set; } = [];
    public Dictionary<long, SdeDungeon> Dungeons { get; set; } = [];
    public Dictionary<long, SdeTypeList> TypeLists { get; set; } = [];
    public Dictionary<long, List<List<long>>> Masteries { get; set; } = [];
    public Dictionary<long, SdeCertificate> Certificates { get; set; } = [];
    public Dictionary<long, int[]> ImplantBonuses { get; set; } = [];
    public Dictionary<long, List<SdeMaterial>> TypeMaterials { get; set; } = [];
    public Dictionary<long, int> PortionSizes { get; set; } = [];
    public Dictionary<long, SdeBlueprint> ManufacturedBy { get; set; } = [];
    public List<SdeAgent> Agents { get; set; } = [];
    public Dictionary<long, string> Divisions { get; set; } = [];
    public Dictionary<long, string> AgentTypes { get; set; } = [];
}

public sealed record SdeGatePosition(long Id, double X, double Y, double Z);

/// <summary>
/// The slice of the SDE the strategy tools need, small enough to load in a moment. Two parts: the
/// core (types, groups, categories, skills, map, stations, corporations, wormholes) loads with
/// <see cref="SdeService.GetAsync"/>; the tools part (<see cref="SdeToolsPart"/>) loads on the first
/// read of one of its properties. Callers see one object either way.
/// </summary>
public sealed class SdeLite
{
    /// <summary>Bump when the cached shape changes, so old caches rebuild.</summary>
    public const int CurrentVersion = 14;

    public int Version { get; set; }
    public int Build { get; set; }
    /// <summary>The stamp of the sde.zip this was built from (ties the two cache files together).</summary>
    public string? Source { get; set; }

    // ---- tools part (loaded on first use) ----

    private SdeToolsPart? _tools;
    private Func<SdeToolsPart>? _loadTools;
    private readonly object _toolsGate = new();

    /// <summary>Where the tools part comes from when first read (set by <see cref="SdeService"/>).</summary>
    internal void LoadToolsWith(Func<SdeToolsPart> loader) => _loadTools = loader;

    /// <summary>True once the tools part is in memory.</summary>
    [JsonIgnore] public bool ToolsLoaded => Volatile.Read(ref _tools) is not null;

    /// <summary>The tools part, loaded (or, built in memory, created empty) on first read.</summary>
    [JsonIgnore]
    public SdeToolsPart Tools
    {
        get
        {
            if (Volatile.Read(ref _tools) is { } t) return t;
            lock (_toolsGate)
            {
                if (_tools is null)
                {
                    Volatile.Write(ref _tools, _loadTools?.Invoke() ?? new SdeToolsPart { Version = Version, Source = Source });
                    _loadTools = null;
                }
                return _tools!;
            }
        }
        internal set => Volatile.Write(ref _tools, value);
    }

    [JsonIgnore] public Dictionary<long, SdeMission> Missions { get => Tools.Missions; set => Tools.Missions = value; }
    [JsonIgnore] public Dictionary<long, SdeDungeon> Dungeons { get => Tools.Dungeons; set => Tools.Dungeons = value; }
    [JsonIgnore] public Dictionary<long, SdeTypeList> TypeLists { get => Tools.TypeLists; set => Tools.TypeLists = value; }
    /// <summary>Ship → mastery level (0..4) → certificate IDs.</summary>
    [JsonIgnore] public Dictionary<long, List<List<long>>> Masteries { get => Tools.Masteries; set => Tools.Masteries = value; }
    [JsonIgnore] public Dictionary<long, SdeCertificate> Certificates { get => Tools.Certificates; set => Tools.Certificates = value; }
    /// <summary>Implant → attribute bonus [charisma, intelligence, memory, perception, willpower].</summary>
    [JsonIgnore] public Dictionary<long, int[]> ImplantBonuses { get => Tools.ImplantBonuses; set => Tools.ImplantBonuses = value; }
    /// <summary>Reprocessing output per portion.</summary>
    [JsonIgnore] public Dictionary<long, List<SdeMaterial>> TypeMaterials { get => Tools.TypeMaterials; set => Tools.TypeMaterials = value; }
    [JsonIgnore] public Dictionary<long, int> PortionSizes { get => Tools.PortionSizes; set => Tools.PortionSizes = value; }
    /// <summary>Product type → its manufacturing blueprint.</summary>
    [JsonIgnore] public Dictionary<long, SdeBlueprint> ManufacturedBy { get => Tools.ManufacturedBy; set => Tools.ManufacturedBy = value; }
    [JsonIgnore] public List<SdeAgent> Agents { get => Tools.Agents; set => Tools.Agents = value; }
    [JsonIgnore] public Dictionary<long, string> Divisions { get => Tools.Divisions; set => Tools.Divisions = value; }
    [JsonIgnore] public Dictionary<long, string> AgentTypes { get => Tools.AgentTypes; set => Tools.AgentTypes = value; }

    // ---- core part ----

    public Dictionary<long, SdeWormhole> Wormholes { get; set; } = [];
    /// <summary>Wormhole class per region / constellation (constellation wins). 1-6 C1-C6, 7 HS, 8 LS, 9 NS, 12 Thera, 13 shattered, 14-18 Drifter, 25 Pochven.</summary>
    public Dictionary<long, int> RegionWormholeClass { get; set; } = [];
    public Dictionary<long, int> ConstellationWormholeClass { get; set; } = [];
    public Dictionary<long, SdeType> Types { get; set; } = [];
    public Dictionary<long, SdeGroup> Groups { get; set; } = [];
    public Dictionary<long, string> Categories { get; set; } = [];
    public Dictionary<long, List<SdeReq>> Requirements { get; set; } = [];
    public Dictionary<long, SdeSkill> Skills { get; set; } = [];
    public Dictionary<long, int> AlphaCaps { get; set; } = [];
    public Dictionary<string, List<SdeReq>> StartingSkills { get; set; } = [];
    public Dictionary<long, SdeSystem> Systems { get; set; } = [];
    public Dictionary<long, List<long>> Gates { get; set; } = [];
    /// <summary>Stargate → the system it leads to (gate names such as "the Amamake gate").</summary>
    public Dictionary<long, long> GateDestinations { get; set; } = [];
    public Dictionary<long, List<SdeGatePosition>> GatePositions { get; set; } = [];
    public Dictionary<long, long> StationSystem { get; set; } = [];
    public Dictionary<long, string> CorpNames { get; set; } = [];
    public Dictionary<long, long> CorpFaction { get; set; } = [];
    public Dictionary<long, string> RegionNames { get; set; } = [];

    [JsonIgnore] public Dictionary<string, long> TypeByName { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore] internal Dictionary<string, string> AbyssFactionByName { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore] public Dictionary<string, long> SystemByName { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore] internal ILookup<long, long> SystemsByConstellation { get; private set; } = Array.Empty<long>().ToLookup(id => id);

    /// <summary>"the Amamake gate" for a stargate, or null when the gate or its destination is unknown.</summary>
    public string? GateName(long stargateId)
        => GateDestinations.TryGetValue(stargateId, out var to) && Systems.GetValueOrDefault(to)?.Name is { } name
            ? $"the {name} gate"
            : null;

    public void Index()
    {
        TypeByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, t) in Types.Where(kv => kv.Value.Published).OrderBy(kv => kv.Key))
            TypeByName.TryAdd(t.Name, id);
        AbyssFactionByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var type in Types.Values)
            if (type.AbyssFaction is { } faction) AbyssFactionByName.TryAdd(type.Name, faction);
        SystemByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, s) in Systems)
            SystemByName.TryAdd(s.Name, id);
        SystemsByConstellation = Systems.Where(pair => pair.Value.ConstellationId > 0)
            .ToLookup(pair => pair.Value.ConstellationId, pair => pair.Key);
    }
}

internal sealed class SdeGenerationChangedException() : IOException("The requested SDE generation is no longer available.") { }

/// <summary>
/// Loads the SDE subset, building its core and generation-specific tools caches from sde.zip on
/// first use (or when the zip is newer). Only the core file is read up front; the tools file is read
/// when a caller first touches a tools property. The MCP host can request a download when data is missing.
/// </summary>
public sealed class SdeService
{
    private const string ArchiveName = "sde.zip";

    // Dogma attribute IDs
    private const int PrimaryAttribute = 180, SecondaryAttribute = 181, SkillRank = 275;
    private static readonly (int Skill, int Level)[] RequiredSkillAttrs =
        [(182, 277), (183, 278), (184, 279), (1285, 1286), (1289, 1287), (1290, 1288)];

    private readonly SdeOptions _options;
    private readonly ILogger<SdeService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile SdeLite? _data;
    private readonly object _publication = new();
    private int _revision;

    internal Action? StartMissingDownload { get; init; }

    public SdeService(SdeOptions options, ILogger<SdeService> logger)
    {
        _options = options;
        _logger = logger;
        CleanRetiredArchives();
    }

    public string ZipPath => Path.Combine(_options.Folder, ArchiveName);

    private string CorePath => Path.Combine(_options.Folder, "sde-core.json.gz");

    // A newer snapshot can replace the core cache while older readers are still using their own tools generation.
    private string ToolsPath(string source)
        => Path.Combine(_options.Folder, $"sde-tools-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))}.json.gz");

    private static readonly string[] RequiredTables =
    [
        "_sde", "categories", "groups", "types", "typeDogma", "dogmaAttributes", "dogmaEffects", "cloneGrades", "races",
        "mapRegions", "mapConstellations", "mapSolarSystems", "mapStargates", "npcStations", "npcCorporations",
        "npcCorporationDivisions", "agentTypes", "typeLists", "dungeons", "missions", "typeMaterials",
        "blueprints", "certificates", "masteries", "npcCharacters", "epicArcs"
    ];

    internal bool HasArchive
    {
        get
        {
            try
            {
                using var archive = OpenArchive(ZipPath);
                using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
                ValidateArchive(zip);
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private static void ValidateArchive(ZipArchive zip)
    {
        var entries = zip.Entries.ToLookup(e => e.FullName, StringComparer.Ordinal);
        foreach (var table in RequiredTables)
            if (entries[table + ".jsonl"].Count() != 1)
                throw new InvalidDataException($"Missing or duplicated SDE table: {table}.");
    }

    internal static bool IsInvalidArchive(Exception ex)
        => ex is InvalidDataException or JsonException or FormatException or InvalidOperationException
            or KeyNotFoundException or OverflowException;

    /// <summary>How often the zip's stamp is compared (another process may have updated it; lookups are frequent).</summary>
    internal static readonly TimeSpan StampCheckInterval = TimeSpan.FromSeconds(30);

    private long _stampCheckedAt = long.MinValue;

    /// <summary>Raised when the loaded data is dropped (an update here, or the zip replaced by another process).</summary>
    public event Action? Invalidated;

    /// <summary>The stamp of sde.zip (size and time), null when it is not there.</summary>
    public string? ZipStamp => FileStamp.Of(ZipPath);

    internal int? LoadedBuild => _data?.Build;

    internal int? ReadInstalledBuild()
    {
        try
        {
            using var file = OpenArchive(ZipPath);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            var entry = zip.GetEntry("_sde.jsonl");
            if (entry is null) return null;
            using var reader = new StreamReader(entry.Open());
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var row = JsonDocument.Parse(line);
                if (row.RootElement.TryGetProperty("buildNumber", out var build) && build.TryGetInt32(out var number))
                    return number;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public Task<SdeLite> GetAsync(CancellationToken ct = default) => GetAsync(ct, checkSource: false);

    internal Task<SdeLite> GetCurrentAsync(CancellationToken ct) => GetAsync(ct, checkSource: true);

    private async Task<SdeLite> GetAsync(CancellationToken ct, bool checkSource)
    {
        if (_data is { } cached && ((!checkSource && !StampCheckDue()) || !SourceChanged(cached)))
            return cached;
        await _lock.WaitAsync(ct);
        try
        {
            if (_data is { } current)
            {
                if (!SourceChanged(current)) return current;
                _logger.LogInformation("CCP static data was updated; reloading");
                Invalidate();
            }
            var revision = Volatile.Read(ref _revision);
            var data = await Task.Run(() => LoadCore(ct), ct);
            data.Index();
            lock (_publication)
                if (_revision == revision)
                    _data = data;
            return data;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static void VerifyCore(SdeLite data)
    {
        if (data.Build <= 0 || data.Types.Count == 0 || data.Groups.Count == 0 || data.Categories.Count == 0 || data.Systems.Count == 0)
            throw new InvalidDataException("The SDE is missing core data.");
    }

    /// <summary>Build both caches in staging before replacing the installed archive.</summary>
    internal async Task InstallStagedAsync(string archive, CancellationToken ct)
    {
        var stagedCore = archive + ".core.gz";
        var stagedTools = archive + ".tools.gz";
        try
        {
            var data = await Task.Run(() =>
            {
                if (FileStamp.Of(archive) == ZipStamp)
                    File.SetLastWriteTimeUtc(archive, File.GetLastWriteTimeUtc(archive).AddSeconds(1));
                using var file = OpenArchive(archive);
                var next = BuildFromArchive(file, FileStamp.OfOpenFile(file), ct, validate: true);
                VerifyCore(next);
                next.Index();
                Write(stagedTools, next.Tools);
                ct.ThrowIfCancellationRequested();
                Write(stagedCore, next);
                return next;
            }, ct);

            await _lock.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var source = data.Source!;
                var toolsPath = ToolsPath(source);
                // Publish the new generation's tools without touching the installed generation's files.
                File.Move(stagedTools, toolsPath, overwrite: true);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    ReplaceArchive(archive);
                }
                catch
                {
                    if (ZipStamp != source) DeleteBestEffort(toolsPath);
                    throw;
                }

                // The validated archive and matching tools are in place. A locked core cache can be
                // rebuilt from this archive because its previous source stamp will no longer match.
                try
                {
                    if (ZipStamp == source) File.Move(stagedCore, CorePath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "SDE core cache could not be replaced; it will rebuild from the new archive");
                }
                lock (_publication)
                {
                    _revision++;
                    _data = data;
                }
            }
            finally { _lock.Release(); }

            Invalidated?.Invoke();
        }
        finally
        {
            DeleteBestEffort(stagedCore);
            DeleteBestEffort(stagedTools);
        }
    }

    private void ReplaceArchive(string archive)
    {
        var installed = ZipPath;
        if (!OperatingSystem.IsWindows())
        {
            File.Move(archive, installed, overwrite: true);
            return;
        }

        // Windows can rename an open archive with delete sharing, but cannot overwrite it.
        string? retired = null;
        if (File.Exists(installed))
        {
            retired = $"{installed}.{Guid.NewGuid():N}.old";
            File.Move(installed, retired);
        }

        try { File.Move(archive, installed); }
        catch
        {
            if (retired is not null)
            {
                try { File.Move(retired, installed); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not restore the previous SDE archive from {Archive}", retired);
                }
            }
            throw;
        }

        if (retired is not null) DeleteBestEffort(retired);
    }

    private void CleanRetiredArchives()
    {
        try
        {
            if (!Directory.Exists(_options.Folder)) return;
            var prefix = ArchiveName + ".";
            // Snapshot the retired archives before checking for the live archive.
            var retired = Directory.GetFiles(_options.Folder, $"{prefix}*.old")
                .Where(path =>
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    return name.StartsWith(prefix, StringComparison.Ordinal)
                        && Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);
                }).ToArray();
            if (!File.Exists(ZipPath) && retired.MaxBy(File.GetLastWriteTimeUtc) is { } newest)
                File.Move(newest, ZipPath);
            foreach (var path in retired)
                DeleteBestEffort(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not clean retired SDE archives");
        }
    }

    private static void DeleteBestEffort(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private bool SourceChanged(SdeLite data) => ZipStamp is { } stamp && stamp != data.Source;

    internal static FileStream OpenArchive(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private SdeLite LoadCore(CancellationToken ct)
    {
        var source = ZipStamp;
        var core = File.Exists(CorePath) ? Load<SdeLite>(CorePath, ct) : null;
        if (core is { Version: SdeLite.CurrentVersion, Source: { } coreSource }
            && (source is null || source == coreSource) && File.Exists(ToolsPath(coreSource)))
        {
            core.LoadToolsWith(() => LoadTools(core, coreSource));
            return core;
        }

        if (source is null)
            throw new ArgumentException(MissingDataMessage($"EVE static data not found. Download https://developers.eveonline.com/static-data/eve-online-static-data-latest-jsonl.zip to {ZipPath}."));
        _logger.LogInformation("Building SDE cache from {Zip}", ZipPath);
        var data = BuildFromZip(ZipPath, ct);
        Save(data, data.Source!);
        return data;
    }

    internal string MissingDataMessage(string fallback)
    {
        if (StartMissingDownload is not { } start) return fallback;
        start();
        return "EVE static data is missing. The download has started. Retry shortly.";
    }

    private SdeToolsPart LoadTools(SdeLite core, string source)
    {
        var path = ToolsPath(source);
        if (File.Exists(path) && Load<SdeToolsPart>(path, default) is { Version: SdeLite.CurrentVersion } tools && tools.Source == source)
            return tools;

        _logger.LogWarning("SDE tools cache missing or out of step with the core; rebuilding");
        try
        {
            var full = BuildFromZip(ZipPath, default, source);
            Save(full, source);
            return full.Tools;
        }
        catch (Exception ex) when (ex is SdeGenerationChangedException or FileNotFoundException or DirectoryNotFoundException)
        {
            Invalidate(core);
            throw new SdeGenerationChangedException();
        }
    }

    private T? Load<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            using var file = File.OpenRead(path);
            using var gz = new GZipStream(file, CompressionMode.Decompress);
            using var buffered = new BufferedStream(gz, 1 << 16);
            ct.ThrowIfCancellationRequested();
            return JsonSerializer.Deserialize<T>(buffered);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
        {
            _logger.LogWarning(ex, "SDE cache {File} unreadable; rebuilding", Path.GetFileName(path));
            return null;
        }
    }

    /// <summary>Write both cache files: the tools part first, so a core file never names a tools part that is not there yet.</summary>
    private void Save(SdeLite data, string source)
    {
        try
        {
            Write(ToolsPath(source), data.Tools);
            if (ZipStamp == source) Write(CorePath, data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: another builder (the tray and the MCP process, parallel tests) may be replacing the
            // same file right now; the data in memory is complete either way, and the next start reads theirs
            _logger.LogWarning("SDE cache not written: {Message}", ex.Message);
        }
    }

    private static void Write<T>(string path, T value)
    {
        // Unique per writer: the tray, the MCP process (and parallel tests) may build at once
        var tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = File.Create(tmp))
            using (var gz = new GZipStream(file, CompressionLevel.Optimal))
                JsonSerializer.Serialize(gz, value);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static SdeLite BuildFromZip(string zipPath, CancellationToken ct, string? expectedSource = null)
    {
        using var archive = OpenArchive(zipPath);
        var source = FileStamp.OfOpenFile(archive);
        if (expectedSource is not null && expectedSource != source) throw new SdeGenerationChangedException();
        return BuildFromArchive(archive, source, ct);
    }

    private static SdeLite BuildFromArchive(FileStream archive, string source, CancellationToken ct, bool validate = false)
    {
        var d = new SdeLite { Version = SdeLite.CurrentVersion, Source = source };
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        if (validate) ValidateArchive(zip);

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
            var packaged = SdeTables.Double(r, "packagedVolume");
            var name = En(r, "name");
            var group = L(r, "groupID");
            d.Types[Key(r)] = new SdeType(name, group, B(r, "published"), volume, packaged,
                L(r, "marketGroupID") is > 0 and var marketGroup ? marketGroup : null,
                group is 1982 or 1997 ? AbyssFaction(name, group, L(r, "factionID")) : null);
            if (L(r, "portionSize") is > 1 and var portion)
                d.PortionSizes[Key(r)] = (int)portion;
        }

        var wormholeValues = new Dictionary<long, Dictionary<int, double>>();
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
            // An empty row for usable equipment records that its dogma has no skill requirements.
            var category = d.Types.TryGetValue(id, out var type) && type.Published ? d.Groups.GetValueOrDefault(type.GroupId)?.CategoryId : null;
            if (reqs.Count > 0 || category is 6 or 7 or 8 or 18 or 20)
                d.Requirements[id] = reqs;
            // Wormhole types (group 988): destination class 1381, lifetime 1382 (min), mass 1383, regen 1384, jump mass 1385
            if (d.Types.TryGetValue(id, out var wt) && wt.GroupId == 988)
                wormholeValues[id] = values;
            int[] bonus = [(int)values.GetValueOrDefault(175), (int)values.GetValueOrDefault(176), (int)values.GetValueOrDefault(177),
                (int)values.GetValueOrDefault(178), (int)values.GetValueOrDefault(179)];
            if (bonus.Any(b => b != 0))
                d.ImplantBonuses[id] = bonus;
            if (values.TryGetValue(SkillRank, out var rank) && values.ContainsKey(PrimaryAttribute))
                d.Skills[id] = new SdeSkill((int)rank, (int)values[PrimaryAttribute], (int)values.GetValueOrDefault(SecondaryAttribute));
        }

        // Wormhole types (group 988): destination class 1381, lifetime 1382 (min), mass 1383, regen 1384, jump mass 1385.
        // Some (K162, the exit side) have no dogma row at all: their destination is unknown (0).
        foreach (var (id, t) in d.Types.Where(kv => kv.Value.GroupId == 988 && kv.Value.Name.StartsWith("Wormhole ")))
        {
            var v = wormholeValues.GetValueOrDefault(id) ?? [];
            d.Wormholes[id] = new SdeWormhole(t.Name.Replace("Wormhole ", ""), (int)v.GetValueOrDefault(1381),
                v.GetValueOrDefault(1382) / 60.0, v.GetValueOrDefault(1383), v.GetValueOrDefault(1385), v.GetValueOrDefault(1384));
        }

        // All four Alpha grades are identical today; take the maximum per skill to be safe
        foreach (var r in Rows("cloneGrades.jsonl"))
            foreach (var s in r.GetProperty("skills").EnumerateArray())
            {
                var skill = s.GetProperty("typeID").GetInt64();
                var level = s.GetProperty("level").GetInt32();
                d.AlphaCaps[skill] = Math.Max(level, d.AlphaCaps.GetValueOrDefault(skill));
            }

        foreach (var r in Rows("races.jsonl"))
            if (r.TryGetProperty("skills", out var skills))
                d.StartingSkills.Add(En(r, "name"), skills.EnumerateArray()
                    .Select(s => new SdeReq(Key(s), s.GetProperty("_value").GetInt32()))
                    .ToList());

        foreach (var r in Rows("mapRegions.jsonl"))
        {
            d.RegionNames[Key(r)] = En(r, "name");
            if (L(r, "wormholeClassID") is > 0 and var wc)
                d.RegionWormholeClass[Key(r)] = (int)wc;
        }
        foreach (var r in Rows("mapConstellations.jsonl"))
            if (L(r, "wormholeClassID") is > 0 and var wc)
                d.ConstellationWormholeClass[Key(r)] = (int)wc;
        foreach (var r in Rows("mapSolarSystems.jsonl"))
            d.Systems[Key(r)] = new SdeSystem(En(r, "name"), r.TryGetProperty("securityStatus", out var sec) ? sec.GetDouble() : 0,
                L(r, "regionID"), L(r, "constellationID"));
        foreach (var r in Rows("mapStargates.jsonl"))
        {
            var from = L(r, "solarSystemID");
            var to = r.GetProperty("destination").GetProperty("solarSystemID").GetInt64();
            var id = Key(r);
            d.GateDestinations[id] = to;
            if (r.TryGetProperty("position", out var position))
            {
                if (!d.GatePositions.TryGetValue(from, out var positions))
                    d.GatePositions[from] = positions = [];
                positions.Add(new(id, position.GetProperty("x").GetDouble(),
                    position.GetProperty("y").GetDouble(), position.GetProperty("z").GetDouble()));
            }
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
        foreach (var r in Rows("typeLists.jsonl"))
        {
            static List<long> Ids(JsonElement e, string p) => e.TryGetProperty(p, out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(x => x.GetInt64()).ToList() : [];
            d.TypeLists[Key(r)] = new SdeTypeList(r.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                Ids(r, "includedTypeIDs"), Ids(r, "includedGroupIDs"));
        }
        foreach (var r in Rows("dungeons.jsonl"))
        {
            var allowed = r.TryGetProperty("allowedShipsList", out var al) && al.ValueKind == JsonValueKind.Array
                ? al.EnumerateArray().Select(x => x.GetInt64()).ToList() : [];
            var desc = Clean(En(r, "description"), 500);
            d.Dungeons[Key(r)] = new SdeDungeon(En(r, "name"), L(r, "factionID") is > 0 and var f ? f : null,
                desc.Length > 0 ? desc : null, allowed);
        }
        foreach (var r in Rows("missions.jsonl"))
        {
            string? briefing = null;
            var allText = new System.Text.StringBuilder();
            if (r.TryGetProperty("messages", out var msgs))
                foreach (var m in msgs.EnumerateArray())
                {
                    var en = m.TryGetProperty("en", out var e) ? e.GetString() ?? "" : "";
                    allText.Append(en).Append(' ');
                    if (m.TryGetProperty("_key", out var k) && k.GetString() == "messages.mission.briefing")
                        briefing = Clean(en, 700);
                }
            // Many mission sites are missing from dungeons.jsonl: infer the enemy from the mission's own texts
            var mentioned = FactionKeywords.Where(f => allText.ToString().Contains(f.Keyword, StringComparison.OrdinalIgnoreCase))
                .Select(f => f.FactionId).Distinct().ToList();
            long? dungeon = null, courierType = null, courierQty = null, rewardType = null, rewardQty = null, bonusType = null, bonusQty = null;
            int? bonusSeconds = null;
            var kind = "other";
            if (r.TryGetProperty("killMission", out var km)) { kind = "kill"; dungeon = L(km, "dungeonID") is > 0 and var dg ? dg : null; }
            if (r.TryGetProperty("courierMission", out var cm)) { kind = "courier"; courierType = L(cm, "objectiveTypeID"); courierQty = L(cm, "objectiveQuantity"); }
            if (r.TryGetProperty("missionRewards", out var mr))
            {
                if (mr.TryGetProperty("reward", out var rw)) { rewardType = L(rw, "rewardTypeID"); rewardQty = L(rw, "rewardQuantity"); }
                if (mr.TryGetProperty("bonusReward", out var br)) { bonusType = L(br, "rewardTypeID"); bonusQty = L(br, "rewardQuantity"); }
                if (L(mr, "bonusTimeInterval") is > 0 and var bt) bonusSeconds = (int)bt;
            }
            d.Missions[Key(r)] = new SdeMission(En(r, "name"), kind, dungeon, L(r, "factionID") is > 0 and var mf ? mf : null,
                courierType, courierQty, briefing, rewardType, rewardQty, bonusType, bonusQty, bonusSeconds,
                mentioned.Count > 0 ? mentioned : null);
        }
        foreach (var r in Rows("typeMaterials.jsonl"))
            if (r.TryGetProperty("materials", out var mats))
                d.TypeMaterials[Key(r)] = mats.EnumerateArray().Select(m => new SdeMaterial(L(m, "materialTypeID"), L(m, "quantity"))).ToList();
        foreach (var r in Rows("blueprints.jsonl"))
        {
            if (!r.TryGetProperty("activities", out var act) || !act.TryGetProperty("manufacturing", out var mf)
                || !mf.TryGetProperty("products", out var products))
                continue;
            var mats = mf.TryGetProperty("materials", out var mm)
                ? mm.EnumerateArray().Select(m => new SdeMaterial(L(m, "typeID"), L(m, "quantity"))).ToList() : [];
            foreach (var prod in products.EnumerateArray())
                d.ManufacturedBy.TryAdd(L(prod, "typeID"), new SdeBlueprint(Key(r), mats, L(prod, "quantity"), (int)L(mf, "time")));
        }
        foreach (var r in Rows("certificates.jsonl"))
        {
            var skills = new Dictionary<long, int[]>();
            if (r.TryGetProperty("skillTypes", out var st))
                foreach (var s in st.EnumerateArray())
                    skills[s.GetProperty("_key").GetInt64()] =
                        new[] { "basic", "standard", "improved", "advanced", "elite" }.Select(g => (int)L(s, g)).ToArray();
            d.Certificates[Key(r)] = new SdeCertificate(En(r, "name"), skills);
        }
        foreach (var r in Rows("masteries.jsonl"))
            d.Masteries[Key(r)] = r.GetProperty("_value").EnumerateArray()
                .OrderBy(l => l.GetProperty("_key").GetInt32())
                .Select(l => l.GetProperty("_value").EnumerateArray().Select(c => c.GetInt64()).ToList())
                .ToList();

        foreach (var r in Rows("npcCharacters.jsonl"))
        {
            if (!r.TryGetProperty("agent", out var a))
                continue;
            d.Agents.Add(new SdeAgent(Key(r), En(r, "name"), L(r, "corporationID"), L(r, "locationID"),
                (int)L(a, "level"), (int)L(a, "divisionID"), (int)L(a, "agentTypeID"), B(a, "isLocator")));
        }
        return d;
    }

    // CCP leaves factionID unset on some Abyssal entities. Resolve their variants within the
    // entity groups using the SDE type families (including Unknown-faction Sleeper types).
    private static string? AbyssFaction(string name, long group, long faction) => faction switch
    {
        500024 => "Drifters",
        500025 => "Rogue Drones",
        500026 => "Triglavian Collective",
        500027 => "EDENCOM",
        500021 when name.StartsWith("Ephialtes ", StringComparison.Ordinal) => "Sleepers",
        _ when group == 1997 || name.EndsWith(" Abyssal Overmind", StringComparison.Ordinal) => "Rogue Drones",
        _ when name.StartsWith("Devoted ", StringComparison.Ordinal) => "Sansha",
        _ when name.Contains("Lucifer ", StringComparison.Ordinal) => "Angel Cartel",
        _ when name.EndsWith(" Disparu Troop", StringComparison.Ordinal) => "CONCORD",
        _ when name.StartsWith("Drifter ", StringComparison.Ordinal) => "Drifters",
        _ when name.StartsWith("Lucid ", StringComparison.Ordinal) || name.StartsWith("Awoken ", StringComparison.Ordinal) => "Sleepers",
        _ when new[] { " Damavik", " Vedmak", " Kikimora", " Rodiva", " Drekavac", " Leshak" }
            .Any(hull => name.EndsWith(hull, StringComparison.Ordinal)) => "Triglavian Collective",
        _ => null
    };

    private static readonly (string Keyword, long FactionId)[] FactionKeywords =
    [
        ("Gurista", 500010), ("Serpentis", 500020), ("Blood Raider", 500012), ("Sansha", 500019),
        ("Angel Cartel", 500011), ("Angels", 500011), ("Mordu", 500018),
    ];

    private static string Clean(string html, int max)
    {
        var text = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]*>", " "));
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length > max ? text[..max] + "…" : text;
    }

    /// <summary>The data if it is already loaded, without waiting or loading it (null otherwise).</summary>
    public SdeLite? Loaded => _data;

    /// <summary>Drop the loaded data so the next call reloads (after an SDE update); everything built on it resets too.</summary>
    public void Invalidate() => Invalidate(null);

    private void Invalidate(SdeLite? expected)
    {
        lock (_publication)
        {
            if (expected is not null && !ReferenceEquals(_data, expected)) return;
            _data = null;
            _revision++;
        }
        Invalidated?.Invoke();
    }

    private bool StampCheckDue()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _stampCheckedAt);
        if (last != long.MinValue && now - last < (long)StampCheckInterval.TotalMilliseconds) return false;
        return Interlocked.CompareExchange(ref _stampCheckedAt, now, last) == last;
    }
}
