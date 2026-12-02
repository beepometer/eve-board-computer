using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>
/// Authenticated, read-only access to a logged-in character's data, plus the
/// lookups needed to make it readable (type names/groups/categories,
/// station and structure names, reference prices).
/// </summary>
public sealed class CharacterDataService
{
    private readonly EsiClient _client;
    private readonly EveSsoService _sso;
    private readonly UniverseService _universe;
    private readonly SearchService _search;
    private readonly MarketService _market;

    public CharacterDataService(EsiClient client, EveSsoService sso, UniverseService universe, SearchService search, MarketService market)
    {
        _client = client;
        _sso = sso;
        _universe = universe;
        _search = search;
        _market = market;
    }

    public UniverseService Universe => _universe;
    public EsiClient Client => _client;
    public SearchService Search => _search;
    public MarketService Market => _market;
    internal IReadOnlyList<StoredCharacter> Characters => _sso.Characters;

    /// <summary>Re-read the login for an already selected pilot. Never fall back to another login.</summary>
    internal StoredCharacter RequireCharacter(long characterId)
        => _sso.Characters.FirstOrDefault(c => c.CharacterId == characterId)
           ?? throw new NotLoggedInException("Pilot signed out.");

    internal const string WaypointScope = "esi-ui.write_waypoint.v1";
    internal const string LocationScope = EsiReadScopes.Location;

    internal async Task SetWaypointAsync(long characterId, long destinationId, bool addWaypoint, bool first, CancellationToken ct,
        Guid? expectedGrant = null, Action? validate = null)
    {
        var pilot = RequireCharacter(characterId);
        if (expectedGrant is { } grant && pilot.GrantId != grant)
            throw new NotLoggedInException("Pilot login changed.");
        if (!pilot.Scopes.Contains(WaypointScope))
            throw new NotLoggedInException($"{pilot.Name}'s login lacks {WaypointScope}. Use eve_auth_login with character '{pilot.Name}' and scope '{WaypointScope}'.");
        var auth = await _sso.GetAuthAsync(characterId, ct);
        await _client.WriteAsync(HttpMethod.Post,
            $"/ui/autopilot/waypoint?destination_id={destinationId}&add_to_beginning={(first ? "true" : "false")}&clear_other_waypoints={(addWaypoint ? "false" : "true")}",
            null, auth, ct, ValidateBeforeSend);

        void ValidateBeforeSend()
        {
            if (expectedGrant is { } expected && RequireCharacter(characterId).GrantId != expected)
                throw new NotLoggedInException("Pilot login changed.");
            validate?.Invoke();
        }
    }

    /// <summary>Pick the character: by name or ID, or the only one logged in.</summary>
    public StoredCharacter ResolveCharacter(string? character)
    {
        if (!_sso.Configured)
            throw new NotLoggedInException("SSO is not configured: set EveSso__ClientId for the MCP server.");
        var all = _sso.Characters;
        if (all.Count == 0)
            throw new NotLoggedInException("No character is logged in. Run eve_auth_login first.");
        if (string.IsNullOrWhiteSpace(character))
            return all.Count == 1
                ? all[0]
                : throw new NotLoggedInException($"Several characters are logged in ({string.Join(", ", all.Select(c => c.Name))}); pass `character`.");
        var c = character.Trim();
        return all.FirstOrDefault(x => long.TryParse(c, out var id)
                   ? x.CharacterId == id : x.Name.Equals(c, StringComparison.OrdinalIgnoreCase))
               ?? throw new NotLoggedInException($"'{character}' is not logged in. Logged in: {string.Join(", ", all.Select(x => x.Name))}.");
    }

    /// <summary>GET /characters/{id}/{suffix} with the character's token.</summary>
    public async Task<T?> GetAsync<T>(StoredCharacter who, string suffix, CancellationToken ct)
        => (await GetPageAsync<T>(who, suffix, ct)).Data;

    internal async Task<Dictionary<string, List<long>>> SearchAsync(StoredCharacter who, string text,
        IEnumerable<string> categories, CancellationToken ct)
        => await GetAsync<Dictionary<string, List<long>>>(who,
            $"search?categories={string.Join(',', categories)}&search={Uri.EscapeDataString(text.Trim())}&strict=false", ct) ?? [];

    internal async Task<string?> CurrentShipAsync(StoredCharacter who, SdeLite? map, CancellationToken ct)
    {
        var ship = await TryReadAsync(() => GetAsync<CharShip>(who, "ship", ct), ct);
        if (ship is null || ship.ShipTypeId <= 0) return null;
        var hull = map?.Types.GetValueOrDefault(ship.ShipTypeId)?.Name
            ?? (await TryReadAsync(() => LookupNamesAsync(who, [ship.ShipTypeId], ct), ct))?.Name(ship.ShipTypeId);
        var name = string.Join(" · ", new[] { hull, ship.ShipName }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
        return name.Length > 0 ? name : $"Type {ship.ShipTypeId}";
    }

    public async Task<EsiPage<T>> GetPageAsync<T>(StoredCharacter who, string suffix, CancellationToken ct)
    {
        var path = $"/characters/{who.CharacterId}/{suffix.TrimStart('/')}";
        var auth = await ReadAuthAsync(who, path, ct);
        return await _client.GetPageAsync<T>(path, auth, ct);
    }

    /// <summary>GET any path with the character's token (path already expanded).</summary>
    public async Task<EsiPage<JsonElement>> GetRawAsync(StoredCharacter who, string path, CancellationToken ct)
    {
        var auth = await ReadAuthAsync(who, path, ct);
        return await _client.GetPageAsync<JsonElement>(path, auth, ct);
    }

    internal async Task<EsiAuth> ReadAuthAsync(StoredCharacter who, string path, CancellationToken ct)
    {
        EsiReadScopes.Require(who, path);
        var auth = await _sso.GetAuthAsync(who.CharacterId, ct);
        if (auth.GrantId != who.GrantId || auth.ScopeKey != EsiAuth.ScopePartition(who.Scopes))
            throw new SsoException("The EVE login changed.");
        return auth;
    }

    /// <summary>All pages of a paginated character route (bounded).</summary>
    public async Task<List<T>> GetAllPagesAsync<T>(StoredCharacter who, string suffix, int maxPages, CancellationToken ct)
    {
        var sep = suffix.Contains('?') ? '&' : '?';
        var first = await GetPageAsync<List<T>>(who, $"{suffix}{sep}page=1", ct);
        var all = new List<T>(first.Data ?? []);
        for (var page = 2; page <= Math.Min(first.TotalPages, maxPages); page++)
            all.AddRange((await GetPageAsync<List<T>>(who, $"{suffix}{sep}page={page}", ct)).Data ?? []);
        return all;
    }

    internal sealed record AssetInventory(IReadOnlyList<CharAsset> Rows, bool Complete, int PagesRead, int? TotalPages)
    {
        internal CharAsset[] Ships(Func<long, bool> isShip) => Rows.Where(a => isShip(a.TypeId)).ToArray();
    }

    internal async Task<AssetInventory> GetAssetsAsync(StoredCharacter who, CancellationToken ct)
    {
        var (page, complete, pagesRead) = await ReadPagesAsync<CharAsset>(who, "assets", 20, keepPartial: true, ct);
        var rows = page?.Data ?? [];
        if (HasUniqueIds(rows, a => a.ItemId))
            return new(rows, complete, pagesRead, page?.TotalPages);
        return new(rows.Where(a => a.ItemId > 0).DistinctBy(a => a.ItemId).ToArray(), false, pagesRead, page?.TotalPages);
    }

    /// <summary>Read one consistent paged result. A truncated or changing result has no complete totals.</summary>
    internal async Task<EsiPage<List<T>>?> GetCompletePagesAsync<T>(StoredCharacter who, string suffix,
        Func<T, long> id, CancellationToken ct)
    {
        var (result, complete, _) = await ReadPagesAsync<T>(who, suffix, 20, keepPartial: false, ct);
        return complete && result?.Data is { } rows && HasUniqueIds(rows, id) ? result : null;
    }

    internal async Task<(List<T>? Items, bool Complete)> GetBoundedPagesAsync<T>(
        StoredCharacter who, string suffix, int maxPages, CancellationToken ct)
    {
        var (result, complete, _) = await ReadPagesAsync<T>(who, suffix, maxPages, keepPartial: true, ct);
        return (result?.Data, complete);
    }

    private async Task<(EsiPage<List<T>>? Result, bool Complete, int PagesRead)> ReadPagesAsync<T>(
        StoredCharacter who, string suffix, int maxPages, bool keepPartial, CancellationToken ct)
    {
        var sep = suffix.Contains('?') ? '&' : '?';
        var first = await GetPageAsync<List<T>>(who, $"{suffix}{sep}page=1", ct);
        if (first.Data is not { } initial || first.TotalPages < 1 || !IsFresh(first)) return (null, false, 0);
        var complete = first.TotalPages <= maxPages;
        if (!complete && !keepPartial) return (null, false, 1);

        var rows = new List<T>(initial);
        if (suffix == "assets" && first.TotalPages > 1 && first.ModifiedAt is null)
            return (keepPartial ? first with { Data = rows } : null, false, 1);
        var expiry = first.FreshUntil ?? first.ExpiresAt;
        var pagesRead = 1;
        for (var page = 2; page <= Math.Min(first.TotalPages, maxPages); page++)
        {
            var next = await TryReadAsync(() => GetPageAsync<List<T>>(who, $"{suffix}{sep}page={page}", ct), ct);
            if (next?.Data is not { Count: > 0 } items || next.TotalPages != first.TotalPages || !IsFresh(next)
                || first.ModifiedAt != next.ModifiedAt)
                return (keepPartial ? first with { Data = rows } : null, false, pagesRead);
            if ((next.FreshUntil ?? next.ExpiresAt) is { } until && (expiry is null || until < expiry)) expiry = until;
            pagesRead++;
            rows.AddRange(items);
        }
        return (first with { Data = rows, FreshUntil = expiry }, complete && (expiry is null || expiry > DateTimeOffset.UtcNow), pagesRead);
    }

    internal async Task<EsiPage<List<CharOrder>>?> GetOpenOrdersPageAsync(StoredCharacter who, CancellationToken ct)
    {
        var page = await GetPageAsync<List<CharOrder>>(who, "orders", ct);
        return IsFresh(page) && page.Data is { } orders && HasUniqueIds(orders, order => order.OrderId) ? page : null;
    }

    private static bool HasUniqueIds<T>(List<T> rows, Func<T, long> id)
    {
        var ids = new HashSet<long>();
        return rows.All(row => id(row) is > 0 and var key && ids.Add(key));
    }

    internal static bool IsFresh<T>(EsiPage<T> page)
        => page.ObservedAt.HasValue
            && ((page.FreshUntil ?? page.ExpiresAt) is not { } expires || expires > DateTimeOffset.UtcNow);

    internal static async Task<T?> TryReadAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        try { return await read(); }
        catch (Exception ex) when (IsReadFailure(ex, ct)) { return default; }
    }

    internal static bool IsReadFailure(Exception ex, CancellationToken ct)
        => !ct.IsCancellationRequested && (ex is EsiApiException or SsoException or HttpRequestException
            or JsonException or IOException or UnauthorizedAccessException or ArgumentException or TimeoutException or OperationCanceledException
            || SdeService.IsInvalidArchive(ex));

    public async Task<long> GetCorporationIdAsync(StoredCharacter who, CancellationToken ct)
    {
        var info = await _client.GetAsync<Models.CharacterPublicInfo>($"/characters/{who.CharacterId}/", ct);
        return info?.CorporationId ?? throw new ArgumentException("Could not read the character's corporation.");
    }

    // ---- readable lookups ----

    public sealed record TypeMeta(long TypeId, string Name, long GroupId, string? GroupName, long CategoryId, double? Volume);

    /// <summary>Name, group and category per type (ESI caches these for a long time).</summary>
    public async Task<Dictionary<long, TypeMeta>> GetTypeMetaAsync(IEnumerable<long> typeIds, CancellationToken ct)
    {
        var ids = typeIds.Distinct().ToList();
        // Name, group, category and volume are all in the in-memory static data: no file reads
        if (await _universe.LiteAsync(ct) is { } lite)
            return ids.Where(lite.Types.ContainsKey).ToDictionary(id => id, id =>
            {
                var t = lite.Types[id];
                var g = lite.Groups.GetValueOrDefault(t.GroupId);
                return new TypeMeta(id, t.Name, t.GroupId, g?.Name, g?.CategoryId ?? -1, t.Volume);
            });
        using var gate = new SemaphoreSlim(8);
        var types = await Task.WhenAll(ids.Select(async id =>
        {
            await gate.WaitAsync(ct);
            try { return await _universe.GetTypeAsync(id, ct); }
            catch (EsiApiException) { return null; }
            finally { gate.Release(); }
        }));
        var groupIds = types.OfType<Models.EveType>().Select(t => t.GroupId).Distinct().ToList();
        var groups = await Task.WhenAll(groupIds.Select(async gid =>
        {
            await gate.WaitAsync(ct);
            try { return await _universe.GetGroupAsync(gid, ct); }
            catch (EsiApiException) { return null; }
            finally { gate.Release(); }
        }));
        var groupById = groups.OfType<Models.ItemGroup>().ToDictionary(g => g.GroupId);
        return types.OfType<Models.EveType>().ToDictionary(t => t.TypeId, t =>
        {
            groupById.TryGetValue(t.GroupId, out var g);
            return new TypeMeta(t.TypeId, t.Name, t.GroupId, g?.Name, g?.CategoryId ?? -1, t.Volume);
        });
    }

    /// <summary>
    /// Resolve static names locally, public names through ESI, and player structures
    /// with the character's token and the structure's access controls.
    /// </summary>
    internal async Task<NameLookup> LookupNamesAsync(StoredCharacter who, IEnumerable<long> ids, CancellationToken ct)
    {
        var distinct = ids.Distinct().ToArray();
        var publicIds = distinct.Where(id => id < SearchService.FirstPlayerItemId).ToArray();
        var staticNames = new NameLookup();
        string? staticProblem = null;
        try
        {
            if (publicIds.Length > 0 && await _universe.LiteAsync(ct) is { } lite)
            {
                foreach (var id in publicIds)
                {
                    ct.ThrowIfCancellationRequested();
                    var (name, category) = await StaticNameAsync(lite, id, ct);
                    if (!string.IsNullOrWhiteSpace(name))
                        staticNames.Add(id, name, category);
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException || SdeService.IsInvalidArchive(ex))
        {
            staticProblem = $"Static data name lookup failed ({ex.Message})";
        }

        var unresolved = publicIds.Where(id => !staticNames.Entries.ContainsKey(id)).ToArray();
        var names = await _search.LookupPublicNamesAsync(unresolved, ct);
        foreach (var (id, entry) in staticNames.Entries)
            names.Entries[id] = entry;
        if (staticProblem is not null)
            names.Report(unresolved, staticProblem);

        const int maxStructures = 20;
        // Spawned item IDs cover player structures as well as other items.
        var structures = distinct.Where(id => id >= SearchService.FirstPlayerItemId).ToArray();
        names.Report(structures.Skip(maxStructures), "Structure name lookup limit reached");
        if (structures.Length == 0)
            return names;

        EsiAuth auth;
        try
        {
            auth = await ReadAuthAsync(who, $"/universe/structures/{structures[0]}", ct);
        }
        catch (Exception ex) when (IsReadFailure(ex, ct))
        {
            names.Report(structures.Take(maxStructures), $"Structure name lookup could not authenticate ({ex.Message})");
            return names;
        }

        foreach (var id in structures.Take(maxStructures))
        {
            try
            {
                var structure = await GetStructureAsync(id, auth, ct);
                if (!string.IsNullOrWhiteSpace(structure?.Name))
                    names.Add(id, structure.Name, "structure");
                else
                    names.Report([id], "ESI structure lookup returned no name");
            }
            catch (EsiApiException ex)
            {
                names.Report([id], $"ESI structure name lookup failed ({ex.Message})");
            }
            catch (JsonException)
            {
                names.Report([id], "ESI structure name lookup returned unreadable JSON");
            }
        }
        return names;
    }

    private async Task<(string? Name, string Category)> StaticNameAsync(SdeLite sde, long id, CancellationToken ct)
    {
        if (sde.Types.TryGetValue(id, out var type))
            return (type.Name, "inventory_type");
        if (sde.Systems.TryGetValue(id, out var system))
            return (system.Name, "solar_system");
        if (sde.CorpNames.TryGetValue(id, out var corp))
            return (corp, "corporation");
        if (sde.RegionNames.TryGetValue(id, out var region))
            return (region, "region");
        if (sde.StationSystem.ContainsKey(id))
            return ((await _universe.GetStationAsync(id, ct))?.Name, "station");
        return (null, "");
    }

    internal async Task<StructureInfo?> GetStructureAsync(StoredCharacter who, long id, CancellationToken ct)
        => await GetStructureAsync(id, await ReadAuthAsync(who, $"/universe/structures/{id}", ct), ct);

    private Task<StructureInfo?> GetStructureAsync(long id, EsiAuth auth, CancellationToken ct)
        => _client.GetAsync<StructureInfo>($"/universe/structures/{id}/", auth, ct);

    internal sealed record StructureInfo(string? Name, [property: JsonPropertyName("solar_system_id")] long SystemId);

    /// <summary>CCP reference prices (average, else adjusted) — good enough for asset valuation.</summary>
    public Task<Dictionary<long, double>> GetReferencePricesAsync(CancellationToken ct)
        => _market.ReferencePricesAsync(PriceBasis.Estimate, ct);
}

// ---- character endpoint models (only the fields the tools use) ----

public sealed class CharLocation
{
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("station_id")] public long? StationId { get; set; }
    [JsonPropertyName("structure_id")] public long? StructureId { get; set; }
}

public sealed class CharShip
{
    [JsonPropertyName("ship_type_id")] public long ShipTypeId { get; set; }
    [JsonPropertyName("ship_item_id")] public long ShipItemId { get; set; }
    [JsonPropertyName("ship_name")] public string ShipName { get; set; } = "";
}

public sealed class CharOnline
{
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("last_login")] public DateTime? LastLogin { get; set; }
    [JsonPropertyName("last_logout")] public DateTime? LastLogout { get; set; }
    [JsonPropertyName("logins")] public int? Logins { get; set; }
}

public sealed class CharSkills
{
    [JsonPropertyName("skills")] public List<CharSkill> Skills { get; set; } = [];
    [JsonPropertyName("total_sp")] public long TotalSp { get; set; }
    [JsonPropertyName("unallocated_sp")] public long? UnallocatedSp { get; set; }
}

public sealed class CharSkill
{
    [JsonPropertyName("skill_id")] public long SkillId { get; set; }
    [JsonPropertyName("active_skill_level")] public int ActiveLevel { get; set; }
    [JsonPropertyName("trained_skill_level")] public int TrainedLevel { get; set; }
    [JsonPropertyName("skillpoints_in_skill")] public long Skillpoints { get; set; }
}

public sealed class SkillQueueEntry
{
    [JsonPropertyName("skill_id")] public long SkillId { get; set; }
    [JsonPropertyName("finished_level")] public int FinishedLevel { get; set; }
    [JsonPropertyName("queue_position")] public int QueuePosition { get; set; }
    [JsonPropertyName("start_date")] public DateTime? StartDate { get; set; }
    [JsonPropertyName("finish_date")] public DateTime? FinishDate { get; set; }
    [JsonPropertyName("level_start_sp")] public long? LevelStartSp { get; set; }
    [JsonPropertyName("level_end_sp")] public long? LevelEndSp { get; set; }
    [JsonPropertyName("training_start_sp")] public long? TrainingStartSp { get; set; }

    internal bool CompletedAt(DateTime now) => FinishDate <= now;

    internal long? RemainingSpAt(DateTime now)
    {
        if (LevelEndSp is not { } end) return null;
        if (CompletedAt(now)) return 0;
        var remaining = Math.Max(0, end - (TrainingStartSp ?? LevelStartSp ?? 0));
        if (StartDate is { } start && FinishDate is { } finish && start < now && finish > now)
            return (long)Math.Round(remaining * ((finish - now).TotalSeconds / (finish - start).TotalSeconds));
        return remaining;
    }
}

public sealed class CharAttributes
{
    [JsonPropertyName("charisma")] public int Charisma { get; set; }
    [JsonPropertyName("intelligence")] public int Intelligence { get; set; }
    [JsonPropertyName("memory")] public int Memory { get; set; }
    [JsonPropertyName("perception")] public int Perception { get; set; }
    [JsonPropertyName("willpower")] public int Willpower { get; set; }
    [JsonPropertyName("bonus_remaps")] public int? BonusRemaps { get; set; }
    [JsonPropertyName("accrued_remap_cooldown_date")] public DateTime? RemapAvailable { get; set; }

    internal TrainingAttributes TrainingValues() => new(Charisma, Intelligence, Memory, Perception, Willpower);
}

public sealed class CharAsset
{
    [JsonPropertyName("item_id")] public long ItemId { get; set; }
    [JsonPropertyName("type_id")] public long TypeId { get; set; }
    [JsonPropertyName("location_id")] public long LocationId { get; set; }
    [JsonPropertyName("location_type")] public string LocationType { get; set; } = "";
    [JsonPropertyName("location_flag")] public string LocationFlag { get; set; } = "";
    [JsonPropertyName("quantity")] public long Quantity { get; set; }
    [JsonPropertyName("is_singleton")] public bool IsSingleton { get; set; }
    [JsonPropertyName("is_blueprint_copy")] public bool? IsBlueprintCopy { get; set; }
}

public sealed class CharFitting
{
    [JsonPropertyName("fitting_id")] public long FittingId { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("ship_type_id")] public long ShipTypeId { get; set; }
    [JsonPropertyName("items")] public List<CharFittingItem> Items { get; set; } = [];
}

public sealed class CharFittingItem
{
    [JsonPropertyName("type_id")] public long TypeId { get; set; }
    [JsonPropertyName("flag")] public string Flag { get; set; } = "";
    [JsonPropertyName("quantity")] public long Quantity { get; set; }
}

public sealed class WalletJournalEntry
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("date")] public DateTime Date { get; set; }
    [JsonPropertyName("ref_type")] public string RefType { get; set; } = "";
    [JsonPropertyName("amount")] public double? Amount { get; set; }
    [JsonPropertyName("balance")] public double? Balance { get; set; }
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("context_id")] public long? ContextId { get; set; }
    [JsonPropertyName("context_id_type")] public string? ContextIdType { get; set; }
}

public sealed class WalletTransaction
{
    [JsonPropertyName("transaction_id")] public long Id { get; set; }
    [JsonPropertyName("journal_ref_id")] public long JournalRefId { get; set; }
    [JsonPropertyName("type_id")] public long TypeId { get; set; }
    [JsonPropertyName("quantity")] public long Quantity { get; set; }
    [JsonPropertyName("unit_price")] public decimal UnitPrice { get; set; }
    [JsonPropertyName("is_buy")] public bool IsBuy { get; set; }
    [JsonPropertyName("is_personal")] public bool IsPersonal { get; set; }
    [JsonPropertyName("location_id")] public long LocationId { get; set; }
    [JsonPropertyName("date")] public DateTimeOffset Date { get; set; }
}

public class CharOrder
{
    [JsonPropertyName("order_id")] public long OrderId { get; set; }
    [JsonPropertyName("type_id")] public long TypeId { get; set; }
    [JsonPropertyName("region_id")] public long RegionId { get; set; }
    [JsonPropertyName("location_id")] public long LocationId { get; set; }
    [JsonPropertyName("price")] public double Price { get; set; }
    [JsonPropertyName("volume_remain")] public long VolumeRemain { get; set; }
    [JsonPropertyName("volume_total")] public long VolumeTotal { get; set; }
    [JsonPropertyName("is_buy_order")] public bool? IsBuyOrder { get; set; }
    [JsonPropertyName("issued")] public DateTime Issued { get; set; }
    [JsonPropertyName("duration")] public int Duration { get; set; }
    [JsonPropertyName("escrow")] public double? Escrow { get; set; }
    [JsonPropertyName("range")] public string? Range { get; set; }
    [JsonPropertyName("is_corporation")] public bool IsCorporation { get; set; }
}

public sealed class ClosedCharOrder : CharOrder
{
    [JsonPropertyName("state")] public string State { get; set; } = "";
}

public sealed class CharClones
{
    [JsonPropertyName("home_location")] public CloneLocation? HomeLocation { get; set; }
    [JsonPropertyName("jump_clones")] public List<JumpClone> JumpClones { get; set; } = [];
    [JsonPropertyName("last_clone_jump_date")] public DateTime? LastCloneJump { get; set; }
}

public sealed class CloneLocation
{
    [JsonPropertyName("location_id")] public long LocationId { get; set; }
    [JsonPropertyName("location_type")] public string LocationType { get; set; } = "";
}

public sealed class JumpClone
{
    [JsonPropertyName("jump_clone_id")] public long JumpCloneId { get; set; }
    [JsonPropertyName("location_id")] public long LocationId { get; set; }
    [JsonPropertyName("implants")] public List<long> Implants { get; set; } = [];
    [JsonPropertyName("name")] public string? Name { get; set; }
}

public sealed class MiningEntry
{
    [JsonPropertyName("date")] public string Date { get; set; } = "";
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("type_id")] public long TypeId { get; set; }
    [JsonPropertyName("quantity")] public long Quantity { get; set; }
}

public sealed class IndustryJob
{
    [JsonPropertyName("job_id")] public long JobId { get; set; }
    [JsonPropertyName("activity_id")] public int ActivityId { get; set; }
    [JsonPropertyName("blueprint_type_id")] public long BlueprintTypeId { get; set; }
    [JsonPropertyName("product_type_id")] public long? ProductTypeId { get; set; }
    [JsonPropertyName("runs")] public int Runs { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("cost")] public double? Cost { get; set; }
    [JsonPropertyName("start_date")] public DateTime StartDate { get; set; }
    [JsonPropertyName("end_date")] public DateTime EndDate { get; set; }
    [JsonPropertyName("facility_id")] public long FacilityId { get; set; }

    internal bool ReadyAt(DateTime now) => Status == "ready" || Status == "active" && EndDate <= now;
}
