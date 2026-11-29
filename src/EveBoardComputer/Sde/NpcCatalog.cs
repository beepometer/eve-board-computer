using System.IO.Compression;
using System.Text.Json;

namespace EveBoardComputer.Sde;

/// <summary>What an NPC does, from CCP's static data (flight assistant phase C).</summary>
/// <param name="Damage">Damage per second by type: EM, thermal, kinetic, explosive (turrets + missiles).</param>
/// <param name="Hp">Raw hit points: shield, armor, hull.</param>
/// <param name="Resonance">Per layer (shield, armor, hull) and type (EM, thermal, kinetic, explosive): 1 − resist.</param>
public sealed record NpcInfo(long TypeId, string Name, string Group, double[] Damage, double Range, double Orbit, double Speed,
    double Signature, double[] Hp, double[][] Resonance, bool Scram, bool Web, bool Neut, bool Jam, double Bounty)
{
    public double Dps => Damage.Sum();

    /// <summary>Effective HP against a damage mix (fractions summing to 1).</summary>
    public double Ehp(double[] mix)
    {
        double total = 0;
        for (var layer = 0; layer < 3; layer++)
        {
            var reso = Enumerable.Range(0, 4).Sum(i => mix[i] * Resonance[layer][i]);
            total += reso > 0 ? Hp[layer] / reso : Hp[layer];
        }
        return total;
    }

    /// <summary>"scrams, webs" for speech.</summary>
    public string Ewar => string.Join(", ", new[] { Scram ? "scrams" : null, Web ? "webs" : null, Neut ? "neuts" : null, Jam ? "jams" : null }.Where(x => x is not null));
}

/// <summary>
/// Every NPC (category 11) in CCP's static data, reduced to the numbers the flight assistant
/// needs, built once per static-data version (a few seconds of reading) and kept as a small
/// file next to the SDE so lookups by name are instant during a fight.
/// </summary>
public sealed class NpcCatalog
{
    public const int Version = 1;
    public int CatalogVersion { get; set; }
    public DateTime Built { get; set; }
    public Dictionary<string, NpcInfo> ByName { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public NpcInfo? Find(string name) => ByName.GetValueOrDefault(name.Trim());

    private const int Hp = 9, SpeedFactor = 20, MaxVelocity = 37, RateOfFire = 51, MaxRange = 54, DamageMultiplier = 64,
        WarpScrambleStrength = 105, MissileDamageMultiplier = 212, EntityAttackRange = 247, ShieldCapacity = 263, ArmorHp = 265,
        EntityFlyRange = 416, Bounty = 481, MissileLaunchDuration = 506, MissileType = 507, WebRange = 514, Signature = 552, TargetJam = 928;
    private static readonly int[] DamageAttrs = [114, 118, 117, 116];             // EM, thermal, kinetic, explosive
    private static readonly int[][] ResonanceAttrs = [[271, 274, 273, 272], [267, 270, 269, 268], [113, 110, 109, 111]];

    public static NpcCatalog Load(string cachePath, string zipPath)
    {
        try
        {
            if (File.Exists(cachePath) && File.GetLastWriteTimeUtc(cachePath) >= File.GetLastWriteTimeUtc(zipPath))
            {
                using var gz = new GZipStream(File.OpenRead(cachePath), CompressionMode.Decompress);
                var c = JsonSerializer.Deserialize<NpcCatalog>(gz);
                if (c?.CatalogVersion == Version)
                {
                    c.ByName = new Dictionary<string, NpcInfo>(c.ByName, StringComparer.OrdinalIgnoreCase);
                    return c;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException) { }
        var built = Build(zipPath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            using var gz = new GZipStream(File.Create(cachePath), CompressionLevel.Optimal);
            JsonSerializer.Serialize(gz, built);
        }
        catch (IOException) { }
        return built;
    }

    public static NpcCatalog Build(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        IEnumerable<JsonElement> Rows(string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open());
            while (reader.ReadLine() is { } line)
                if (line.Length > 0)
                {
                    using var doc = JsonDocument.Parse(line);
                    yield return doc.RootElement.Clone();
                }
        }

        var groups = Rows("groups.jsonl").ToDictionary(r => r.GetProperty("_key").GetInt64(),
            r => (Name: r.GetProperty("name").GetProperty("en").GetString() ?? "", Category: r.TryGetProperty("categoryID", out var c) ? c.GetInt64() : 0));
        var npcs = new Dictionary<long, (string Name, string Group)>();
        var allTypes = new HashSet<long>();
        foreach (var t in Rows("types.jsonl"))
        {
            var id = t.GetProperty("_key").GetInt64();
            allTypes.Add(id);
            if (!t.TryGetProperty("groupID", out var g) || !groups.TryGetValue(g.GetInt64(), out var grp) || grp.Category != 11) continue;
            if (t.TryGetProperty("name", out var n) && n.TryGetProperty("en", out var en) && en.GetString() is { Length: > 0 } name)
                npcs[id] = (name, grp.Name);
        }
        var effects = Rows("dogmaEffects.jsonl").ToDictionary(r => r.GetProperty("_key").GetInt32(), r => r.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");

        // NPC attributes and effects, plus every missile's damage (NPCs fire real missile types)
        var attrs = new Dictionary<long, Dictionary<int, double>>();
        var npcEffects = new Dictionary<long, HashSet<string>>();
        foreach (var r in Rows("typeDogma.jsonl"))
        {
            var id = r.GetProperty("_key").GetInt64();
            var a = r.TryGetProperty("dogmaAttributes", out var da)
                ? da.EnumerateArray().ToDictionary(x => x.GetProperty("attributeID").GetInt32(), x => x.GetProperty("value").GetDouble())
                : [];
            if (npcs.ContainsKey(id))
            {
                attrs[id] = a;
                npcEffects[id] = r.TryGetProperty("dogmaEffects", out var de)
                    ? de.EnumerateArray().Select(e => effects.GetValueOrDefault(e.GetProperty("effectID").GetInt32(), "")).ToHashSet()
                    : [];
            }
            else if (DamageAttrs.Any(a.ContainsKey))
                attrs[id] = a; // possibly a missile an NPC launches
        }

        var catalog = new NpcCatalog { CatalogVersion = Version, Built = DateTime.UtcNow };
        foreach (var (id, (name, group)) in npcs)
        {
            if (!attrs.TryGetValue(id, out var a)) continue;
            double A(int k) => a.GetValueOrDefault(k);
            var fx = npcEffects.GetValueOrDefault(id) ?? [];
            var damage = new double[4];
            // Turrets: damage × multiplier per cycle
            if (fx.Contains("targetAttack") && A(RateOfFire) > 0)
                for (var i = 0; i < 4; i++)
                    damage[i] += A(DamageAttrs[i]) * Math.Max(1, A(DamageMultiplier)) / (A(RateOfFire) / 1000);
            // Missiles: the launched missile's damage × the NPC's missile multiplier per launch
            if (fx.Contains("missileLaunchingForEntity") && A(MissileType) > 0 && A(MissileLaunchDuration) > 0
                && attrs.TryGetValue((long)A(MissileType), out var missile))
                for (var i = 0; i < 4; i++)
                    damage[i] += missile.GetValueOrDefault(DamageAttrs[i]) * Math.Max(1, A(MissileDamageMultiplier)) / (A(MissileLaunchDuration) / 1000);
            var reso = ResonanceAttrs.Select(layer => layer.Select(k => a.TryGetValue(k, out var v) ? v : 1.0).ToArray()).ToArray();
            catalog.ByName.TryAdd(name, new NpcInfo(id, name, group, damage.Select(d => Math.Round(d, 2)).ToArray(),
                Math.Max(A(MaxRange), A(EntityAttackRange)), A(EntityFlyRange), A(MaxVelocity), A(Signature),
                [A(ShieldCapacity), A(ArmorHp), A(Hp)], reso,
                Scram: A(WarpScrambleStrength) > 0 || fx.Any(e => e.Contains("WarpScramble", StringComparison.OrdinalIgnoreCase) || e == "warpScrambleForEntity"),
                Web: A(WebRange) > 0 && A(SpeedFactor) < 0 || fx.Any(e => e.Contains("Webifier", StringComparison.OrdinalIgnoreCase) || e == "modifyTargetSpeed2"),
                Neut: fx.Any(e => e.Contains("EnergyNeutralizer", StringComparison.OrdinalIgnoreCase)),
                Jam: A(TargetJam) > 0 || fx.Any(e => e.Contains("ECM", StringComparison.Ordinal)),
                A(Bounty)));
        }
        return catalog;
    }
}

/// <summary>
/// The one NPC catalog of the process, shared by the fight assistant and the mission planner: built from
/// sde.zip (cached next to it), rebuilt when the zip is replaced or the static data is updated.
/// </summary>
public sealed class NpcCatalogStore : IStaticDataCache
{
    private static NpcCatalogStore? _shared;
    private readonly Func<string> _zipPath;
    private readonly StampedCache<NpcCatalog> _cache;

    public NpcCatalogStore(SdeService sde) : this(() => sde.ZipPath) => sde.Invalidated += Reset;

    internal NpcCatalogStore(Func<string> zipPath)
    {
        _zipPath = zipPath;
        _cache = new StampedCache<NpcCatalog>(() => FileStamp.Of(_zipPath()), () => NpcCatalog.Load(CachePath, _zipPath()));
    }

    /// <summary>The registered instance (for code without DI); until one is registered, one for <see cref="DataPaths.Current"/>.</summary>
    public static NpcCatalogStore Shared
    {
        get => _shared ??= new NpcCatalogStore(() => Path.Combine(DataPaths.Sde, "sde.zip"));
        internal set => _shared = value;
    }

    public string CachePath => Path.Combine(Path.GetDirectoryName(_zipPath())!, "npc-catalog.json.gz");
    public StaticDataKind Kind => StaticDataKind.Sde;

    /// <summary>The catalog (built on first use: seconds), or null while the static data is not installed.</summary>
    public NpcCatalog? Catalog => _cache.Get();

    private int _warming;

    /// <summary>
    /// Never blocks (for lookups during a fight): the catalog when it is loaded and current; otherwise null
    /// while it loads in the background (after an update or on first use).
    /// </summary>
    public NpcCatalog? Ready
    {
        get
        {
            if (_cache.Peek() is { } c) return c;
            if (Interlocked.Exchange(ref _warming, 1) == 0)
                _ = Task.Run(() =>
                {
                    try { _ = Catalog; }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or NullReferenceException or UnauthorizedAccessException) { }
                    finally { Volatile.Write(ref _warming, 0); }
                });
            return null;
        }
    }

    /// <summary>Look up one NPC by name without waiting (see <see cref="Ready"/>).</summary>
    public NpcInfo? Find(string name) => Ready?.Find(name);

    public void Reset() => _cache.Reset();
}
