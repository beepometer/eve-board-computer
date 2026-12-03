using System.Globalization;
using System.Text.Json;
using EveBoardComputer.Dogma;

namespace EveBoardComputer.Sde;

/// <summary>
/// Wormhole and cosmic-signature reference data from WormholeSystems
/// (github.com/wormholesystems/wormholesystems, MIT): every J-space system's class, effect and
/// statics, every wormhole type with signature strength, effect strengths per class, and about
/// a thousand signature site types with where they spawn. Downloaded to <see cref="DataPaths.Wormholes"/>.
/// </summary>
public sealed class WormholeData
{
    public sealed record JSystem(long Id, string Name, int Class, string? Effect, List<string> Statics, bool Shattered);
    public sealed record Hole(string Code, int Destination, List<int> Sources, bool Static, double LifetimeHours, double TotalMass, double JumpMass, double MassRegen, double? SignatureStrength);
    public sealed record Site(string Name, string Category, string? WormholeCode, int? TargetClass, List<int> SpawnAreas,
        string? Source = null, string[]? Aliases = null);

    public Dictionary<string, JSystem> SystemsByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<long, JSystem> SystemsById { get; } = [];
    public Dictionary<string, Hole> Holes { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Effect name → buff/debuff → attribute → strength per class (index 0 = C1 … 5 = C6).</summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, List<string>>>> Effects { get; } = new(StringComparer.OrdinalIgnoreCase);
    private sealed record EffectDefinition(string Beacon, Dictionary<string, Dictionary<string, string>> Modifiers);
    private readonly Dictionary<string, EffectDefinition> _dogmaEffects = new(StringComparer.OrdinalIgnoreCase);

    public List<Site> Sites { get; } = [];
    public Dictionary<string, string> AreaNames { get; } = [];

    public static readonly string[] Files = ["wormhole_systems.json", "wormholes.json", "wormhole_effects.json", "signatures.json"];

    /// <summary>
    /// The data on disk, or null when not downloaded yet. Without a folder: the process-wide data folder's,
    /// cached (compatibility: new code takes <see cref="WormholeStore"/>); with one, read afresh.
    /// </summary>
    public static WormholeData? Load(string? folder = null)
    {
        if (folder is null || folder == WormholeStore.Shared.Folder)
            return WormholeStore.Shared.Data;
        return Files.All(f => File.Exists(Path.Combine(folder, f))) ? Parse(folder) : null;
    }

    private static JsonElement Read(string folder, string file)
        => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, file))).RootElement;

    internal static WormholeData Parse(string folder)
    {
        var d = new WormholeData();
        var systems = Read(folder, "wormhole_systems.json");
        if (systems.TryGetProperty("_encoding", out var enc))
            foreach (var p in enc.EnumerateObject())
                if (int.TryParse(p.Name, out _) && p.Value.ValueKind == JsonValueKind.String)
                    d.AreaNames[p.Name] = p.Value.GetString()!;
        foreach (var s in systems.GetProperty("systems").EnumerateArray())
        {
            var sys = new JSystem(
                s.GetProperty("id").GetInt64(),
                s.GetProperty("name").GetString()!,
                s.TryGetProperty("class", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0,
                s.TryGetProperty("effect", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null,
                s.TryGetProperty("statics", out var st) && st.ValueKind == JsonValueKind.Array ? st.EnumerateArray().Select(x => x.GetString()!).ToList() : [],
                s.TryGetProperty("shattered", out var sh) && sh.ValueKind == JsonValueKind.True);
            d.SystemsByName[sys.Name] = sys;
            d.SystemsById[sys.Id] = sys;
        }

        foreach (var h in Read(folder, "wormholes.json").GetProperty("wormholes").EnumerateObject())
        {
            var v = h.Value;
            double Num(string n) => v.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0;
            d.Holes[h.Name] = new Hole(h.Name,
                v.TryGetProperty("dest", out var dest) && dest.ValueKind == JsonValueKind.Number ? dest.GetInt32() : 0,
                v.TryGetProperty("src", out var src) && src.ValueKind == JsonValueKind.Array ? src.EnumerateArray().Select(x => x.GetInt32()).ToList() : [],
                v.TryGetProperty("static", out var isStatic) && isStatic.ValueKind == JsonValueKind.True,
                Num("lifetime"), Num("total_mass"), Num("max_mass_per_jump"), Num("mass_regen"),
                v.TryGetProperty("signature_strength", out var ss) && ss.ValueKind == JsonValueKind.Number ? ss.GetDouble() : null);
        }

        foreach (var effect in Read(folder, "wormhole_effects.json").EnumerateObject())
        {
            // Newer tables name the SDE beacon and attributes. The pinned fixture lists the strengths directly.
            if (effect.Value.TryGetProperty("beacon", out var beacon) && beacon.GetString() is { } name)
            {
                var modifiers = effect.Value.EnumerateObject().Where(kind => kind.Name is "Buffs" or "Debuffs")
                    .ToDictionary(kind => kind.Name, kind => kind.Value.EnumerateObject()
                        .ToDictionary(a => a.Name, a => a.Value.GetString()!));
                d._dogmaEffects[effect.Name] = new(name, modifiers);
            }
            else
            {
                d.Effects[effect.Name] = effect.Value.EnumerateObject().ToDictionary(kind => kind.Name,
                    kind => kind.Value.EnumerateObject().ToDictionary(a => a.Name,
                        a => a.Value.EnumerateArray().Select(x => x.GetString() ?? "").ToList()));
            }
        }

        foreach (var t in Read(folder, "signatures.json").GetProperty("types").EnumerateArray())
            d.Sites.Add(new Site(
                t.GetProperty("name").GetString()!,
                t.TryGetProperty("category_name", out var cat) ? cat.GetString() ?? "" : "",
                t.TryGetProperty("signature", out var sig) && sig.ValueKind == JsonValueKind.String ? sig.GetString() : null,
                t.TryGetProperty("target_class", out var tc) && tc.ValueKind == JsonValueKind.Number ? tc.GetInt32() : null,
                t.TryGetProperty("spawn_areas", out var areas) && areas.ValueKind == JsonValueKind.Array ? areas.EnumerateArray().Select(x => x.GetInt32()).ToList() : []));
        return d;
    }

    public string Area(int id) => AreaNames.TryGetValue(id.ToString(), out var n) ? n : $"class {id}";

    internal string? EffectTypeName(string? effect, int wormholeClass)
    {
        if (effect is null || wormholeClass is < 1 or > 6) return null;
        var beacon = _dogmaEffects.GetValueOrDefault(effect)?.Beacon
            ?? (effect.Equals("Wolf-Rayet Star", StringComparison.OrdinalIgnoreCase) ? "Wolf Rayet" : effect);
        return $"Class {wormholeClass} {beacon.Replace("-", " ")} Effects";
    }

    internal bool NeedsDogma(string? effect, int wormholeClass)
        => effect is not null && wormholeClass is >= 1 and <= 6 && _dogmaEffects.ContainsKey(effect);

    /// <summary>This class's strength of an effect.</summary>
    internal Dictionary<string, Dictionary<string, string>>? EffectFor(string? effect, int wormholeClass,
        SdeLite sde, DogmaData? dogma)
    {
        if (effect is null) return null;
        if (Effects.TryGetValue(effect, out var kinds))
        {
            var index = Math.Clamp(wormholeClass, 1, 6) - 1;
            return kinds.ToDictionary(k => k.Key, k => k.Value.ToDictionary(a => a.Key,
                a => a.Value.Count > index ? a.Value[index] : a.Value.LastOrDefault() ?? ""));
        }
        if (dogma is null || !_dogmaEffects.TryGetValue(effect, out var definition)
            || EffectTypeName(effect, wormholeClass) is not { } typeName || !sde.TypeByName.TryGetValue(typeName, out var typeId)
            || !dogma.TypeAttributes.TryGetValue(typeId, out var values))
            return null;

        var byName = dogma.Attributes.Where(a => values.ContainsKey(a.Key)).ToDictionary(a => a.Value.Name, a => values[a.Key]);
        var result = new Dictionary<string, Dictionary<string, string>>();
        foreach (var (kind, modifiers) in definition.Modifiers)
        {
            var strengths = new Dictionary<string, string>();
            foreach (var (label, attribute) in modifiers)
            {
                if (!byName.TryGetValue(attribute, out var value)) continue;
                var percent = attribute.EndsWith("DamageResistanceBonus", StringComparison.Ordinal)
                    ? -value : (value - 1) * 100;
                strengths[label] = percent.ToString("+0.##;-0.##;0", CultureInfo.InvariantCulture) + "%";
            }
            if (strengths.Count > 0) result[kind] = strengths;
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>Pathfinder's export (MIT): system → static wormhole type IDs.</summary>
    internal static Dictionary<long, List<long>> ParseStatics(string csvPath)
    {
        var map = new Dictionary<long, List<long>>();
        foreach (var line in File.ReadLines(csvPath).Skip(1))
        {
            var p = line.Split(';');
            if (p.Length >= 3 && long.TryParse(p[1], out var sys) && long.TryParse(p[2], out var type))
            {
                if (!map.TryGetValue(sys, out var l)) map[sys] = l = [];
                l.Add(type);
            }
        }
        return map;
    }
}

/// <summary>The wormhole tables in the data folder, reloaded when a file is replaced (or after an update in this process).</summary>
public sealed class WormholeStore : IStaticDataCache
{
    private static WormholeStore? _shared;
    private static readonly IReadOnlyDictionary<long, List<long>> NoStatics = new Dictionary<long, List<long>>();
    private readonly StampedCache<WormholeData> _data;
    private readonly StampedCache<Dictionary<long, List<long>>> _statics;

    public WormholeStore(DataPathOptions paths) : this(paths.Wormholes) => Paths = paths;

    /// <param name="folder">Folder holding the downloaded tables.</param>
    internal WormholeStore(string folder)
    {
        Folder = folder;
        Paths = DataPaths.Current;
        var files = WormholeData.Files.Select(f => Path.Combine(folder, f)).ToArray();
        _data = new StampedCache<WormholeData>(() => FileStamp.Of(files), () => WormholeData.Parse(folder));
        var csv = Path.Combine(folder, "system_static.csv");
        _statics = new StampedCache<Dictionary<long, List<long>>>(() => FileStamp.Of(csv), () => WormholeData.ParseStatics(csv));
    }

    /// <summary>The instance registered for <see cref="DataPaths.Current"/> (for code without DI).</summary>
    public static WormholeStore Shared
    {
        get
        {
            var s = _shared;
            if (s is null || !ReferenceEquals(s.Paths, DataPaths.Current)) _shared = s = new WormholeStore(DataPaths.Current);
            return s;
        }
        internal set => _shared = value;
    }

    public DataPathOptions Paths { get; }
    public string Folder { get; }
    public StaticDataKind Kind => StaticDataKind.Wormholes;
    internal Action? StartMissingDownload { get; set; }

    /// <summary>WormholeSystems' tables, or null when not downloaded yet.</summary>
    public WormholeData? Data
    {
        get
        {
            var data = _data.Get();
            if (data is null) StartMissingDownload?.Invoke();
            return data;
        }
    }

    /// <summary>Pathfinder's system → static wormhole types (empty when not downloaded yet).</summary>
    public IReadOnlyDictionary<long, List<long>> Statics
    {
        get
        {
            var statics = _statics.Get();
            if (statics is null) StartMissingDownload?.Invoke();
            return statics ?? NoStatics;
        }
    }

    public void Reset()
    {
        _data.Reset();
        _statics.Reset();
    }
}
