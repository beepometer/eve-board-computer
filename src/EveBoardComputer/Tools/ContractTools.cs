using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Public contracts worth taking: fitted ships and items sold below what their parts cost on the
/// market, or contracts holding the things the pilot wants, near them and at the trade hubs,
/// with the usual contract catches spelled out.
/// </summary>
[McpServerToolType]
public static class ContractTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";
    private static readonly ConcurrentDictionary<long, (long System, string Name)?> Structures = new();

    public sealed record Options(string? Want, int Jumps, string Hubs, double MinDiscount, double MinProfit, double? MaxPrice,
        bool IncludeLowsec, string PriceHub, int Top, TimeSpan Budget);

    public sealed record Deal(long ContractId, long SystemId, string Location, int? Jumps, double Security, ContractAppraiser.Appraisal Appraisal,
        PublicContract Contract);

    [McpServerTool(Name = "eve_contract_deals"), Description("Find public contracts worth taking near the character and at trade hubs: fitted ships and items priced below what their parts cost at a hub (Jita by default), or, with 'want', every contract holding those ships/items with its price against the parts. Each result: location and jumps, price, parts value, discount, instant-resale value, the main contents and warnings for the usual catches (items you must also hand over, blueprint copies sold as ships, titles naming something not inside, auctions, mutated modules, low-sec pickup). Contents are fetched once per contract and cached; a busy region's first scan covers the newest contracts and fills in over later calls. Open one in game with eve_open_window('contract', id).")]
    public static Task<string> ContractDeals(
        ContractService contracts,
        SdeService sdeService,
        UniverseService universe,
        CharacterDataService me,
        IHttpClientFactory httpFactory,
        [Description("Optional: comma-separated ships or items to look for, e.g. 'Confessor, Imperial Navy Heat Sink'")] string? want = null,
        [Description("Contracts within this many jumps of you (default 10)")] int jumps = 10,
        [Description("Trade hubs to include as well: comma list of jita, amarr, dodixie, rens, hek, or 'none' (default 'jita,amarr')")] string hubs = "jita,amarr",
        [Description("Minimum discount against the parts, % (default 15; ignored with 'want')")] double minDiscount = 15,
        [Description("Minimum saving in ISK (default 5,000,000; ignored with 'want')")] double minProfit = 5_000_000,
        [Description("Optional: highest price you would pay")] double? maxPrice = null,
        [Description("Include contracts in low-sec and null-sec systems (default false)")] bool includeLowsec = false,
        [Description("Hub whose prices value the contents (default jita)")] string priceHub = "jita",
        [Description("Results (default 15)")] int top = 15,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var o = new Options(want, Math.Clamp(jumps, 0, 30), hubs, minDiscount, minProfit, maxPrice, includeLowsec, priceHub,
                Math.Clamp(top, 1, 40), TimeSpan.FromSeconds(30));
            var sde = await sdeService.GetAsync(ct);
            var r = await FindAsync(contracts, sde, universe, me, httpFactory, o, character, ct);
            return new
            {
                from = r.From,
                searched = r.Searched,
                coverage = r.Complete
                    ? $"contents known for all {r.Listed} contracts in range"
                    : $"contents known for {r.Known} of {r.Listed} contracts in range (newest first); call again to cover more",
                prices = $"parts valued at {MarketAdvisorTools.ResolveHub(priceHub).Name} sell prices (5th percentile, Fuzzwork); resale = its buy orders, before tax",
                results = r.Deals.Select(d => new
                {
                    contract_id = d.ContractId,
                    where = d.Location,
                    jumps = d.Jumps,
                    security = Math.Round(d.Security, 1),
                    title = string.IsNullOrWhiteSpace(d.Contract.Title) ? null : d.Contract.Title,
                    price = ContractAppraiser.Isk(d.Appraisal.Price),
                    parts_value = d.Appraisal.Unvalued ? "unknown" : ContractAppraiser.Isk(d.Appraisal.Value),
                    discount_pct = d.Appraisal.Unvalued ? (double?)null : d.Appraisal.DiscountPct,
                    verdict = d.Appraisal.Unvalued ? "cannot value (mostly blueprint copies or mutated modules)"
                        : d.Appraisal.DiscountPct >= 0 ? $"{d.Appraisal.DiscountPct:0}% under the parts" : $"{-d.Appraisal.DiscountPct:0}% over the parts: buying the parts is cheaper",
                    saving = d.Appraisal.Unvalued ? null : ContractAppraiser.Isk(d.Appraisal.Profit),
                    instant_resale = d.Appraisal.ResaleValue > d.Appraisal.Price ? $"{ContractAppraiser.Isk(d.Appraisal.ResaleValue)} into buy orders (profit before tax {ContractAppraiser.Isk(d.Appraisal.ResaleValue - d.Appraisal.Price)})" : null,
                    contains = d.Appraisal.Included.OrderByDescending(l => (l.UnitValue ?? 0) * l.Quantity).Take(8)
                        .Select(l => $"{(l.Quantity > 1 ? l.Quantity + "× " : "")}{l.Name}{(l.Note is null ? "" : $" ({l.Note})")}").ToList(),
                    more_lines = Math.Max(0, d.Appraisal.Included.Count - 8),
                    warnings = d.Appraisal.Warnings.Count == 0 ? null : d.Appraisal.Warnings,
                    expires = d.Contract.DateExpired.ToString("yyyy-MM-dd HH:mm") + " UTC"
                }).ToList(),
                notes = new[]
                {
                    "Always read the contract window before accepting: check every line, the price's digits and the location.",
                    "A fitted ship's parts value assumes you would buy every module; modules you would not fit are worth only their resale."
                }
            };
        });

    public sealed record Result(string From, List<string> Searched, int Listed, int Known, bool Complete, List<Deal> Deals);

    internal static async Task<Result> FindAsync(ContractService contracts, SdeLite sde, UniverseService universe, CharacterDataService me,
        IHttpClientFactory httpFactory, Options o, string? character, CancellationToken ct)
    {
        // Where the pilot is (if logged in)
        Auth.StoredCharacter? who = null;
        long origin = 0;
        try
        {
            who = me.ResolveCharacter(character);
            origin = (await me.GetAsync<CharLocation>(who, "location", ct))?.SolarSystemId ?? 0;
        }
        catch (ArgumentException) { /* hubs only */ }

        var near = origin != 0 && o.Jumps > 0 ? Galaxy.Distances(sde, origin, o.Jumps, false) : origin != 0 ? new() { [origin] = 0 } : new Dictionary<long, int>();
        var hubKeys = o.Hubs.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? [] :
            o.Hubs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(MarketAdvisorTools.ResolveHub).ToList();
        var hubAreas = hubKeys.Select(h => Galaxy.Distances(sde, sde.StationSystem.GetValueOrDefault(h.StationId), 3, false)).ToList();
        bool InArea(long system) => near.ContainsKey(system) || hubAreas.Any(a => a.ContainsKey(system));
        var regions = near.Keys.Concat(hubAreas.SelectMany(a => a.Keys)).Select(s => sde.Systems.GetValueOrDefault(s)?.RegionId ?? 0)
            .Where(r => r != 0).Distinct().ToList();
        if (regions.Count == 0) throw new ArgumentException("Nothing to search: log in (for contracts near you) or give hubs.");

        // Structures cannot be placed before their contents are fetched: keep those of the regions searched
        bool Keep(PublicContract c)
        {
            if (who is not null && c.IssuerId == who.CharacterId) return false;
            if (o.MaxPrice is { } max && (c.Type == "auction" ? c.Buyout ?? c.Price : c.Price) > max) return false;
            return sde.StationSystem.TryGetValue(c.StartLocationId, out var sys) ? InArea(sys) : true;
        }
        // Near the pilot first, then the hubs, then structures (placed only after fetching)
        int Priority(PublicContract c) => !sde.StationSystem.TryGetValue(c.StartLocationId, out var sys) ? 2 : near.ContainsKey(sys) ? 0 : 1;
        var scan = await contracts.ScanAsync(regions, Keep, o.Budget, ct, Priority);

        var wantedTypes = (o.Want ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => sde.TypeByName.TryGetValue(n, out var id) ? id : throw new ArgumentException($"Unknown item '{n}'.")).ToHashSet();
        var candidates = wantedTypes.Count > 0
            ? scan.Contracts.Where(x => x.Items.Any(i => i.IsIncluded && i.IsBlueprintCopy != true && wantedTypes.Contains(i.TypeId))).ToList()
            : scan.Contracts;

        var priceHub = MarketAdvisorTools.ResolveHub(o.PriceHub);
        var (sell, buy) = await PricesAsync(httpFactory, priceHub.StationId, candidates.SelectMany(x => x.Items).Select(i => i.TypeId).Distinct().ToList(), ct);

        var appraised = candidates.Select(x => (x.Contract, A: ContractAppraiser.Appraise(x.Contract, x.Items, sde, sell, buy)))
            .Where(x => wantedTypes.Count > 0 || (!x.A.Unvalued && x.A.Profit >= o.MinProfit && x.A.DiscountPct >= o.MinDiscount))
            .OrderByDescending(x => wantedTypes.Count > 0 ? x.A.DiscountPct : x.A.Profit)
            .ToList();

        // Place them (structures through ESI with the pilot's token), drop far or dangerous ones
        var deals = new List<Deal>();
        Dictionary<long, int>? far = null;
        foreach (var (c, a) in appraised)
        {
            if (deals.Count >= o.Top) break;
            long system;
            string location;
            if (sde.StationSystem.TryGetValue(c.StartLocationId, out system))
                location = (await universe.GetStationAsync(c.StartLocationId, ct))?.Name ?? sde.Systems.GetValueOrDefault(system)?.Name ?? "?";
            else if (await StructureAsync(me, who, c.StartLocationId, ct) is { } st)
                (system, location) = (st.System, st.Name);
            else
                continue; // a structure we cannot see into (no docking access): skip rather than guess
            if (!InArea(system)) continue;
            var sec = sde.Systems.GetValueOrDefault(system)?.Security ?? 0;
            if (!o.IncludeLowsec && Math.Round(sec, 1) < 0.5)
                continue;
            far ??= origin != 0 ? Galaxy.Distances(sde, origin, 40, false) : [];
            var j = near.TryGetValue(system, out var d) ? d : far.GetValueOrDefault(system, -1);
            if (sec < 0.5 && !a.Warnings.Any(w => w.Contains("sec")))
                a.Warnings.Add($"Pick-up in a {(sec <= 0 ? "null" : "low")}-sec system ({sec:0.0}).");
            deals.Add(new Deal(c.ContractId, system, location, j >= 0 ? j : null, sec, a, c));
        }

        var searched = regions.Select(r => sde.RegionNames.GetValueOrDefault(r) ?? r.ToString()).ToList();
        var from = origin != 0 ? $"{sde.Systems.GetValueOrDefault(origin)?.Name}, within {o.Jumps} jumps" : "trade hubs only (not logged in)";
        if (hubKeys.Count > 0) from += $" + {string.Join(", ", hubKeys.Select(h => h.Key))}";
        return new Result(from, searched, scan.Listed, scan.Known, scan.Complete, deals);
    }

    private static async Task<(long System, string Name)?> StructureAsync(CharacterDataService me, Auth.StoredCharacter? who, long id, CancellationToken ct)
    {
        if (Structures.TryGetValue(id, out var known)) return known;
        (long, string)? result = null;
        if (who is not null)
            try
            {
                var page = await me.GetRawAsync(who, $"/universe/structures/{id}/", ct);
                if (page.Data.ValueKind == JsonValueKind.Object)
                    result = (page.Data.GetProperty("solar_system_id").GetInt64(), page.Data.GetProperty("name").GetString() ?? "structure");
            }
            catch (Esi.EsiApiException) { /* no access */ }
        Structures[id] = result;
        return result;
    }

    /// <summary>Hub sell (5th percentile) and buy (95th percentile) prices from Fuzzwork, in bulk.</summary>
    internal static async Task<(Dictionary<long, double> Sell, Dictionary<long, double> Buy)> PricesAsync(
        IHttpClientFactory httpFactory, long station, List<long> types, CancellationToken ct)
    {
        var sell = new Dictionary<long, double>();
        var buy = new Dictionary<long, double>();
        using var http = httpFactory.CreateClient(nameof(ZkillClient));
        foreach (var chunk in types.Chunk(200))
        {
            var url = $"https://market.fuzzwork.co.uk/aggregates/?station={station}&types={string.Join(',', chunk)}";
            using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var id = long.Parse(p.Name);
                if (P(p.Value, "sell") is > 0 and var s) sell[id] = s;
                if (P(p.Value, "buy") is > 0 and var b) buy[id] = b;
            }
            await Task.Delay(150, ct); // a free community service
        }
        return (sell, buy);

        static double P(JsonElement e, string side)
            => e.TryGetProperty(side, out var x) && x.TryGetProperty("percentile", out var v)
                ? v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0
                : 0;
    }
}
