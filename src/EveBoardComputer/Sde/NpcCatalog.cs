using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

using EveBoardComputer.Dogma;

namespace EveBoardComputer.Sde;

/// <summary>What an NPC does, from CCP's static data (flight assistant phase C).</summary>
/// <param name="Damage">Damage per second by type: EM, thermal, kinetic, explosive (turrets + missiles).</param>
/// <param name="Hp">Raw hit points: shield, armor, hull.</param>
/// <param name="Resonance">Per layer (shield, armor, hull) and type (EM, thermal, kinetic, explosive): 1 − resist.</param>
/// <param name="TurretCycle">Seconds between turret shots (0: no turrets).</param>
/// <param name="MissileCycle">Seconds between missile launches (0: no missiles).</param>
/// <param name="MissileName">The missile it launches, as the combat log names it.</param>
/// <param name="CruiseSpeed">Speed while orbiting (m/s; 0: unknown, use <paramref name="Speed"/>).</param>
/// <param name="MissileDamage">The missile part of <paramref name="Damage"/> (per second by type); null: none.</param>
public sealed record NpcInfo(long TypeId, string Name, string Group, double[] Damage, double Range, double Orbit, double Speed,
    double Signature, double[] Hp, double[][] Resonance, bool Scram, bool Web, bool Neut, bool Jam, double Bounty,
    double TurretCycle = 0, double MissileCycle = 0, string? MissileName = null, double CruiseSpeed = 0, double[]? MissileDamage = null)
{
    public double Dps => Damage.Sum();
    public double SpoolPerCycle { get; init; }
    public double SpoolMaximum { get; init; }
    public double TurretMultiplierAtCycle(int previousCycles) =>
        new WeaponSpool(SpoolPerCycle, SpoolMaximum).Multiplier(previousCycles);

    /// <summary>
    /// Paper damage of a group (the mission planner's per-wave line and the fight's wave call): each NPC's
    /// damage per second from the static data × how many there are (fractions allowed: an expected count),
    /// every one in range, shooting at once and hitting fully.
    /// </summary>
    public static double PaperDps(IEnumerable<(NpcInfo Info, double Count)> group) => group.Sum(g => g.Info.Dps * g.Count);

    /// <summary>Damage per second by type of one weapon stream: the missiles, or the turrets (the rest).</summary>
    public double[] StreamDamage(bool missile)
        => missile ? MissileDamage ?? [0, 0, 0, 0] : Damage.Select((d, i) => Math.Max(0, d - (MissileDamage?[i] ?? 0))).ToArray();

    /// <summary>
    /// Seconds between shots of the weapon a log line names: the missile cycle when it is a missile (or
    /// the NPC has no turrets), else the turret cycle. Null when its weapons are unknown.
    /// </summary>
    public double? CycleFor(string? weapon)
    {
        var missile = IsMissile(weapon);
        var cycle = missile ? MissileCycle : TurretCycle;
        if (cycle <= 0) cycle = missile ? TurretCycle : MissileCycle;
        return cycle > 0 ? cycle : null;
    }

    /// <summary>Whether a log line's weapon is this NPC's missile (NPC turret lines name no weapon, or a turret).</summary>
    public bool IsMissile(string? weapon)
        => MissileCycle > 0 && (TurretCycle <= 0 || weapon is { Length: > 0 } w && (string.Equals(w, MissileName, StringComparison.OrdinalIgnoreCase)
               || w.Contains("Missile", StringComparison.OrdinalIgnoreCase) || w.Contains("Rocket", StringComparison.OrdinalIgnoreCase)
               || w.Contains("Torpedo", StringComparison.OrdinalIgnoreCase)));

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
public sealed partial class NpcCatalog
{
    /// <summary>Bumped whenever <see cref="NpcInfo"/> gains data: older cached catalogs are rebuilt.</summary>
    public const int Version = 3;
    public int CatalogVersion { get; set; }
    public DateTime Built { get; set; }
    public string? Source { get; set; }
    public Dictionary<string, NpcInfo> ByName { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public NpcInfo? Find(string name) => ByName.GetValueOrDefault(name.Trim());

    /// <summary>Factions as mission titles name them → the type-name prefix and the "Tower Sentry X" token.</summary>
    private static readonly (string Keyword, string Prefix, string SentryToken)[] Factions =
    [
        ("Angel", "Angel", "Angel"), ("Serpentis", "Serpentis", "Serpentis"), ("Sansha", "Sansha", "Sansha"),
        ("Blood", "Blood", "Bloodraider"), ("Guristas", "Guristas", "Guristas"), ("Ammatar", "Ammatar", "Ammatar"),
        ("Amarr", "Amarr", "Amarr"), ("Caldari", "Caldari", "Caldari"), ("Gallente", "Gallente", "Gallente"),
        ("Minmatar", "Minmatar", "Minmatar"), ("Drone", "Drone", "Drone"),
    ];

    /// <summary>The factions a mission title names ("The Blockade (Sansha's Nation) (Level 3)" → Sansha).</summary>
    public static List<string> FactionsIn(string? text)
        => text is null ? [] : Factions.Where(f => text.Contains(f.Keyword, StringComparison.OrdinalIgnoreCase)).Select(f => f.Prefix).ToList();

    /// <summary>
    /// A name as mission write-ups give it, to the catalog's NPCs: the exact name, else the wiki's short
    /// names for structures and sentries ("Stasis Tower", "Starbase Stasis Tower", "Light Missile Battery",
    /// "Heavy Missile Launcher Battery", "Light Sentry"), which carry the faction in the static data
    /// ("Sansha Stasis Tower", "Tower Sentry Sansha I"). With <paramref name="factions"/> (from the mission
    /// title) only those factions; otherwise every faction that has one (their stats are mostly the same).
    /// </summary>
    public List<NpcInfo> Resolve(string name, IReadOnlyCollection<string>? factions = null)
    {
        if (Find(name) is { } exact) return [exact];
        var n = WhiteSpace().Replace(name.Trim(), " ");
        n = ShortPrefix().Replace(n, "");
        n = LauncherBattery().Replace(n, "Battery");
        // "Light/Medium/Heavy Sentry" → "Tower Sentry {faction} I/II/III": the static data has no light, medium
        // or heavy sentry, and the three tiers of every faction's tower sentry grow like turret sizes (signature
        // 100/200/400 m, hit points and damage doubling per tier). An inference: the wiki uses the short name on
        // one mission page only (Massive Attack, Sansha, level 3) and its tables name the tier everywhere else.
        var tier = SentryTier().Match(n) is { Success: true } t
            ? t.Groups[1].Value.ToLowerInvariant() switch { "light" => "I", "medium" => "II", _ => "III" }
            : null;
        var pick = factions is { Count: > 0 } ? Factions.Where(f => factions.Contains(f.Prefix, StringComparer.OrdinalIgnoreCase)) : Factions;
        // The wiki's own spellings of the tower sentries: "Tower Sentry Blood Raider II", "Tower Sentry Blood I"
        // (the static data says "Bloodraider"), and "Tower Sentry III" without a faction
        if (TowerSentry().Match(n) is { Success: true } ts)
        {
            tier = ts.Groups[2].Value.ToUpperInvariant();
            var named = ts.Groups[1].Value.Trim();
            if (named.Length > 0)
            {
                var token = Factions.FirstOrDefault(f => named.Contains(f.Keyword, StringComparison.OrdinalIgnoreCase) || named.Equals(f.SentryToken, StringComparison.OrdinalIgnoreCase));
                if (token.SentryToken is null) return Find(n) is { } same ? [same] : [];
                pick = [token];
            }
        }
        var found = new List<NpcInfo>();
        if (Find(n) is { } stripped) found.Add(stripped);
        foreach (var f in pick)
        {
            var candidate = tier is not null ? $"Tower Sentry {f.SentryToken} {tier}" : $"{f.Prefix} {n}";
            if (Find(candidate) is { } hit && !found.Contains(hit)) found.Add(hit);
        }
        return found;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    [GeneratedRegex(@"^(Starbase|Mission|Deadspace)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex ShortPrefix();

    [GeneratedRegex(@"\bLauncher\s+Battery$", RegexOptions.IgnoreCase)]
    private static partial Regex LauncherBattery();

    [GeneratedRegex(@"^(Light|Medium|Heavy)\s+Sentry$", RegexOptions.IgnoreCase)]
    private static partial Regex SentryTier();

    [GeneratedRegex(@"^Tower\s+Sentry(?:\s+(.+?))?\s+(I{1,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex TowerSentry();

    private const int Hp = 9, SpeedFactor = 20, MaxVelocity = 37, RateOfFire = 51, MaxRange = 54, DamageMultiplier = 64,
        WarpScrambleStrength = 105, MissileDamageMultiplier = 212, EntityAttackRange = 247, ShieldCapacity = 263, ArmorHp = 265,
        EntityFlyRange = 416, Bounty = 481, MissileLaunchDuration = 506, MissileType = 507, CruiseSpeed = 508, WebRange = 514, Signature = 552, TargetJam = 928;
    private static readonly int[] DamageAttrs = [114, 118, 117, 116];             // EM, thermal, kinetic, explosive
    private static readonly int[][] ResonanceAttrs = [[271, 274, 273, 272], [267, 270, 269, 268], [113, 110, 109, 111]];

    public static NpcCatalog Load(string cachePath, string zipPath)
    {
        using var archive = SdeService.OpenArchive(zipPath);
        var source = FileStamp.OfOpenFile(archive);
        try
        {
            if (File.Exists(cachePath))
            {
                using var gz = new GZipStream(File.OpenRead(cachePath), CompressionMode.Decompress);
                var c = JsonSerializer.Deserialize<NpcCatalog>(gz);
                if (c is { CatalogVersion: Version } && c.Source == source)
                {
                    c.ByName = new Dictionary<string, NpcInfo>(c.ByName, StringComparer.OrdinalIgnoreCase);
                    return c;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException) { }
        var built = Build(archive, source);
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
        using var archive = SdeService.OpenArchive(zipPath);
        return Build(archive, FileStamp.OfOpenFile(archive));
    }

    private static NpcCatalog Build(FileStream archive, string source)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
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
        // Category 11 (Entity) holds the NPC ships and also the mission structures and sentries (Destructible
        // Sentry Gun, Large Collidable Structure, Deadspace Overseer's ...): the ones that shoot carry the same attributes
        var npcs = new Dictionary<long, (string Name, string Group)>();
        var names = new Dictionary<long, string>();
        foreach (var t in Rows("types.jsonl"))
        {
            var id = t.GetProperty("_key").GetInt64();
            if (!(t.TryGetProperty("name", out var n) && n.TryGetProperty("en", out var en) && en.GetString() is { Length: > 0 } name)) continue;
            names[id] = name;
            if (t.TryGetProperty("groupID", out var g) && groups.TryGetValue(g.GetInt64(), out var grp) && grp.Category == 11)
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

        var catalog = new NpcCatalog { CatalogVersion = Version, Built = DateTime.UtcNow, Source = source };
        foreach (var (id, (name, group)) in npcs)
        {
            if (!attrs.TryGetValue(id, out var a)) continue;
            double A(int k) => a.GetValueOrDefault(k);
            var fx = npcEffects.GetValueOrDefault(id) ?? [];
            var damage = new double[4];
            double turretCycle = 0, missileCycle = 0;
            double[]? missileDamage = null;
            // Turrets: damage × multiplier per cycle
            if ((fx.Contains("targetAttack") || fx.Contains("targetDisintegratorAttack")) && A(RateOfFire) > 0)
            {
                turretCycle = A(RateOfFire) / 1000;
                for (var i = 0; i < 4; i++)
                    damage[i] += A(DamageAttrs[i]) * a.GetValueOrDefault(DamageMultiplier, 1) / turretCycle;
            }
            // Missiles: the launched missile's damage × the NPC's missile multiplier per launch
            if (fx.Contains("missileLaunchingForEntity") && A(MissileType) > 0 && A(MissileLaunchDuration) > 0
                && attrs.TryGetValue((long)A(MissileType), out var missile))
            {
                missileCycle = A(MissileLaunchDuration) / 1000;
                missileDamage = new double[4];
                for (var i = 0; i < 4; i++)
                {
                    var d = missile.GetValueOrDefault(DamageAttrs[i]) * a.GetValueOrDefault(MissileDamageMultiplier, 1) / missileCycle;
                    damage[i] += d;
                    missileDamage[i] = Math.Round(d, 2);
                }
            }
            var reso = ResonanceAttrs.Select(layer => layer.Select(k => a.TryGetValue(k, out var v) ? v : 1.0).ToArray()).ToArray();
            var spool = fx.Contains("targetDisintegratorAttack") ? WeaponSpool.Read(A) : default;
            catalog.ByName.TryAdd(name, new NpcInfo(id, name, group, damage.Select(d => Math.Round(d, 2)).ToArray(),
                Math.Max(A(MaxRange), A(EntityAttackRange)), A(EntityFlyRange), A(MaxVelocity), A(Signature),
                [A(ShieldCapacity), A(ArmorHp), A(Hp)], reso,
                Scram: A(WarpScrambleStrength) > 0 || fx.Any(e => e.Contains("WarpScramble", StringComparison.OrdinalIgnoreCase) || e == "warpScrambleForEntity"),
                Web: A(WebRange) > 0 && A(SpeedFactor) < 0 || fx.Any(e => e.Contains("Webifier", StringComparison.OrdinalIgnoreCase) || e == "modifyTargetSpeed2"),
                Neut: fx.Any(e => e.Contains("EnergyNeutralizer", StringComparison.OrdinalIgnoreCase)),
                Jam: A(TargetJam) > 0 || fx.Any(e => e.Contains("ECM", StringComparison.Ordinal)),
                A(Bounty), Math.Round(turretCycle, 3), Math.Round(missileCycle, 3),
                missileCycle > 0 ? names.GetValueOrDefault((long)A(MissileType)) : null, A(CruiseSpeed), missileDamage) { SpoolPerCycle = spool.PerCycle, SpoolMaximum = spool.Maximum });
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

    internal NpcCatalogStore(Func<string> zipPath, Func<NpcCatalog?>? load = null)
    {
        _zipPath = zipPath;
        _cache = new StampedCache<NpcCatalog>(() => FileStamp.Of(_zipPath()), load ?? (() => NpcCatalog.Load(CachePath, _zipPath())));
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
    internal NpcCatalog? Ready(Func<Action, bool> schedule)
    {
        if (_cache.Peek() is { } c) return c;
        if (Interlocked.Exchange(ref _warming, 1) == 0 && !schedule(Load))
            Volatile.Write(ref _warming, 0);
        return null;

        void Load()
        {
            try { _ = Catalog; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or NullReferenceException or UnauthorizedAccessException) { }
            finally { Volatile.Write(ref _warming, 0); }
        }
    }

    public void Reset() => _cache.Reset();
}
