using System.Text.Json;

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
    public sealed record Site(string Name, string Category, string? WormholeCode, int? TargetClass, List<int> SpawnAreas);

    public Dictionary<string, JSystem> SystemsByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<long, JSystem> SystemsById { get; } = [];
    public Dictionary<string, Hole> Holes { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Effect name → buff/debuff → attribute → strength per class (index 0 = C1 … 5 = C6).</summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, List<string>>>> Effects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<Site> Sites { get; } = [];
    public Dictionary<string, string> AreaNames { get; } = [];

    public static readonly string[] Files = ["wormhole_systems.json", "wormholes.json", "wormhole_effects.json", "signatures.json"];

    private static WormholeData? _cached;
    private static DateTime _stamp;
    private static readonly object Gate = new();

    /// <summary>The data on disk (reloaded when updated), or null when not downloaded yet.</summary>
    public static WormholeData? Load(string? folder = null)
    {
        folder ??= DataPaths.Wormholes;
        var main = Path.Combine(folder, "wormhole_systems.json");
        if (!Files.All(f => File.Exists(Path.Combine(folder, f))))
            return null;
        var stamp = File.GetLastWriteTimeUtc(main);
        lock (Gate)
        {
            if (_cached is not null && stamp == _stamp && folder == DataPaths.Wormholes)
                return _cached;
            var data = Parse(folder);
            if (folder == DataPaths.Wormholes)
            {
                _cached = data;
                _stamp = stamp;
            }
            return data;
        }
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
            var kinds = new Dictionary<string, Dictionary<string, List<string>>>();
            foreach (var kind in effect.Value.EnumerateObject())
                kinds[kind.Name] = kind.Value.EnumerateObject().ToDictionary(a => a.Name, a => a.Value.EnumerateArray().Select(x => x.GetString() ?? "").ToList());
            d.Effects[effect.Name] = kinds;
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

    /// <summary>This class's strength of an effect: "+30%" for C1 … "+100%" for C6.</summary>
    public Dictionary<string, Dictionary<string, string>>? EffectFor(string? effect, int wormholeClass)
    {
        if (effect is null || !Effects.TryGetValue(effect, out var kinds)) return null;
        var index = Math.Clamp(wormholeClass, 1, 6) - 1;
        return kinds.ToDictionary(k => k.Key, k => k.Value.ToDictionary(a => a.Key, a => a.Value.Count > index ? a.Value[index] : a.Value.LastOrDefault() ?? ""));
    }
}
