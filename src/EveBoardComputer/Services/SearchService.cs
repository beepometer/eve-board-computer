using EveBoardComputer.Esi;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>
/// Service for resolving EVE names ↔ IDs.
/// </summary>
public sealed class SearchService
{
    private readonly EsiClient _client;

    public SearchService(EsiClient client) => _client = client;

    /// <summary>
    /// Resolve a set of names to IDs. Only exact matches are returned.
    /// Supported categories: agents, alliances, characters, constellations,
    /// corporations, factions, inventory_types, regions, stations, systems.
    /// </summary>
    public Task<UniverseIdsResult?> ResolveNamesToIdsAsync(List<string> names, CancellationToken ct = default)
        => _client.PostAsync<UniverseIdsResult>("/universe/ids/", names, ct);

    /// <summary>
    /// Resolve a set of IDs to names and categories.
    /// Supported: Characters, Corporations, Alliances, Stations, Solar Systems,
    /// Constellations, Regions, Types, Factions.
    /// </summary>
    public Task<List<UniverseName>?> ResolveIdsToNamesAsync(List<long> ids, CancellationToken ct = default)
        => _client.PostAsync<List<UniverseName>>("/universe/names/", ids, ct);

    /// <summary>
    /// Best-effort ID → name lookup for decorating tool output. Chunks by the
    /// ESI limit of 1000 IDs; on an ESI failure returns what it has so far
    /// (names are a convenience, never a reason to fail the calling tool).
    /// </summary>
    public async Task<Dictionary<long, string>> TryGetNamesAsync(IEnumerable<long> ids, CancellationToken ct = default)
    {
        var result = new Dictionary<long, string>();
        // /universe/names/ rejects the whole batch if any ID is unresolvable;
        // player structures (IDs above int range) never resolve there, so skip them
        var distinct = ids.Where(id => id is > 0 and < 2_147_483_648).Distinct().ToList();
        for (var i = 0; i < distinct.Count; i += 1000)
        {
            try
            {
                var names = await ResolveIdsToNamesAsync(distinct.Skip(i).Take(1000).ToList(), ct);
                foreach (var n in names ?? [])
                    result[n.Id] = n.Name;
            }
            catch (EsiApiException)
            {
                break;
            }
        }
        return result;
    }
}
