using System.Text.Json;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Services;

/// <summary>
/// Public contracts worth taking near the pilot and at the trade hubs: scanned, appraised against
/// the parts' hub prices and placed (structures through the pilot's ESI access). Shared by
/// eve_contract_deals and the board computer's contract watch.
/// </summary>
public static class ContractFinder
{
    public sealed record Options(string? Want, int Jumps, string Hubs, double MinDiscount, double MinProfit, double? MaxPrice,
        bool IncludeLowsec, string PriceHub, int Top, TimeSpan Budget);

    public sealed record Deal(long ContractId, long SystemId, string Location, int? Jumps, double Security, ContractAppraiser.Appraisal Appraisal,
        PublicContract Contract);

    public sealed record Result(string From, List<string> Searched, int Listed, int Known, bool Complete, List<Deal> Deals);

    public static async Task<Result> FindAsync(ContractService contracts, SdeLite sde, UniverseService universe, CharacterDataService me,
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
        catch (NotLoggedInException) { /* hubs only */ }

        var near = origin != 0 && o.Jumps > 0 ? Galaxy.Distances(sde, origin, o.Jumps, false) : origin != 0 ? new() { [origin] = 0 } : new Dictionary<long, int>();
        var hubKeys = o.Hubs.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? [] :
            o.Hubs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(TradeHubs.Resolve).ToList();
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
            .Select(n => sde.ResolveType(n).Id).ToHashSet();
        var candidates = wantedTypes.Count > 0
            ? scan.Contracts.Where(x => x.Items.Any(i => i.IsIncluded && i.IsBlueprintCopy != true && wantedTypes.Contains(i.TypeId))).ToList()
            : scan.Contracts;

        var priceHub = TradeHubs.Resolve(o.PriceHub);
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
            else if (await StructureAsync(contracts.Structures, me, who, c.StartLocationId, ct) is { } st)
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

    private static async Task<(long System, string Name)?> StructureAsync(StructureNameCache structures, CharacterDataService me, Auth.StoredCharacter? who, long id, CancellationToken ct)
    {
        if (structures.TryGet(id, out var known)) return known;
        (long, string)? result = null;
        if (who is not null)
            try
            {
                var page = await me.GetRawAsync(who, $"/universe/structures/{id}/", ct);
                if (page.Data.ValueKind == JsonValueKind.Object)
                    result = (page.Data.GetProperty("solar_system_id").GetInt64(), page.Data.GetProperty("name").GetString() ?? "structure");
            }
            catch (Esi.EsiApiException) { /* no access */ }
        // Not logged in says nothing about the structure: ask again once a pilot is
        if (who is not null) structures.Set(id, result);
        return result;
    }

    /// <summary>Hub sell (5th percentile) and buy (95th percentile) prices from Fuzzwork, in bulk; types without a price are left out.</summary>
    public static async Task<(Dictionary<long, double> Sell, Dictionary<long, double> Buy)> PricesAsync(
        IHttpClientFactory httpFactory, long station, List<long> types, CancellationToken ct)
    {
        using var http = ThirdPartyHttp.Create(httpFactory);
        var quotes = await FuzzworkClient.AggregatesAsync(http, station, types, ct);
        return (quotes.Where(q => q.Value.SellPrice > 0).ToDictionary(q => q.Key, q => q.Value.SellPrice),
                quotes.Where(q => q.Value.BuyPrice > 0).ToDictionary(q => q.Key, q => q.Value.BuyPrice));
    }
}
