using System.Text.Json;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>
/// Universe data. Static records (regions, systems, stations, types…) come from CCP's static
/// data export on disk: CCP removed those ESI routes at compatibility date 2026-11-19.
/// Live numbers (system jumps and kills) still come from ESI.
/// </summary>
public sealed class UniverseService
{
    private readonly EsiClient _client;
    private readonly SdeTables? _tables;
    private readonly SdeService? _sde;

    public UniverseService(EsiClient client, SdeTables? tables = null, SdeService? sde = null)
    {
        _client = client;
        _tables = tables;
        _sde = sde;
    }

    private SdeTables Tables => _tables ?? throw new InvalidOperationException("Static data is not available.");

    private static Task<T?> Done<T>(T? value) => Task.FromResult(value);

    private List<long> Keys(string table) => Tables.All(table).Select(r => r.GetProperty("_key").GetInt64()).Order().ToList();

    private static bool Flag(JsonElement e, string property)
        => e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.True;

    // ---- map ----

    public Task<List<long>?> GetRegionsAsync(CancellationToken ct = default) => Done<List<long>>(Keys("mapRegions"));

    public Task<Region?> GetRegionAsync(long regionId, CancellationToken ct = default)
        => Done(Tables.Find("mapRegions", regionId) is { } r
            ? new Region
            {
                RegionId = regionId,
                Name = SdeTables.Text(r, "name") ?? "",
                Description = SdeTables.Text(r, "description"),
                Constellations = SdeTables.Longs(r, "constellationIDs")
            }
            : null);

    public Task<List<long>?> GetConstellationsAsync(CancellationToken ct = default) => Done<List<long>>(Keys("mapConstellations"));

    public Task<Constellation?> GetConstellationAsync(long constellationId, CancellationToken ct = default)
        => Done(Tables.Find("mapConstellations", constellationId) is { } c
            ? new Constellation
            {
                ConstellationId = constellationId,
                Name = SdeTables.Text(c, "name") ?? "",
                RegionId = SdeTables.Long(c, "regionID") ?? 0,
                Systems = SdeTables.Longs(c, "solarSystemIDs"),
                Position = Pos(c)
            }
            : null);

    public Task<List<long>?> GetSystemsAsync(CancellationToken ct = default) => Done<List<long>>(Keys("mapSolarSystems"));

    /// <param name="details">Planets, belts, moons and stations too (reads the large planet table).</param>
    public Task<SolarSystem?> GetSystemAsync(long systemId, CancellationToken ct = default, bool details = true)
    {
        if (Tables.Find("mapSolarSystems", systemId) is not { } s)
            return Done<SolarSystem>(null);
        var planetIds = SdeTables.Longs(s, "planetIDs");
        var planets = details ? Tables.FindMany("mapPlanets", planetIds) : [];
        return Done(new SolarSystem
        {
            SystemId = systemId,
            Name = SdeTables.Text(s, "name") ?? "",
            ConstellationId = SdeTables.Long(s, "constellationID") ?? 0,
            SecurityStatus = SdeTables.Double(s, "securityStatus") ?? 0,
            SecurityClass = SdeTables.Text(s, "securityClass"),
            StarId = SdeTables.Long(s, "starID"),
            Stargates = SdeTables.Longs(s, "stargateIDs"),
            Stations = !details ? null : Tables.All("npcStations").Where(st => SdeTables.Long(st, "solarSystemID") == systemId)
                .Select(st => st.GetProperty("_key").GetInt64()).Order().ToList(),
            Planets = !details ? null : planetIds.Select(id => new SystemPlanet
            {
                PlanetId = id,
                AsteroidBelts = planets.TryGetValue(id, out var p) ? SdeTables.Longs(p, "asteroidBeltIDs") : null,
                Moons = planets.TryGetValue(id, out var q) ? SdeTables.Longs(q, "moonIDs") : null
            }).ToList(),
            Position = Pos(s)
        });
    }

    public Task<Star?> GetStarAsync(long starId, CancellationToken ct = default)
    {
        if (Tables.Find("mapStars", starId) is not { } s)
            return Done<Star>(null);
        var hasStats = s.TryGetProperty("statistics", out var st) && st.ValueKind == JsonValueKind.Object;
        var system = SdeTables.Long(s, "solarSystemID") is { } sys ? SystemName(sys) : null;
        return Done(new Star
        {
            Name = system is null ? "Star" : $"{system} - Star",
            TypeId = SdeTables.Long(s, "typeID") ?? 0,
            Radius = (long)(SdeTables.Double(s, "radius") ?? 0),
            Age = hasStats ? (long)(SdeTables.Double(st, "age") ?? 0) : 0,
            Luminosity = hasStats ? SdeTables.Double(st, "luminosity") ?? 0 : 0,
            SpectralClass = hasStats ? SdeTables.Text(st, "spectralClass") : null,
            Temperature = hasStats ? (long)(SdeTables.Double(st, "temperature") ?? 0) : 0
        });
    }

    public Task<Station?> GetStationAsync(long stationId, CancellationToken ct = default)
        => Done(GetStation(stationId));

    internal Station? GetStation(long stationId)
    {
        if (Tables.Find("npcStations", stationId) is not { } s)
            return null;
        var operation = SdeTables.Long(s, "operationID") is { } op ? Tables.Find("stationOperations", op) : null;
        var services = operation is { } o
            ? SdeTables.Longs(o, "services").Select(id => Tables.Find("stationServices", id) is { } sv ? SdeTables.Text(sv, "serviceName") : null)
                .OfType<string>().ToList()
            : null;
        return new Station
        {
            StationId = stationId,
            Name = StationName(s, operation),
            SystemId = SdeTables.Long(s, "solarSystemID") ?? 0,
            TypeId = SdeTables.Long(s, "typeID") ?? 0,
            Owner = SdeTables.Long(s, "ownerID"),
            ReprocessingEfficiency = SdeTables.Double(s, "reprocessingEfficiency"),
            ReprocessingStationsTake = SdeTables.Double(s, "reprocessingStationsTake"),
            Services = services,
            Position = Pos(s)
        };
    }

    public Task<Stargate?> GetStargateAsync(long stargateId, CancellationToken ct = default)
    {
        if (Tables.Find("mapStargates", stargateId) is not { } g)
            return Done<Stargate>(null);
        var hasDest = g.TryGetProperty("destination", out var dest) && dest.ValueKind == JsonValueKind.Object;
        var destSystem = hasDest ? SdeTables.Long(dest, "solarSystemID") : null;
        return Done(new Stargate
        {
            StargateId = stargateId,
            Name = destSystem is { } ds ? $"Stargate ({SystemName(ds)})" : "Stargate",
            SystemId = SdeTables.Long(g, "solarSystemID") ?? 0,
            TypeId = SdeTables.Long(g, "typeID") ?? 0,
            Destination = destSystem is null ? null : new StargateDestination
            {
                SystemId = destSystem.Value,
                StargateId = SdeTables.Long(dest, "stargateID") ?? 0
            },
            Position = Pos(g)
        });
    }

    public Task<Planet?> GetPlanetAsync(long planetId, CancellationToken ct = default)
    {
        if (Tables.Find("mapPlanets", planetId) is not { } p)
            return Done<Planet>(null);
        var system = SdeTables.Long(p, "solarSystemID") ?? 0;
        return Done(new Planet
        {
            PlanetId = planetId,
            Name = PlanetName(system, SdeTables.Long(p, "celestialIndex") ?? 0),
            SystemId = system,
            TypeId = SdeTables.Long(p, "typeID") ?? 0,
            Position = Pos(p)
        });
    }

    public Task<Moon?> GetMoonAsync(long moonId, CancellationToken ct = default)
    {
        if (Tables.Find("mapMoons", moonId) is not { } m)
            return Done<Moon>(null);
        var system = SdeTables.Long(m, "solarSystemID") ?? 0;
        return Done(new Moon
        {
            MoonId = moonId,
            Name = $"{PlanetName(system, SdeTables.Long(m, "celestialIndex") ?? 0)} - Moon {SdeTables.Long(m, "orbitIndex") ?? 0}",
            SystemId = system,
            Position = Pos(m)
        });
    }

    // ---- items ----

    /// <summary>The in-memory static data, when this service has it.</summary>
    public async Task<SdeLite?> LiteAsync(CancellationToken ct) => _sde is null ? null : await _sde.GetAsync(ct);

    public Task<EveType?> GetTypeAsync(long typeId, CancellationToken ct = default)
        => GetTypeAsync(typeId, includeDogma: true, ct);

    internal Task<EveType?> GetTypeAsync(long typeId, bool includeDogma, CancellationToken ct)
    {
        if (Tables.Find("types", typeId) is not { } t)
            return Done<EveType>(null);
        var dogma = includeDogma ? Tables.Find("typeDogma", typeId) : null;
        return Done(new EveType
        {
            TypeId = typeId,
            Name = SdeTables.Text(t, "name") ?? "",
            Description = SdeTables.Text(t, "description") ?? "",
            GroupId = SdeTables.Long(t, "groupID") ?? 0,
            Published = Flag(t, "published"),
            MarketGroupId = SdeTables.Long(t, "marketGroupID"),
            Mass = SdeTables.Double(t, "mass"),
            Volume = SdeTables.Double(t, "volume"),
            Capacity = SdeTables.Double(t, "capacity"),
            PortionSize = SdeTables.Long(t, "portionSize"),
            Radius = SdeTables.Double(t, "radius"),
            IconId = SdeTables.Long(t, "iconID"),
            GraphicId = SdeTables.Long(t, "graphicID"),
            DogmaAttributes = dogma is { } d && d.TryGetProperty("dogmaAttributes", out var attrs)
                ? attrs.EnumerateArray().Select(a => new DogmaAttribute { AttributeId = a.GetProperty("attributeID").GetInt64(), Value = a.GetProperty("value").GetDouble() }).ToList()
                : null,
            DogmaEffects = dogma is { } e && e.TryGetProperty("dogmaEffects", out var effs)
                ? effs.EnumerateArray().Select(x => new DogmaEffect { EffectId = x.GetProperty("effectID").GetInt64(), IsDefault = Flag(x, "isDefault") }).ToList()
                : null
        });
    }

    public Task<ItemGroup?> GetGroupAsync(long groupId, CancellationToken ct = default)
        => GetGroupAsync(groupId, includeTypes: true, ct);

    internal async Task<ItemGroup?> GetGroupAsync(long groupId, bool includeTypes, CancellationToken ct)
    {
        if (Tables.Find("groups", groupId) is not { } g)
            return null;
        var types = !includeTypes || _sde is null ? [] : (await _sde.GetAsync(ct)).Types
            .Where(kv => kv.Value.GroupId == groupId).Select(kv => kv.Key).Order().ToList();
        return new ItemGroup
        {
            GroupId = groupId,
            Name = SdeTables.Text(g, "name") ?? "",
            CategoryId = SdeTables.Long(g, "categoryID") ?? 0,
            Published = Flag(g, "published"),
            Types = types
        };
    }

    public Task<List<long>?> GetCategoriesAsync(CancellationToken ct = default) => Done<List<long>>(Keys("categories"));

    public Task<ItemCategory?> GetCategoryAsync(long categoryId, CancellationToken ct = default)
        => Done(Tables.Find("categories", categoryId) is { } c
            ? new ItemCategory
            {
                CategoryId = categoryId,
                Name = SdeTables.Text(c, "name") ?? "",
                Published = Flag(c, "published"),
                Groups = Tables.All("groups").Where(g => SdeTables.Long(g, "categoryID") == categoryId)
                    .Select(g => g.GetProperty("_key").GetInt64()).Order().ToList()
            }
            : null);

    // ---- people ----

    public Task<List<Faction>?> GetFactionsAsync(CancellationToken ct = default)
        => Done<List<Faction>>(Tables.All("factions").Select(f => new Faction
        {
            FactionId = f.GetProperty("_key").GetInt64(),
            Name = SdeTables.Text(f, "name") ?? "",
            Description = SdeTables.Text(f, "description") ?? "",
            CorporationId = SdeTables.Long(f, "corporationID"),
            MilitiaCorporationId = SdeTables.Long(f, "militiaCorporationID"),
            SolarSystemId = SdeTables.Long(f, "solarSystemID"),
            SizeFactor = SdeTables.Double(f, "sizeFactor"),
            IsUnique = Flag(f, "uniqueName")
        }).OrderBy(f => f.FactionId).ToList());

    public Task<List<Race>?> GetRacesAsync(CancellationToken ct = default)
        => Done<List<Race>>(Tables.All("races").Select(r => new Race
        {
            RaceId = r.GetProperty("_key").GetInt64(),
            Name = SdeTables.Text(r, "name") ?? "",
            Description = SdeTables.Text(r, "description") ?? ""
        }).OrderBy(r => r.RaceId).ToList());

    public Task<List<Bloodline>?> GetBloodlinesAsync(CancellationToken ct = default)
        => Done<List<Bloodline>>(Tables.All("bloodlines").Select(b => new Bloodline
        {
            BloodlineId = b.GetProperty("_key").GetInt64(),
            Name = SdeTables.Text(b, "name") ?? "",
            Description = SdeTables.Text(b, "description") ?? "",
            RaceId = SdeTables.Long(b, "raceID") ?? 0,
            CorporationId = SdeTables.Long(b, "corporationID") ?? 0,
            Charisma = (int)(SdeTables.Long(b, "charisma") ?? 0),
            Intelligence = (int)(SdeTables.Long(b, "intelligence") ?? 0),
            Memory = (int)(SdeTables.Long(b, "memory") ?? 0),
            Perception = (int)(SdeTables.Long(b, "perception") ?? 0),
            Willpower = (int)(SdeTables.Long(b, "willpower") ?? 0)
        }).OrderBy(b => b.BloodlineId).ToList());

    public Task<List<Ancestry>?> GetAncestriesAsync(CancellationToken ct = default)
        => Done<List<Ancestry>>(Tables.All("ancestries").Select(a => new Ancestry
        {
            Id = a.GetProperty("_key").GetInt64(),
            Name = SdeTables.Text(a, "name") ?? "",
            Description = SdeTables.Text(a, "description") ?? "",
            BloodlineId = SdeTables.Long(a, "bloodlineID") ?? 0,
            ShortDescription = SdeTables.Text(a, "shortDescription"),
            IconId = SdeTables.Long(a, "iconID")
        }).OrderBy(a => a.Id).ToList());

    // ---- live (ESI) ----

    public async Task<List<SystemJumps>?> GetSystemJumpsAsync(CancellationToken ct = default)
        => (await GetSystemJumpsPageAsync(ct)).Data;

    internal Task<EsiPage<List<SystemJumps>>> GetSystemJumpsPageAsync(CancellationToken ct)
        => _client.GetPageAsync<List<SystemJumps>>("/universe/system_jumps/", ct);

    internal static async Task<Dictionary<long, T>?> ActivityAsync<T>(Func<Task<EsiPage<List<T>>>> read,
        Func<T, long> systemId, CancellationToken ct)
    {
        var page = await CharacterDataService.TryReadAsync(read, ct);
        return page?.Data is { } rows && CharacterDataService.IsFresh(page)
            ? rows.DistinctBy(systemId).ToDictionary(systemId) : null;
    }

    public async Task<List<SystemKills>?> GetSystemKillsAsync(CancellationToken ct = default)
        => (await GetSystemKillsPageAsync(ct)).Data;

    internal Task<EsiPage<List<SystemKills>>> GetSystemKillsPageAsync(CancellationToken ct)
        => _client.GetPageAsync<List<SystemKills>>("/universe/system_kills/", ct);

    // ---- names (the SDE has none for celestials and stations: build them the way the game does) ----

    private Dictionary<(long System, long Index), string>? _uniquePlanets;

    /// <summary>"Amarr VIII (Oris)": the few planets with their own name, else system + numeral.</summary>
    private string PlanetName(long systemId, long celestialIndex)
    {
        _uniquePlanets ??= Tables.Containing("mapPlanets", "\"uniqueName\"")
            .Where(p => SdeTables.Long(p, "solarSystemID") is not null && SdeTables.Long(p, "celestialIndex") is not null)
            .GroupBy(p => (SdeTables.Long(p, "solarSystemID")!.Value, SdeTables.Long(p, "celestialIndex")!.Value))
            .ToDictionary(g => g.Key, g => SdeTables.Text(g.First(), "uniqueName") ?? "");
        return _uniquePlanets.TryGetValue((systemId, celestialIndex), out var unique) && unique.Length > 0
            ? unique
            : $"{SystemName(systemId)} {Roman(celestialIndex)}";
    }

    // From the loaded SDE slice when it is there, so names do not keep the raw systems table in memory.
    private string SystemName(long systemId)
        => _sde?.Loaded?.Systems.GetValueOrDefault(systemId)?.Name
           ?? (Tables.Find("mapSolarSystems", systemId) is { } s ? SdeTables.Text(s, "name") ?? systemId.ToString() : systemId.ToString());

    /// <summary>"Jita IV - Moon 4 - Caldari Navy Assembly Plant".</summary>
    private string StationName(JsonElement s, JsonElement? operation)
    {
        var where = PlanetName(SdeTables.Long(s, "solarSystemID") ?? 0, SdeTables.Long(s, "celestialIndex") ?? 0);
        if (SdeTables.Long(s, "orbitIndex") is { } moon)
            where += $" - Moon {moon}";
        var corp = SdeTables.Long(s, "ownerID") is { } owner && Tables.Find("npcCorporations", owner) is { } c ? SdeTables.Text(c, "name") : null;
        var op = Flag(s, "useOperationName") && operation is { } o ? SdeTables.Text(o, "operationName") : null;
        return $"{where} - " + string.Join(" ", new[] { corp, op }.Where(x => !string.IsNullOrEmpty(x)));
    }

    internal static string Roman(long n) => n <= 0 ? "" : Format.Roman(n);

    private static Position? Pos(JsonElement e)
        => e.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Object
            ? new Position { X = SdeTables.Double(p, "x") ?? 0, Y = SdeTables.Double(p, "y") ?? 0, Z = SdeTables.Double(p, "z") ?? 0 }
            : null;
}
