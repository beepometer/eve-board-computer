using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

public sealed record FitItemResolution(
    [property: JsonPropertyName("input")] string Input,
    [property: JsonPropertyName("item")] string Item,
    [property: JsonPropertyName("note")] string Note,
    [property: JsonPropertyName("mutated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Mutated);

/// <summary>Exact item names, type-ID history and unambiguous punctuation variants for fit input.</summary>
internal sealed partial class FitItemResolver
{
    internal sealed record Match(long Id, string Name, bool Renamed = false, bool Mutated = false, bool ReferenceBase = false, bool Converted = false)
    {
        public FitItemResolution? Describe(string input)
        {
            var note = Converted ? $"converted to {Name}" : Renamed ? $"renamed to {Name}" : null;
            if (Mutated)
            {
                var mutation = ReferenceBase
                    ? $"mutated; using {Name} as the reference base because the source variant is unspecified"
                    : $"mutated; using base type {Name}";
                note = note is null ? mutation : $"{note}. {mutation}";
            }
            return note is null ? null : new(input, Name, note, Mutated);
        }
    }

    private sealed record HistoricalData(Dictionary<string, long> Aliases, Dictionary<string, long> Conversions,
        Dictionary<long, long[]> Mutations, Dictionary<long, long> MutationReferences);

    private static readonly Lazy<HistoricalData> History = new(() =>
    {
        using var stream = typeof(FitItemResolver).Assembly.GetManifestResourceStream("fit-aliases.json")!;
        return JsonSerializer.Deserialize<HistoricalData>(stream, JsonSerializerOptions.Web)!;
    });
    private static readonly ConditionalWeakTable<SdeLite, FitItemResolver> Indexes = new();
    internal static FitItemResolver For(SdeLite sde) => Indexes.GetValue(sde, static data => new(data));

    private readonly SdeLite _sde;
    private readonly Dictionary<string, Match?> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Match?> _aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Match?> _variants = new(StringComparer.Ordinal);
    private readonly HashSet<long> _mutationBases;

    private FitItemResolver(SdeLite sde)
    {
        _sde = sde;
        foreach (var (id, type) in sde.Types)
        {
            if (!type.Published) continue;
            var match = new Match(id, type.Name);
            Add(_exact, type.Name, match);
            Add(_variants, Normalize(type.Name), match);
            if (History.Value.Mutations.ContainsKey(id) && MutationStem(type.Name) is { } stem)
                Add(_variants, Normalize("Abyssal " + stem), match);
        }
        AddHistory(History.Value.Aliases, converted: false);
        AddHistory(History.Value.Conversions, converted: true);
        _mutationBases = History.Value.Mutations.Values.SelectMany(ids => ids).ToHashSet();
    }

    private void AddHistory(Dictionary<string, long> names, bool converted)
    {
        foreach (var (alias, id) in names)
        {
            if (!_sde.Types.TryGetValue(id, out var current) || !current.Published
                || alias.Equals(current.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            var match = new Match(id, current.Name, Renamed: !converted, Converted: converted);
            Add(_aliases, alias, match);
            Add(_variants, Normalize(alias), match);
        }
    }

    private static void Add(Dictionary<string, Match?> index, string name, Match match)
    {
        if (index.TryAdd(name, match)) return;
        if (index[name] is { } other && other.Id != match.Id)
            index[name] = null;
    }

    internal static string Normalize(string name)
    {
        var result = new StringBuilder(name.Length);
        foreach (var c in name.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == UnicodeCategory.DashPunctuation
                || c is '\'' or '‘' or '’' or '"' or '“' or '”' or '.' or ',')
                continue;
            result.Append(char.ToUpperInvariant(c));
        }
        return result.ToString();
    }

    internal long? Category(long typeId)
        => _sde.Types.TryGetValue(typeId, out var type) ? _sde.Groups.GetValueOrDefault(type.GroupId)?.CategoryId : null;

    internal Match? ResolveHull(string name)
    {
        var hull = Resolve(name);
        if (hull is not null && Category(hull.Id) is null or 6 or 65)
            return hull;
        // Common fleet and killboard shorthand for one specific hull.
        return name.Equals("Comet", StringComparison.OrdinalIgnoreCase) ? Lookup("Federation Navy Comet") : null;
    }

    internal Match? Lookup(string name)
    {
        if (long.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && _sde.Types.TryGetValue(id, out var byId))
            return !byId.Published && _aliases.TryGetValue(byId.Name, out var replacement) ? replacement : new(id, byId.Name);
        if (_exact.TryGetValue(name, out var exact)) return exact;
        if (_aliases.TryGetValue(name, out var alias)) return alias;
        return _variants.GetValueOrDefault(Normalize(name));
    }

    internal Match? Resolve(string name, bool pyfaMutated = false)
    {
        var text = name.Trim();
        var match = Lookup(text);
        if (match is null && MutationStem(text) is { } baseName)
        {
            if (Lookup(baseName) is { } source && _mutationBases.Contains(source.Id))
                return source with { Mutated = true };
            if (Lookup("Abyssal " + baseName) is { } generic && History.Value.Mutations.ContainsKey(generic.Id))
                match = generic;
        }
        if (match is null) return null;
        if (!History.Value.Mutations.TryGetValue(match.Id, out var bases))
            return match with { Mutated = pyfaMutated };
        if (History.Value.MutationReferences.TryGetValue(match.Id, out var baseId)
            && _sde.Types.TryGetValue(baseId, out var original) && original.Published)
            return new(baseId, original.Name, Mutated: true, ReferenceBase: bases.Length != 1);
        return null;
    }

    private static string? MutationStem(string text)
    {
        var marker = MutationMarker().Match(text);
        return marker.Success ? (text[..marker.Index] + " " + text[(marker.Index + marker.Length)..]).Trim() : null;
    }

    [GeneratedRegex(@"\s+\((?:Abyssal|Mutated)\)$|\b(?:Abyssal|Mutated)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MutationMarker();
}
