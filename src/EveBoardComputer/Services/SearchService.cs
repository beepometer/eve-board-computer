using System.Text.Json;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Services;

/// <summary>
/// Service for resolving EVE names ↔ IDs.
/// </summary>
public sealed class SearchService(EsiClient client, ILogger<SearchService>? logger = null) : IDisposable
{
    internal const int MaxIdsPerRequest = 1000;
    // CCP reserves this range for spawned items, including player structures.
    internal const long FirstPlayerItemId = 1_000_000_000_000;

    // At most 20 follow-up calls isolate one invalid ID in a full 1,000-ID batch.
    // Bound the total work if many IDs are invalid or the route is returning 404s.
    private const int MaxSplitRequests = 24;
    private readonly MemoryCache _names = new(new MemoryCacheOptions { SizeLimit = 10_000 });

    public void Dispose() => _names.Dispose();

    /// <summary>Resolve names (exact, any category) to IDs via ESI; falls back to the SDE for systems/types.</summary>
    internal async Task<Dictionary<string, (long Id, string Category)>> ResolveExactAsync(
        SdeLite? sde, IEnumerable<string> names, CancellationToken ct, bool placesFirst = false)
    {
        var list = names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Dictionary<string, (long, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in list)
            if (long.TryParse(n, out var id))
                result[n] = (id, "id");
        var lookup = list.Where(n => !result.ContainsKey(n)).ToList();
        if (lookup.Count > 0)
        {
            var r = await ResolveNamesToIdsAsync(lookup, ct);
            void Take(List<Models.IdNamePair>? pairs, string cat)
            {
                foreach (var p in pairs ?? [])
                    result.TryAdd(p.Name, (p.Id, cat));
            }
            // A name can exist in several categories (there is a character called "Jita"):
            // windows/destinations want places and items first, mail/contacts/fleet want people first
            if (placesFirst)
            {
                Take(r?.Systems, "solar_system");
                Take(r?.Stations, "station");
                Take(r?.InventoryTypes, "inventory_type");
                Take(r?.Regions, "region");
                Take(r?.Constellations, "constellation");
                Take(r?.Factions, "faction");
            }
            Take(r?.Characters, "character");
            Take(r?.Corporations, "corporation");
            Take(r?.Alliances, "alliance");
            Take(r?.Systems, "solar_system");
            Take(r?.Stations, "station");
            Take(r?.InventoryTypes, "inventory_type");
            Take(r?.Regions, "region");
            Take(r?.Constellations, "constellation");
            Take(r?.Factions, "faction");
            Take(r?.Agents, "agent");
        }
        if (sde is not null)
            foreach (var n in list.Where(n => !result.ContainsKey(n)))
            {
                if (sde.SystemByName.TryGetValue(n, out var sid)) result[n] = (sid, "solar_system");
                else if (sde.TryResolveType(n, fuzzy: true) is { } t) result[n] = (t.Id, "inventory_type");
            }
        return result;
    }

    /// <summary>
    /// Resolve exact names to IDs and report any unmatched inputs.
    /// Supported categories: agents, alliances, characters, constellations,
    /// corporations, factions, inventory_types, regions, stations, systems.
    /// </summary>
    public async Task<UniverseIdsResult?> ResolveNamesToIdsAsync(List<string> names, CancellationToken ct = default)
    {
        var matches = await client.PostAsync<UniverseIdsResult>("/universe/ids/", names, ct);
        if (matches is null) return null;
        var requested = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<IdNamePair>? Exact(List<IdNamePair>? pairs)
        {
            var exact = pairs?.Where(p => requested.Contains(p.Name.Trim())).ToList();
            if (exact is not { Count: > 0 }) return null;
            matched.UnionWith(exact.Select(p => p.Name.Trim()));
            return exact;
        }
        return new UniverseIdsResult
        {
            Agents = Exact(matches.Agents), Alliances = Exact(matches.Alliances), Characters = Exact(matches.Characters),
            Constellations = Exact(matches.Constellations), Corporations = Exact(matches.Corporations),
            Factions = Exact(matches.Factions), InventoryTypes = Exact(matches.InventoryTypes),
            Regions = Exact(matches.Regions), Stations = Exact(matches.Stations), Systems = Exact(matches.Systems),
            Unresolved = names.Where(n => !matched.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    /// <summary>
    /// Resolve a set of IDs to names and categories.
    /// Supported: Characters, Corporations, Alliances, Stations, Solar Systems,
    /// Constellations, Regions, Types, Factions.
    /// </summary>
    private Task<List<UniverseName>?> ResolveIdsToNamesAsync(long[] ids, CancellationToken ct)
        => ids.Length == 0
            ? Task.FromResult<List<UniverseName>?>([])
            : client.PostAsync<List<UniverseName>>("/universe/names/", ids, ct);

    /// <summary>
    /// Best-effort lookup for callers that only need names. Reports misses in the app log.
    /// </summary>
    public async Task<Dictionary<long, string>> TryGetNamesAsync(IEnumerable<long> ids, CancellationToken ct = default)
    {
        var result = await LookupPublicNamesAsync(ids.Where(id => id > 0), ct);
        if (logger is not null && result.Unavailable is { } problems)
            logger.LogWarning("ESI name lookup incomplete: {Problems}", string.Join(" | ", problems));
        return result.Entries.ToDictionary(pair => pair.Key, pair => pair.Value.Name);
    }

    internal async Task<Dictionary<long, string>> TryGetCachedNamesAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var names = new Dictionary<long, string>();
        var missing = new List<long>();
        foreach (var id in ids.Where(id => id > 0).Distinct())
        {
            if (_names.Get<string>(id) is { } name) names.Add(id, name);
            else missing.Add(id);
        }
        if (missing.Count == 0) return names;

        foreach (var (id, name) in await TryGetNamesAsync(missing, ct))
        {
            _names.Set(id, name, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
            names[id] = name;
        }
        return names;
    }

    internal async Task<NameLookup> LookupPublicNamesAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        var result = new NameLookup();
        var distinct = ids.Distinct().ToArray();
        static bool IsPublicId(long id) => id is > 0 and < FirstPlayerItemId;
        result.Report(distinct.Where(id => !IsPublicId(id)), "Public ESI name lookup does not support this ID");
        var pending = new Queue<long[]>(distinct.Where(IsPublicId).Chunk(MaxIdsPerRequest));
        var splitRequests = 0;
        while (pending.TryDequeue(out var batch))
        {
            ct.ThrowIfCancellationRequested();
            List<UniverseName>? names;
            try
            {
                names = await ResolveIdsToNamesAsync(batch, ct);
            }
            catch (EsiApiException ex)
            {
                result.Report(batch, $"ESI /universe/names failed ({ex.Message})");
                continue;
            }
            catch (JsonException)
            {
                result.Report(batch, "ESI /universe/names returned unreadable JSON");
                continue;
            }

            // EsiClient maps 404 to null. ESI can reject the entire batch if just one ID is unknown.
            if (names is null && batch.Length > 1 && splitRequests < MaxSplitRequests)
            {
                var middle = batch.Length / 2;
                pending.Enqueue(batch[..middle]);
                pending.Enqueue(batch[middle..]);
                splitRequests += 2;
                continue;
            }

            foreach (var name in names ?? [])
                if (name is not null && !string.IsNullOrWhiteSpace(name.Name))
                    result.Entries[name.Id] = name;
            result.Report(batch.Where(id => !result.Entries.ContainsKey(id)),
                names is null && batch.Length > 1
                    ? "ESI /universe/names rejected the batch and the lookup retry limit was reached"
                    : "ESI /universe/names returned no name");
        }
        return result;
    }
}
