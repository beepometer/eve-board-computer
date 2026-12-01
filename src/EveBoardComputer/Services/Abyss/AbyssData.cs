using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssMember(long TypeId, int Count, double[]? Start = null, bool NonBlocking = false,
    double[]? FirestormStart = null)
{
    public AbyssMember InWeather(string weather) => weather == "firestorm" && FirestormStart is not null
        ? this with { Start = FirestormStart }
        : this;
}
internal sealed record AbyssRoom(string Id, int Tier, string Family, int Table, AbyssMember[] Members,
    int? SourceRevision = null, int? SourceTable = null, string[]? DocumentedHazards = null, string? Label = null, string? ObservationSource = null,
    DateTimeOffset? ObservedAt = null, int? ObservedRoll = null, string? ObservedWeather = null,
    string? ObservedTrace = null, AbyssLocalEvidence? LocalEvidence = null);
internal sealed record AbyssLocalEvidence(long DamageTaken, long DamageDealt, int CombatSeconds,
    int LargestHit, string LargestHitQuality, string LargestHitAt, double? IncomingDpsBeforeCapWarning,
    double? IncomingDpsFromCapWarning, Dictionary<string, int> IncomingHitQuality, string? LoadoutEvidence = null,
    string? RosterEvidence = null);
internal sealed record AbyssGap(int Tier, string Family, int Table, string Reason, string? Name = null,
    string? Note = null, int? ConditionalVariants = null);
internal sealed record AbyssRoomPack(int Schema, int SdeBuild, int Revision, string ClassScope, string WeatherScope,
    AbyssRoom[] Rooms, AbyssGap[] Pending, string? HazardScope = null, string? SequenceScope = null)
{
    public AbyssRoom[] LocalObservations { get; init; } = [];
    public string ContentHash { get; private init; } = "";

    private static readonly Lazy<AbyssRoomPack> Pack = new(() =>
    {
        using var stream = typeof(AbyssRoomPack).Assembly.GetManifestResourceStream("abyss-rooms.json")
            ?? throw new InvalidDataException("Abyss room pack is missing.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var content = bytes.ToArray();
        return JsonSerializer.Deserialize<AbyssRoomPack>(content, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        }) is { Schema: 1 } pack
            ? pack with { ContentHash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant() }
            : throw new InvalidDataException("Unsupported Abyss room pack.");
    });

    public static AbyssRoomPack Current => Pack.Value;
}

internal sealed record AbyssTrace(string Name, int HullList, int Filaments, int MaxShips)
{
    internal static readonly AbyssTrace[] All = [new("frigate", 92, 3, 3), new("destroyer", 233, 2, 2), new("cruiser", 57, 1, 1)];
    internal bool RequiresFleet => MaxShips > 1;
}

internal sealed record AbyssWeather(int Roll, IReadOnlyDictionary<int, double> Ship, double TurretRange)
{
    internal static readonly string[] Names = ["dark", "electrical", "exotic", "firestorm", "gamma"];
    private static readonly long[] Environments = [47863, 47865, 47862, 47864, 47866];
    private static readonly int[] Penalties = [97, 90, 99, 95, 93];
    public long FilamentTypeId { get; private init; }

    public static int[] Rolls(int tier) => tier <= 3 ? [30, 50] : [50, 70];
    public double Apply(int attr, double value) => Ship.GetValueOrDefault(attr, 1) * value;

    internal static AbyssWeather Resolve(string weather, int tier, int roll, SdeLite sde, DogmaData dogma, ZipArchive zip)
    {
        var index = Array.IndexOf(Names, weather);
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(weather));
        var filament = dogma.TypeAttributes.SingleOrDefault(t => sde.Types.GetValueOrDefault(t.Key) is { GroupId: 1979, Published: true }
                && t.Value.GetValueOrDefault(2760) == Environments[index] && t.Value.GetValueOrDefault(2761, -1) == tier).Key;
        if (filament == 0) throw new InvalidDataException("Filament dogma is missing.");
        var beacon = Enumerable.Range(47378, 15).Select(id => dogma.TypeAttributes.GetValueOrDefault(id))
            .SingleOrDefault(a => a?.GetValueOrDefault(2468) == Penalties[index] && Math.Abs(a[2469]) == roll)
            ?? throw new InvalidDataException("Abyss weather beacon is missing.");
        var ship = new Dictionary<int, double>();
        double turret = 1;
        var buffs = AbyssData.Rows(zip, "dbuffCollections").Where(b =>
            b.GetProperty("_key").GetInt32() == beacon[2468] || b.GetProperty("_key").GetInt32() == beacon[2470]).ToArray();
        if (buffs.Length != 2) throw new InvalidDataException("Abyss weather modifiers are missing.");
        foreach (var buff in buffs)
        {
            if (buff.GetProperty("operationName").GetString() != "PostPercent")
                throw new InvalidDataException("Abyss weather operation changed.");
            var id = buff.GetProperty("_key").GetInt32();
            var factor = 1 + (id == beacon[2468] ? beacon[2469] : beacon[2471]) / 100;
            if (id == 97)
            {
                var modifiers = buff.GetProperty("locationRequiredSkillModifiers").EnumerateArray().ToArray();
                if (modifiers.Length != 2 || modifiers.Any(m => m.GetProperty("skillID").GetInt32() != 3300)
                    || !modifiers.Select(m => m.GetProperty("dogmaAttributeID").GetInt32()).ToHashSet().SetEquals([54, 158]))
                    throw new InvalidDataException("Dark turret modifiers changed.");
                turret = factor;
                continue;
            }
            foreach (var mod in buff.GetProperty("itemModifiers").EnumerateArray())
                ship.Add(mod.GetProperty("dogmaAttributeID").GetInt32(), factor);
        }
        return new(roll, ship, turret) { FilamentTypeId = filament };
    }
}

internal static class AbyssData
{
    internal static readonly string[] Tiers = ["tranquil", "calm", "agitated", "fierce", "raging", "chaotic", "cataclysmic"];

    internal static int? TierNumber(string name)
    {
        var index = Array.IndexOf(Tiers, name.ToLowerInvariant());
        return index >= 0 ? index : null;
    }

    internal static string Family(string name) => Family(name, null);

    internal static string Family(string name, SdeLite? sde)
    {
        var faction = sde?.AbyssFactionByName.GetValueOrDefault(name);
        var family = faction switch
        {
            "Angel Cartel" => "angels", "Sansha" => "sansha", "EDENCOM" or "CONCORD" => "edencom",
            "Sleepers" or "Drifters" => "sleepers", "Rogue Drones" => "drones",
            "Triglavian Collective" => "triglavians", _ => null
        };
        if (family is not null) return family;
        if (name.StartsWith("Lucifer ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Elite Lucifer ", StringComparison.OrdinalIgnoreCase)) return "angels";
        if (name.StartsWith("Devoted ", StringComparison.OrdinalIgnoreCase)) return "sansha";
        if (name.EndsWith(" Disparu Troop", StringComparison.OrdinalIgnoreCase)) return "edencom";
        if (name.StartsWith("Ephialtes ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Lucid ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Drifter ", StringComparison.OrdinalIgnoreCase) ||
            name is "Scylla Tyrannos" or "Karybdis Tyrannos") return "sleepers";
        if (name.EndsWith(" Tessella", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(" Tessera", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(" Abyssal Overmind", StringComparison.OrdinalIgnoreCase)) return "drones";
        return "triglavians";
    }
    internal static IEnumerable<JsonElement> Rows(ZipArchive zip, string table)
    {
        using var reader = new StreamReader((zip.GetEntry(table + ".jsonl") ??
            throw new InvalidDataException($"Missing SDE table {table}.")).Open());
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            yield return doc.RootElement.Clone();
        }
    }

    internal static IReadOnlyList<string> AllowedTraces(ZipArchive zip, long typeId, long groupId)
    {
        var lists = Rows(zip, "typeLists").Where(x => AbyssTrace.All.Any(t => t.HullList == x.GetProperty("_key").GetInt32()))
            .ToDictionary(x => x.GetProperty("_key").GetInt32());
        if (lists.Count != AbyssTrace.All.Length) throw new InvalidDataException("Abyss hull lists are missing.");
        static bool Contains(JsonElement row, string property, long id) =>
            row.TryGetProperty(property, out var ids) && ids.EnumerateArray().Any(i => i.GetInt64() == id);
        return AbyssTrace.All.Where(trace =>
        {
            var row = lists[trace.HullList];
            return (Contains(row, "includedTypeIDs", typeId) || Contains(row, "includedGroupIDs", groupId)) &&
                !Contains(row, "excludedTypeIDs", typeId) && !Contains(row, "excludedGroupIDs", groupId);
        }).Select(trace => trace.Name).ToArray();
    }
}
