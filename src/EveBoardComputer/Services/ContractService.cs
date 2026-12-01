using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging;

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

/// <summary>
/// Public contracts (ESI, refreshed every 30 minutes) with their contents. A contract's contents
/// never change, so they are fetched once and kept on disk until the contract expires: the first
/// scan of a busy region takes a while, later ones only fetch new contracts.
/// </summary>
public sealed class ContractService
{
    private readonly EsiClient _esi;
    private readonly ILogger<ContractService> _logger;
    private readonly string _cacheFile;
    private readonly ConcurrentDictionary<long, Cached> _items = new();
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private bool _loaded;

    public sealed record Cached(DateTime Expires, List<ContractItem> Items);

    public ContractService(EsiClient esi, ILogger<ContractService> logger, string? folder = null)
    {
        _esi = esi;
        _logger = logger;
        _cacheFile = Path.Combine(folder ?? DataPaths.Root, "contract-items.json.gz");
    }

    public sealed record Scan(List<(PublicContract Contract, List<ContractItem> Items)> Contracts, int Listed, int Known, bool ListingsComplete,
        int CappedRegions, int RetryableContents, DateTimeOffset? ObservedAt, DateTimeOffset? FreshUntil)
    {
        public bool Complete => ListingsComplete && Known == Listed;
    }

    /// <summary>
    /// Item-exchange contracts (and auctions with a buyout) in these regions, with contents for as
    /// many as the time budget allows (newest first). <paramref name="keep"/> drops contracts before
    /// their contents are fetched (e.g. too far away).
    /// </summary>
    public async Task<Scan> ScanAsync(IEnumerable<long> regionIds, Func<PublicContract, bool> keep, TimeSpan budget, CancellationToken ct,
        Func<PublicContract, int>? priority = null)
    {
        await _scanLock.WaitAsync(ct);
        try
        {
            Load();
            var listed = new List<PublicContract>();
            var listingsComplete = true;
            var cappedRegions = 0;
            DateTimeOffset? observed = null, expires = null;
            void Observe(EsiPage<List<PublicContract>> page)
            {
                var at = page.ModifiedAt ?? page.ObservedAt;
                var until = page.FreshUntil ?? page.ExpiresAt ?? page.ObservedAt?.AddMinutes(30);
                if (observed is null || at < observed) observed = at;
                if (expires is null || until < expires) expires = until;
                listingsComplete &= at.HasValue && until > DateTimeOffset.UtcNow;
            }
            foreach (var region in regionIds.Distinct())
            {
                var first = await CharacterDataService.TryReadAsync(
                    () => _esi.GetPageAsync<List<PublicContract>>($"/contracts/public/{region}?page=1", ct), ct);
                if (first?.Data is null)
                {
                    listingsComplete = false;
                    continue;
                }
                if (first.TotalPages > 60) cappedRegions++;
                Observe(first);
                listed.AddRange(first.Data ?? []);
                listingsComplete &= first.Data is not null && first.TotalPages <= 60;
                for (var p = 2; p <= Math.Min(first.TotalPages, 60); p++)
                {
                    var next = await CharacterDataService.TryReadAsync(
                        () => _esi.GetPageAsync<List<PublicContract>>($"/contracts/public/{region}?page={p}", ct), ct);
                    if (next?.Data is null || next.TotalPages != first.TotalPages || first.ModifiedAt != next.ModifiedAt)
                    {
                        listingsComplete = false;
                        break;
                    }
                    Observe(next);
                    listed.AddRange(next.Data);
                }
            }
            var wanted = listed
                .Where(c => c.Type == "item_exchange" || (c.Type == "auction" && c.Buyout is > 0))
                .Where(c => c.DateExpired > DateTime.UtcNow)
                .Where(keep)
                .GroupBy(c => c.ContractId).Select(g => g.First())
                .ToList();

            var missing = wanted.Where(c => !_items.ContainsKey(c.ContractId))
                .OrderBy(c => priority?.Invoke(c) ?? 0).ThenByDescending(c => c.DateIssued).ToList();
            var deadline = DateTime.UtcNow + budget;
            var fetched = 0;
            var cappedContents = 0;
            using var gate = new SemaphoreSlim(8);
            var tasks = missing.Select(async c =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    if (DateTime.UtcNow > deadline) return;
                    List<ContractItem> items;
                    try
                    {
                        var endpoint = $"/contracts/public/items/{c.ContractId}";
                        var first = await _esi.GetPageAsync<List<ContractItem>>(endpoint, ct);
                        items = first.Data?.ToList() ?? [];
                        if (first.TotalPages > 20)
                        {
                            Interlocked.Increment(ref cappedContents);
                            return;
                        }
                        if (first.Data is null && first.ObservedAt is not null) return;
                        for (var page = 2; page <= first.TotalPages; page++)
                        {
                            var next = await _esi.GetPageAsync<List<ContractItem>>($"{endpoint}?page={page}", ct);
                            if (next.Data is null || next.TotalPages != first.TotalPages
                                || first.ModifiedAt is { } at && next.ModifiedAt is { } other && at != other) return;
                            items.AddRange(next.Data);
                        }
                        if (items.Where(i => i.RecordId > 0).GroupBy(i => i.RecordId).Any(g => g.Count() > 1)) return;
                    }
                    catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException
                        || ex is OperationCanceledException && !ct.IsCancellationRequested
                        || ex is EsiApiException api && api.StatusCode is not (403 or 404))
                    {
                        return; // ESI hiccup: try this contract again on the next scan, don't remember it as empty
                    }
                    catch (EsiApiException)
                    {
                        items = []; // accepted or expired since the list was cached (ESI answers 204/404/403)
                    }
                    _items[c.ContractId] = new Cached(c.DateExpired, items);
                    Interlocked.Increment(ref fetched);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
            if (fetched > 0) Save();

            var result = wanted.Where(c => _items.TryGetValue(c.ContractId, out var x) && x.Items.Count > 0)
                .Select(c => (c, _items[c.ContractId].Items)).ToList();
            var known = wanted.Count(c => _items.ContainsKey(c.ContractId));
            return new Scan(result, wanted.Count, known, listingsComplete && (expires is null || expires > DateTimeOffset.UtcNow),
                cappedRegions, wanted.Count - known - cappedContents, observed, expires);
        }
        finally
        {
            _scanLock.Release();
        }
    }

    private void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(_cacheFile)) return;
            using var file = File.OpenRead(_cacheFile);
            using var gz = new GZipStream(file, CompressionMode.Decompress);
            var data = JsonSerializer.Deserialize<Dictionary<long, Cached>>(gz) ?? [];
            foreach (var (id, c) in data.Where(kv => kv.Value.Expires > DateTime.UtcNow))
                _items[id] = c;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            _logger.LogDebug(ex, "Contract cache unreadable; starting fresh");
        }
    }

    private void Save()
    {
        try
        {
            foreach (var old in _items.Where(kv => kv.Value.Expires < DateTime.UtcNow).Select(kv => kv.Key).ToList())
                _items.TryRemove(old, out _);
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            var tmp = $"{_cacheFile}.{Environment.ProcessId}.tmp";
            using (var file = File.Create(tmp))
            using (var gz = new GZipStream(file, CompressionLevel.Fastest))
                JsonSerializer.Serialize(gz, _items.ToDictionary(kv => kv.Key, kv => kv.Value));
            File.Move(tmp, _cacheFile, true);
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Contract cache not saved");
        }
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

        double unvaluedShare = 0;
        Line Value(ContractItem i, out double v, out double r)
        {
            v = r = 0;
            if (i.IsBlueprintCopy == true)
                return new Line(Name(i.TypeId) + " (copy)", i.Quantity, null, $"blueprint copy, {i.Runs} runs: no market price");
            if (IsMutated(sde, i.TypeId))
                return new Line(Name(i.TypeId), i.Quantity, null, "mutated (abyssal) module: its rolled stats decide the price");
            if (!sell.TryGetValue(i.TypeId, out var unit) || !double.IsFinite(unit) || unit <= 0)
                return new Line(Name(i.TypeId), i.Quantity, null, "no market price");
            v = unit * i.Quantity;
            r = buy.GetValueOrDefault(i.TypeId) * i.Quantity;
            return new Line(Name(i.TypeId), i.Quantity, Math.Round(unit, 2), null);
        }

        double value = 0, resale = 0;
        var included = new List<Line>();
        foreach (var i in items.Where(i => i.IsIncluded))
        {
            var line = Value(i, out var v, out var r);
            if (line.UnitValue is null) unvaluedShare++;
            value += v;
            resale += r;
            included.Add(line);
        }
        var asked = new List<Line>();
        double? askedValue = 0;
        foreach (var i in items.Where(i => !i.IsIncluded))
        {
            var line = Value(i, out var v, out _);
            askedValue += line.UnitValue is null ? null : v;
            asked.Add(line);
        }
        if (asked.Count > 0)
        {
            var summary = string.Join(", ", asked.Select(a => $"{a.Quantity}× {a.Name}"));
            warnings.Add(askedValue is { } known
                ? $"You must also hand over {summary} (worth {Isk(known)})."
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

        var unvalued = included.Count > 0 && unvaluedShare / included.Count >= 0.5;
        if (askedValue is not { } handInCost)
            return new Appraisal(price, null, null, null, null, included, asked, warnings, unvalued);

        var net = value - handInCost;
        return new Appraisal(price, Math.Round(net), Math.Round(resale - handInCost), Math.Round(net - price),
            value > 0 ? Math.Round(100 * (net - price) / value, 1) : 0, included, asked, warnings, unvalued);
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

    public static string Isk(double v) => Math.Abs(v) switch
    {
        >= 1e9 => $"{v / 1e9:0.##}B",
        >= 1e6 => $"{v / 1e6:0.#}M",
        >= 1e3 => $"{v / 1e3:0}k",
        _ => $"{v:0}"
    };
}
