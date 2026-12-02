using System.Text.Json;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>
/// Public contracts worth taking near the pilot and at the trade hubs: scanned, appraised against
/// the parts' hub prices and placed (structures through the pilot's ESI access). Shared by
/// eve_contract_deals and the board computer's contract watch.
/// </summary>
public static class ContractFinder
{
    public sealed record Options(string? Want, int Jumps, string Hubs, double MinDiscount, double MinProfit, double? MaxPrice,
        bool IncludeLowsec, string PriceHub, int Top, TimeSpan Budget, bool IncludeNeedsItems = true);

    public sealed record Deal(long ContractId, long SystemId, string Location, int? Jumps, double Security, ContractAppraiser.Appraisal Appraisal,
        PublicContract Contract);

    public sealed record Result(string From, List<string> Searched, int Listed, int Known, bool ListingsComplete, int CappedRegions, int RetryableContents,
        List<Deal> Deals, List<Deal> NeedsItems)
    {
        public bool Complete => ListingsComplete && Known == Listed;
    }

    public static async Task<Result> FindAsync(ContractService contracts, SdeLite sde, UniverseService universe, CharacterDataService me,
        FuzzworkClient fuzzwork, Options o, string? character, CancellationToken ct)
    {
        // Where the pilot is (if logged in)
        Auth.StoredCharacter? who = null;
        long origin = 0;
        try
        {
            who = me.ResolveCharacter(character);
            origin = (await me.GetAsync<CharLocation>(who, "location", ct))?.SolarSystemId ?? 0;
        }
        catch (NotLoggedInException) { /* hubs only */ }

        var near = origin != 0 && o.Jumps > 0 ? Galaxy.Distances(sde, origin, o.Jumps, false) : origin != 0 ? new() { [origin] = 0 } : new Dictionary<long, int>();
        var hubKeys = o.Hubs.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? [] :
            o.Hubs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(TradeHubs.Resolve).ToList();
        var hubAreas = hubKeys.Select(h => Galaxy.Distances(sde, sde.StationSystem.GetValueOrDefault(h.StationId), 3, false)).ToList();
        bool InArea(long system) => near.ContainsKey(system) || hubAreas.Any(a => a.ContainsKey(system));
        var regions = near.Keys.Concat(hubAreas.SelectMany(a => a.Keys)).Select(s => sde.Systems.GetValueOrDefault(s)?.RegionId ?? 0)
            .Where(r => r != 0).Distinct().ToList();
        if (regions.Count == 0) throw new ArgumentException("Nothing to search: log in (for contracts near you) or give hubs.");

        // Keep unknown pickups only when a pilot can look up structures.
        bool Keep(PublicContract c)
        {
            if (who is not null && c.IssuerId == who.CharacterId) return false;
            if (o.MaxPrice is { } max && (c.Type == "auction" ? c.Buyout ?? c.Price : c.Price) > max) return false;
            return sde.StationSystem.TryGetValue(c.StartLocationId, out var sys)
                ? InArea(sys) && (o.IncludeLowsec || Galaxy.IsHighSec(sde, sys))
                : who is not null;
        }
        // Near the pilot first, then the hubs, then structures (placed only after fetching)
        int Priority(PublicContract c) => !sde.StationSystem.TryGetValue(c.StartLocationId, out var sys) ? 2 : near.ContainsKey(sys) ? 0 : 1;
        var scan = await contracts.ScanAsync(regions, Keep, o.Budget, ct, Priority);

        var wantedTypes = (o.Want ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => sde.ResolveType(n).Id).ToHashSet();
        var candidates = wantedTypes.Count > 0
            ? scan.Contracts.Where(x => x.Items.Any(i => i.IsIncluded && i.IsBlueprintCopy != true && wantedTypes.Contains(i.TypeId))).ToList()
            : scan.Contracts;

        var priceHub = TradeHubs.Resolve(o.PriceHub);
        var (sell, buy) = await PricesAsync(fuzzwork, priceHub.StationId, candidates.SelectMany(x => x.Items).Select(i => i.TypeId).Distinct().ToList(), ct);

        var appraised = candidates.Select(x => (x.Contract, A: ContractAppraiser.Appraise(x.Contract, x.Items, sde, sell, buy)))
            .Where(x => x.A.NeedsItems ? o.IncludeNeedsItems : wantedTypes.Count > 0
                || (!x.A.Unvalued && x.A.Profit >= o.MinProfit && x.A.DiscountPct >= o.MinDiscount))
            .OrderByDescending(x => wantedTypes.Count > 0 ? x.A.DiscountPct : x.A.Profit)
            .ThenBy(x => x.Contract.ContractId)
            .ToList();

        // Place them (structures through ESI with the pilot's token), drop far or dangerous ones
        var deals = new List<Deal>();
        var needsItems = new List<Deal>();
        Dictionary<long, int>? far = null;
        foreach (var (c, a) in appraised)
        {
            if (deals.Count >= o.Top && (!o.IncludeNeedsItems || needsItems.Count >= o.Top)) break;
            var bucket = a.NeedsItems ? needsItems : deals;
            if (bucket.Count >= o.Top) continue;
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
            var highSec = Galaxy.IsHighSec(sde, system);
            if (!o.IncludeLowsec && !highSec)
                continue;
            far ??= origin != 0 ? Galaxy.Distances(sde, origin, 40, false) : [];
            var j = near.TryGetValue(system, out var d) ? d : far.GetValueOrDefault(system, -1);
            if (!highSec)
                a.Warnings.Add($"Pick-up in a {(sec <= 0 ? "null" : "low")}-sec system ({Galaxy.DisplaySecurity(sec)}).");
            bucket.Add(new Deal(c.ContractId, system, location, j >= 0 ? j : null, sec, a, c));
        }

        var searched = regions.Select(r => sde.RegionNames.GetValueOrDefault(r) ?? r.ToString()).ToList();
        var from = origin != 0 ? $"{sde.Systems.GetValueOrDefault(origin)?.Name}, within {o.Jumps} jumps" : "trade hubs only (not logged in)";
        if (hubKeys.Count > 0) from += $" + {string.Join(", ", hubKeys.Select(h => h.Key))}";
        return new Result(from, searched, scan.Listed, scan.Known, scan.ListingsComplete, scan.CappedRegions, scan.RetryableContents, deals, needsItems);
    }

    internal sealed record Opportunity(long Id, string Contents, string Pickup, double Price, double? Parts,
        double? Discount, double? Resale, DateTimeOffset Expires, string Flags, string Detail, TradingOpportunities.Books Books,
        bool Buyout = false, string PickupFlag = "");

    internal static async Task<(List<Opportunity> Rows, string Coverage)> OpportunitiesAsync(ContractService contracts,
        SdeLite sde, CharacterDataService me, MarketService market, TradeHub hub, long region, string items, double? maxPrice,
        double? freight, double? tax, Auth.StoredCharacter? pilot, long? focus, CancellationToken ct)
    {
        var wants = string.IsNullOrWhiteSpace(items) ? new HashSet<long>()
            : TradingOpportunities.Items(items, sde, 10).Select(i => i.TypeId).ToHashSet();
        var scan = await contracts.ScanAsync([region], c => focus is { } id ? c.ContractId == id
            : c.IssuerId != pilot?.CharacterId && (maxPrice is null || Price(c) <= maxPrice),
            TimeSpan.FromSeconds(8), ct);
        var candidates = scan.Contracts.Where(c => c.Items.Any(i => i.IsIncluded && (wants.Count == 0 || wants.Contains(i.TypeId))))
            .OrderByDescending(x => x.Contract.DateIssued).ToList();
        var shortlisted = candidates.Take(20).ToList();
        var quotes = await MarketQuotes.QuoteAsync(market, hub, shortlisted.SelectMany(c => c.Items)
            .Where(i => i.IsBlueprintCopy != true && !ContractAppraiser.IsMutated(sde, i.TypeId)).Select(i => i.TypeId), ct);
        var rows = new List<Opportunity>();
        foreach (var (contract, contents) in shortlisted)
        {
            var included = contents.Where(i => i.IsIncluded).ToList();
            var requested = contents.Where(i => !i.IsIncluded).ToList();
            string Names(IEnumerable<ContractItem> lines) => string.Join(", ", lines.Select(i => $"{i.Quantity:N0}× {sde.TypeName(i.TypeId)}"));
            var flags = new List<string>();
            if (requested.Count > 0) flags.Add("Hand-ins");
            if (contents.Any(i => i.IsBlueprintCopy == true)) flags.Add("BPC");
            if (contents.Any(i => ContractAppraiser.IsMutated(sde, i.TypeId))) flags.Add("Mutated");
            var price = Price(contract);
            var listing = new TradingOpportunities.Books(scan.ObservedAt, scan.FreshUntil,
                scan.ObservedAt is null || scan.FreshUntil is null ? "Unverified" : null);
            var books = TradingOpportunities.Books.From(contents.Where(i => quotes.ContainsKey(i.TypeId))
                .Select(i => quotes[i.TypeId]));
            var evidence = new TradingOpportunities.Books(
                new[] { listing.ObservedAt, books.ObservedAt }.Min(),
                new[] { listing.FreshUntil, books.FreshUntil }.Min(), listing.Problem ?? books.Problem);
            var location = contract.StartLocationId;
            var isStation = sde.StationSystem.TryGetValue(location, out var system);
            string? pickup;
            var pickupFlag = "";
            if (isStation)
            {
                var station = await CharacterDataService.TryReadAsync(() => me.Universe.GetStationAsync(location, ct), ct);
                pickup = station?.Name ?? sde.Systems.GetValueOrDefault(system)?.Name;
                if (sde.Systems.GetValueOrDefault(system)?.Security < 0.45) pickupFlag = "Low / null sec";
            }
            else
            {
                var structure = await CharacterDataService.TryReadAsync(() => StructureAsync(me, pilot, location, ct), ct);
                pickup = structure?.Name;
                pickupFlag = pickup is null ? "Access unverified" : "Structure pickup";
            }
            var partValue = Basket(included, true);
            var handIns = Basket(requested, true);
            var exit = Basket(included, false);
            var shipping = location == hub.StationId ? 0 : freight;
            var valid = scan.FreshUntil > DateTimeOffset.UtcNow && contract.DateExpired > DateTime.UtcNow
                && double.IsFinite(price) && price >= 0 && double.IsFinite(contract.Reward) && contract.Reward >= 0;
            var discount = valid && partValue > 0 ? (partValue - handIns - price + contract.Reward) / partValue * 100 : null;
            var resale = valid && pickup is not null ? exit * (1 - tax) - handIns - price + contract.Reward - shipping : null;
            var state = !valid ? "Unverified" : partValue is null || handIns is null || exit is null ? "Unpriced"
                : pickup is null ? "Access unknown" : shipping is null ? "Freight needed" : tax is null ? "Tax unknown" : null;
            var detail = $"Included · {Names(included)}"
                + (requested.Count > 0 ? $"\nHand-ins · {Names(requested)}" : "");
            var groups = included.GroupBy(i => i.TypeId).ToList();
            var first = groups[0];
            var summary = $"{first.Sum(i => i.Quantity):N0}× {sde.TypeName(first.Key)}";
            if (groups.Count > 1) summary += $" + {groups.Count - 1:N0}";
            rows.Add(new(contract.ContractId, summary, pickup ?? "Unknown pickup", price,
                valid ? partValue : null, discount, resale, contract.DateExpired, string.Join(" · ", flags), detail,
                evidence.With(state), contract.Type == "auction", pickupFlag));

            double? Basket(IEnumerable<ContractItem> basket, bool buy)
            {
                var total = 0d;
                foreach (var group in basket.GroupBy(i => i.TypeId))
                {
                    if (group.Any(i => i.IsBlueprintCopy == true || i.Quantity <= 0)
                        || ContractAppraiser.IsMutated(sde, group.Key) || !quotes.TryGetValue(group.Key, out var quote))
                        return null;
                    // Fitted rigs and specialized containers may not yield individually marketable parts.
                    if (!buy && sde.Groups.GetValueOrDefault(sde.Types.GetValueOrDefault(group.Key)?.GroupId ?? 0)
                            ?.Name is { } name && (name.StartsWith("Rig ", StringComparison.Ordinal) || name.Contains("Container")))
                        return null;
                    var quantity = group.Sum(i => i.Quantity);
                    var value = buy ? TradingOpportunities.Buy(quote, quantity) : TradingOpportunities.Sell(quote, quantity);
                    if (value is null) return null;
                    total += value.Value;
                }
                return total;
            }
        }
        var coverage = !scan.Complete ? $"Partial scan · {scan.Known:N0}/{scan.Listed:N0}"
            : $"{scan.Known:N0}/{scan.Listed:N0} checked";
        if (shortlisted.Count < candidates.Count) coverage += $" · {shortlisted.Count:N0}/{candidates.Count:N0} priced";
        return (rows.OrderByDescending(r => r.Discount).ToList(), coverage);

        static double Price(PublicContract c) => c.Type == "auction" ? c.Buyout ?? c.Price : c.Price;
    }

    internal static async Task<(long System, string Name)?> StructureAsync(CharacterDataService me, Auth.StoredCharacter? who, long id, CancellationToken ct)
    {
        if (who is null) return null;
        try
        {
            // The authenticated ESI cache handles successful reads for this character.
            var page = await me.GetRawAsync(who, $"/universe/structures/{id}/", ct);
            return page.Data.ValueKind == JsonValueKind.Object
                ? (page.Data.GetProperty("solar_system_id").GetInt64(), page.Data.GetProperty("name").GetString() ?? "structure")
                : null;
        }
        catch (Exception ex) when (ex is Esi.EsiApiException or NotLoggedInException)
        {
            return null;
        }
    }

    /// <summary>Hub sell (5th percentile) and buy (95th percentile) prices from Fuzzwork, in bulk; types without a price are left out.</summary>
    public static async Task<(Dictionary<long, double> Sell, Dictionary<long, double> Buy)> PricesAsync(
        FuzzworkClient fuzzwork, long station, List<long> types, CancellationToken ct)
    {
        var quotes = await fuzzwork.AggregatesAsync(station, types, ct);
        return (quotes.Where(q => q.Value.SellPrice > 0).ToDictionary(q => q.Key, q => q.Value.SellPrice),
                quotes.Where(q => q.Value.BuyPrice > 0).ToDictionary(q => q.Key, q => q.Value.BuyPrice));
    }
}
