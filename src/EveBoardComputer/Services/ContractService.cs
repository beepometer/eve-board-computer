using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

public sealed class PublicContract
{
    [JsonPropertyName("contract_id")] public long ContractId { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("price")] public double Price { get; set; }
    [JsonPropertyName("reward")] public double Reward { get; set; }
    [JsonPropertyName("buyout")] public double? Buyout { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("start_location_id")] public long StartLocationId { get; set; }
    [JsonPropertyName("date_issued")] public DateTime DateIssued { get; set; }
    [JsonPropertyName("date_expired")] public DateTime DateExpired { get; set; }
    [JsonPropertyName("issuer_id")] public long IssuerId { get; set; }
    [JsonPropertyName("volume")] public double Volume { get; set; }
}

public sealed class ContractItem
{
    [JsonPropertyName("record_id")] public long RecordId { get; set; }
    [JsonPropertyName("type_id")] public long TypeId { get; set; }
    [JsonPropertyName("quantity")] public long Quantity { get; set; }
    [JsonPropertyName("is_included")] public bool IsIncluded { get; set; }
    [JsonPropertyName("is_blueprint_copy")] public bool? IsBlueprintCopy { get; set; }
    [JsonPropertyName("runs")] public int? Runs { get; set; }
    [JsonPropertyName("material_efficiency")] public int? MaterialEfficiency { get; set; }
}

/// <summary>Systems and regions covered by a finder query. The trading board searches a whole region.</summary>
internal sealed record ContractArea(long[] Regions, long[]? Systems, bool Structures)
{
    internal static ContractArea Around(SdeLite sde, IEnumerable<long> systems, bool includeLowsec, bool structures)
    {
        var ids = systems.Distinct().ToArray();
        var regions = ids.Select(s => sde.Systems.GetValueOrDefault(s)?.RegionId ?? 0).Where(r => r != 0).Distinct().Order().ToArray();
        return new(regions, ids.Where(s => includeLowsec || Galaxy.IsHighSec(sde, s)).Order().ToArray(), structures);
    }

    internal bool Contains(SdeLite sde, PublicContract c) => sde.StationSystem.TryGetValue(c.StartLocationId, out var system)
        ? Systems is null || Array.BinarySearch(Systems, system) >= 0 : Structures;
}

internal sealed record ContractRegion(List<PublicContract> Listings, Dictionary<long, List<ContractItem>> Items,
    bool Complete, bool Capped, DateTimeOffset? Observed, DateTimeOffset? Expires)
{
    public HashSet<long> CappedContents { get; init; } = [];
}

/// <summary>The selected public contracts source for the tool, watch and trading board.</summary>
public sealed class ContractService
{
    private readonly SettingsStore _settings;
    private readonly EveRefContracts _eveRef;
    private readonly EsiContractCache _esi;

    private readonly TimeProvider _clock;
    private readonly RemoteBoardComputer? _remote;

    internal ContractService(SettingsStore settings, EveRefContracts eveRef, EsiContractCache esi, TimeProvider clock, RemoteBoardComputer? remote = null)
        => (_settings, _eveRef, _esi, _clock, _remote) = (settings, eveRef, esi, clock, remote);

    public sealed record Scan(List<(PublicContract Contract, List<ContractItem> Items)> Contracts, int Listed, int Known, bool ListingsComplete,
        int CappedRegions, int RetryableContents, DateTimeOffset? ObservedAt, DateTimeOffset? FreshUntil, DateTimeOffset? SnapshotAt,
        int? SnapshotAgeMinutes, string? Note)
    {
        public bool Complete => ListingsComplete && Known == Listed;
    }

    internal static bool Eligible(PublicContract c) => Eligible(c, DateTime.UtcNow);
    internal static bool Eligible(PublicContract c, DateTime now) => c.DateExpired > now
        && (c.Type == "item_exchange" || c.Type == "auction" && c.Buyout is > 0);

    internal async Task<Scan> ScanAsync(ContractArea area, Func<PublicContract, bool> keep, CancellationToken ct)
    {
        EveRefContracts.Snapshot? snapshot = null;
        var config = _settings.Current;
        string? note = null;
        if (config.ContractSource == ContractSource.EveRef)
            snapshot = await _eveRef.GetAsync(ct);
        else if (config.Enabled)
        {
            _esi.Request(area);
            _remote?.WakeForContractPrefetch();
        }
        else note = "Turn on the board computer to refresh ESI contracts.";

        var now = _clock.GetUtcNow();
        var listings = new HashSet<long>();
        var contracts = new List<(PublicContract, List<ContractItem>)>();
        int known = 0, capped = 0, retryable = 0;
        var complete = true;
        DateTimeOffset? observed = snapshot?.At, expires = snapshot?.Expires;
        foreach (var id in area.Regions)
        {
            ct.ThrowIfCancellationRequested();
            var region = snapshot is null ? _esi.Read(id) : snapshot.Regions.GetValueOrDefault(id);
            if (region is null)
            {
                complete &= snapshot is not null; // A full snapshot can have empty regions.
                continue;
            }
            complete &= region.Complete && (snapshot is not null || region.Expires > now);
            if (region.Capped) capped++;
            if (observed is null || region.Observed < observed) observed = region.Observed;
            if (expires is null || region.Expires < expires) expires = region.Expires;
            foreach (var c in region.Listings.Where(c => Eligible(c, now.UtcDateTime)).Where(keep))
            {
                if (!listings.Add(c.ContractId)) continue;
                if (region.Items.TryGetValue(c.ContractId, out var items))
                {
                    known++;
                    if (items.Count > 0) contracts.Add((c, items));
                }
                else if (snapshot is null && !region.CappedContents.Contains(c.ContractId)) retryable++;
            }
        }
        return new(contracts, listings.Count, known, complete,
            capped, retryable, observed, expires, snapshot?.At,
            snapshot is null ? null : Math.Max(0, (int)(now - snapshot.At).TotalMinutes), note);
    }
}

/// <summary>What a contract's contents are worth, and the catches to warn about. Pure, for tests.</summary>
public static partial class ContractAppraiser
{
    public sealed record Line(string Name, long Quantity, double? UnitValue, string? Note);

    public sealed record Appraisal(
        double Price, double? Value, double? ResaleValue, double? Profit, double? DiscountPct,
        List<Line> Included, List<Line> Asked, List<string> Warnings, bool Unvalued)
    {
        public bool NeedsItems => Asked.Any(a => a.UnitValue is null);
    }

    internal static bool IsMutated(SdeLite sde, long typeId) =>
        sde.Types.GetValueOrDefault(typeId)?.Name.StartsWith("Abyssal ", StringComparison.OrdinalIgnoreCase) == true
        || sde.Types.TryGetValue(typeId, out var type)
            && sde.Groups.GetValueOrDefault(type.GroupId)?.Name.Contains("Mutated", StringComparison.OrdinalIgnoreCase) == true;

    /// <param name="sell">Cost to buy each type now (hub sell price).</param>
    /// <param name="buy">What each type sells for instantly (hub buy price).</param>
    public static Appraisal Appraise(PublicContract c, List<ContractItem> items, SdeLite sde,
        IReadOnlyDictionary<long, double> sell, IReadOnlyDictionary<long, double> buy)
    {
        var price = c.Type == "auction" ? c.Buyout ?? c.Price : c.Price;
        var warnings = new List<string>();
        string Name(long t) => sde.Types.GetValueOrDefault(t)?.Name ?? $"type {t}";

        Line Value(ContractItem i, out double? v, out double? r)
        {
            v = r = null;
            if (i.IsBlueprintCopy == true)
                return new Line(Name(i.TypeId) + " (copy)", i.Quantity, null, $"blueprint copy, {i.Runs} runs: no market price");
            if (IsMutated(sde, i.TypeId))
                return new Line(Name(i.TypeId), i.Quantity, null, "mutated (abyssal) module: its rolled stats decide the price");
            if (buy.TryGetValue(i.TypeId, out var bid) && double.IsFinite(bid) && bid > 0)
                r = bid * i.Quantity;
            if (!sell.TryGetValue(i.TypeId, out var unit) || !double.IsFinite(unit) || unit <= 0)
                return new Line(Name(i.TypeId), i.Quantity, null, "no market price");
            v = unit * i.Quantity;
            return new Line(Name(i.TypeId), i.Quantity, Math.Round(unit, 2), null);
        }

        double? value = 0, resale = 0;
        var included = new List<Line>();
        foreach (var i in items.Where(i => i.IsIncluded))
        {
            var line = Value(i, out var v, out var r);
            value += v;
            resale += r;
            included.Add(line);
        }
        var asked = new List<Line>();
        double? askedValue = 0;
        foreach (var i in items.Where(i => !i.IsIncluded))
        {
            var line = Value(i, out var v, out _);
            askedValue += v;
            asked.Add(line);
        }
        if (asked.Count > 0)
        {
            var summary = string.Join(", ", asked.Select(a => $"{a.Quantity}× {a.Name}"));
            warnings.Add(askedValue is { } known
                ? $"You must also hand over {summary} (worth {Format.Isk(known)})."
                : $"You must also hand over {summary} (market value unknown).");
        }

        // A title that names something the contract does not contain (a ship "sold" as its blueprint copy, a look-alike)
        if (!string.IsNullOrWhiteSpace(c.Title) && TitleNames(c.Title, sde) is { } named)
        {
            var contains = items.Where(i => i.IsIncluded).ToList();
            if (!contains.Any(i => i.TypeId == named && i.IsBlueprintCopy != true))
            {
                var copy = contains.FirstOrDefault(i => i.IsBlueprintCopy == true && Name(i.TypeId).StartsWith(Name(named), StringComparison.OrdinalIgnoreCase));
                warnings.Add(copy is not null
                    ? $"The title says {Name(named)}, but the contract holds only a blueprint copy of it, not the item."
                    : $"The title says {Name(named)}, but the contract does not contain one: check every line before accepting.");
            }
        }
        var copies = items.Where(i => i.IsIncluded && i.IsBlueprintCopy == true).ToList();
        if (copies.Count > 0 && copies.Count == items.Count(i => i.IsIncluded))
            warnings.Add("Blueprint copies only: not valued (no market price).");
        if (c.Type == "auction")
            warnings.Add("Auction: the price shown is the buyout.");
        if (c.DateExpired < DateTime.UtcNow.AddHours(2))
            warnings.Add($"Expires {c.DateExpired:HH:mm} UTC.");

        var net = value - askedValue;
        var discount = net is { } n && value is { } replacement
            ? replacement > 0 ? Math.Round(100 * (n - price) / replacement, 1) : 0 : (double?)null;
        return new Appraisal(price, Rounded(net), Rounded(resale - askedValue), Rounded(net - price),
            discount, included, asked, warnings, value is null);

        static double? Rounded(double? amount) => amount is { } known ? Math.Round(known) : null;
    }

    /// <summary>The longest item or ship name in the title (whole words), if any.</summary>
    internal static long? TitleNames(string title, SdeLite sde)
    {
        var words = Word().Matches(title).Select(m => m.Value).ToList();
        for (var n = Math.Min(5, words.Count); n >= 1; n--)
            for (var s = 0; s + n <= words.Count; s++)
            {
                var phrase = string.Join(' ', words.Skip(s).Take(n));
                if (phrase.Length >= 4 && sde.TypeByName.TryGetValue(phrase, out var id) && sde.Types.TryGetValue(id, out var t) && t.Published
                    && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId is 6 or 7 or 87) // ships, modules, fighters
                    return id;
            }
        return null;
    }

    [GeneratedRegex(@"[\p{L}\p{N}'\-]+")]
    private static partial Regex Word();
}
