using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;
using static EveBoardComputer.Services.CharacterDataService;
using static EveBoardComputer.Services.MarketQuotes;
using static EveBoardComputer.Tools.MarketAdvisorTools;

namespace EveBoardComputer.Services;

internal sealed class TradingOpportunities(SdeService staticData, MarketService market, CharacterDataService me,
    TradingFeeService fees, InfrastructureService infrastructure, IHttpClientFactory http, HaulQuoteIds quoteIds)
{
    internal sealed record Books(DateTimeOffset? ObservedAt, DateTimeOffset? FreshUntil, string? Problem = null)
    {
        public string? State(DateTimeOffset now) => FreshUntil <= now ? "Stale" : Problem;

        public static Books From(IEnumerable<Quote> quotes)
        {
            var books = quotes.ToArray();
            return new(books.Min(q => q.ObservedAt), books.Min(q => q.FreshUntil),
                books.Any(q => q.Coverage == "partial") ? "Partial book"
                : books.Any(q => q.Coverage != "complete" || q.ObservedAt is null || q.FreshUntil is null) ? "Book unavailable" : null);
        }

        public Books With(string? state) => Problem is null && state is not null ? this with { Problem = state } : this;
    }

    internal sealed record Gap(Line Item, TradeHub Origin, TradeHub Destination, double? Ask, double? Bid, double? UnitsPerDay, Books Books)
    {
        public double? Difference => Bid - Ask;
    }

    internal sealed record Haul(string Item, long TypeId, double? CubicMetres, long? Units, double? Cost, double? Net,
        double? Profit, Books Books, long? BuyDepth = null, long? SellDepth = null,
        string? QuoteId = null, HaulBoardRoute? HaulRoute = null)
    {
        public double? PerCubicMetre => Profit / CubicMetres;
    }

    internal sealed record LpOffer(string Item, long Units, long Lp, double? Cost, bool? Affordable, double? NetPerLp,
        long? BidDepth, double? UnitsPerDay, Books Books);

    internal sealed record Batch(Line Item, double? Cost, double? SellNow, double? List, double? ListPrice, Books Books);

    internal sealed record Refining(Line Item, long Leftover, IReadOnlyList<(long TypeId, long Quantity)> Outputs,
        double? Raw, double? Refined, Books Books)
    {
        public double? Gain => Refined - Raw;
    }

    internal static List<Line> Items(string input, SdeLite sde, int max)
    {
        var (lines, unknown, _) = ParseItems(input, sde, fuzzy: false);
        if (unknown.Count > 0) throw new ArgumentException($"Unknown item · {unknown[0]}");
        var items = lines.GroupBy(x => x.TypeId).Select(g => g.First() with { Quantity = g.Sum(i => i.Quantity) }).ToList();
        if (items.Count == 0) throw new ArgumentException("Enter an item");
        if (items.Count > max) throw new ArgumentException($"Up to {max} items");
        if (items.Any(i => i.Quantity > int.MaxValue)) throw new ArgumentException("Quantity too large");
        return items;
    }

    public async Task<List<Gap>> HubsAsync(string input, TradeHub origin, TradeHub destination, CancellationToken ct)
    {
        if (origin == destination) throw new ArgumentException("Choose different hubs");
        var sde = await staticData.GetAsync(ct);
        var items = Items(input, sde, 10);
        if (items.Any(i => MarketService.TradesGlobally(i.TypeId))) throw new ArgumentException("Global market · PLEX");
        var ids = items.Select(i => i.TypeId).ToArray();
        var asks = await QuoteAsync(market, origin, ids, ct);
        var bids = await QuoteAsync(market, destination, ids, ct);
        var history = await DailyAsync(destination, ids, ct);
        return items.Select(item =>
        {
            var a = asks[item.TypeId];
            var b = bids[item.TypeId];
            var ask = Buy(a, item.Quantity) / item.Quantity;
            var bid = Sell(b, item.Quantity) / item.Quantity;
            return new Gap(item, origin, destination, ask, bid, history[item.TypeId],
                Books.From([a, b]).With(ask is null || bid is null ? "Insufficient depth" : null));
        }).OrderByDescending(row => row.Difference).ToList();
    }

    public async Task<(List<Haul> Rows, string? Coverage)> HaulAsync(string? item, TradeHub origin, TradeHub destination, double budget,
        double cargo, double freight, StoredCharacter? pilot, CancellationToken ct)
    {
        if (origin == destination) throw new ArgumentException("Choose different hubs");
        var sde = await staticData.GetAsync(ct);
        var tax = await TaxAsync(pilot, ct);
        var discover = string.IsNullOrWhiteSpace(item);
        var ids = discover
            ? (await WorldTools.ShortlistHaulsAsync(sde, market, http, origin, destination, cargo, budget, tax ?? 0, 0, freight, 24, ct)).Ids
            : Items(item!, sde, 1).Select(i => i.TypeId).ToList();
        if (ids.Any(MarketService.TradesGlobally)) throw new ArgumentException("Global market · PLEX");
        var asks = await QuoteAsync(market, origin, ids, ct);
        var bids = await QuoteAsync(market, destination, ids, ct);
        var rows = ids.Select(id =>
        {
            var a = asks[id];
            var b = bids[id];
            var volume = WorldTools.CargoVolume(sde, id);
            var books = Books.From([a, b]);
            WorldTools.HaulFill? fill = null;
            if (a.Fresh() && b.Fresh() && volume is { } size && tax is { } rate)
                fill = WorldTools.VerifyHaul(a, b, WorldTools.UnitCapacity(cargo, size), budget, rate,
                    double.NegativeInfinity, double.NegativeInfinity);
            var route = fill is null ? null : new HaulBoardRoute(origin.Key, destination.Key, id, fill.Units);
            return new Haul(sde.TypeName(id), id, fill?.Units * volume, fill?.Units, fill?.Cost,
                fill?.Proceeds * (1 - tax), fill?.Profit - freight,
                books.With(volume is null ? "Volume unknown" : tax is null ? TaxState(pilot) : fill is null ? "No load" : null),
                fill?.BuyDepth, fill?.SellDepth, route is null ? null : quoteIds.Issue(route, a.ObservedAt!.Value, b.ObservedAt!.Value), route);
        }).OrderByDescending(r => r.Profit).ToList();
        return (rows, discover ? $"Shortlist · {ids.Count:N0} books" : null);
    }

    public async Task<(List<LpOffer> Rows, string? Coverage)> LpAsync(string corporation, long redemptions, TradeHub hub,
        StoredCharacter? pilot, CancellationToken ct)
    {
        var sde = await staticData.GetAsync(ct);
        var corp = corporation.Trim();
        var corpId = long.TryParse(corp, out var id) ? id
            : sde.CorpNames.FirstOrDefault(c => c.Value.Equals(corp, StringComparison.OrdinalIgnoreCase)).Key;
        if (corpId <= 0) throw new ArgumentException("Unknown corporation");
        var offers = await infrastructure.GetLoyaltyStoreOffersAsync(corpId, ct)
            ?? throw new ArgumentException("LP store unavailable");
        if (offers.Count == 0) return ([], null);

        var tax = await TaxAsync(pilot, ct);
        long? lp = null;
        decimal? wallet = null;
        if (pilot is not null)
        {
            var points = await TryReadAsync(() => me.GetPageAsync<List<LpBalance>>(pilot, "loyalty/points", ct), ct);
            if (points?.Data is { } balances && IsFresh(points))
                lp = balances.FirstOrDefault(b => b.CorporationId == corpId)?.LoyaltyPoints ?? 0;
            var cash = await TryReadAsync(() => me.GetPageAsync<decimal?>(pilot, "wallet", ct), ct);
            if (cash is not null && IsFresh(cash)) wallet = cash.Data;
        }

        var prices = await market.ReferencePricesAsync(PriceBasis.Estimate, ct);
        double? DiscoveryScore(LoyaltyStoreOffer o)
        {
            if (!prices.TryGetValue(o.TypeId, out var output) || o.RequiredItems.Any(r => !prices.ContainsKey(r.TypeId))) return null;
            return (output * o.Quantity - o.IskCost - o.RequiredItems.Sum(r => prices[r.TypeId] * r.Quantity)) / o.LpCost;
        }
        var candidates = offers.Where(o => o.LpCost > 0 && o.Quantity > 0 && o.IskCost >= 0
                && o.RequiredItems.All(r => r.Quantity > 0) && !MarketService.TradesGlobally(o.TypeId)
                && o.RequiredItems.All(r => !MarketService.TradesGlobally(r.TypeId)))
            .OrderByDescending(o => lp is { } balance && o.LpCost * (decimal)redemptions <= balance && o.AkCost is null or 0)
            .ThenByDescending(DiscoveryScore).Take(30).ToList();
        var quotes = await QuoteAsync(market, hub,
            candidates.Select(o => o.TypeId).Concat(candidates.SelectMany(o => o.RequiredItems.Select(r => r.TypeId))), ct);
        var daily = await DailyAsync(hub, candidates.Select(o => o.TypeId), ct);
        var rows = candidates.Select(offer =>
        {
            var units = checked(offer.Quantity * redemptions);
            var lpCost = checked(offer.LpCost * redemptions);
            var inputs = offer.RequiredItems.GroupBy(r => r.TypeId)
                .Select(g => (Id: g.Key, Quantity: checked(g.Sum(i => i.Quantity) * redemptions))).ToList();
            var output = quotes[offer.TypeId];
            var basket = inputs.Select(i => Buy(quotes[i.Id], i.Quantity)).ToList();
            var cost = basket.All(v => v.HasValue) ? basket.Sum() + offer.IskCost * (double)redemptions : null;
            var ak = offer.AkCost is > 0;
            var affordable = lp < lpCost || wallet is { } available && cost > (double)available ? false
                : !ak && lp.HasValue && cost.HasValue && wallet.HasValue ? true : (bool?)null;
            var fill = output.InstantSell(units);
            var proceeds = Sell(output, units);
            var books = Books.From(inputs.Select(i => quotes[i.Id]).Append(output)).With(ak ? "Analysis Kredits"
                : cost is null || proceeds is null ? "Insufficient depth" : tax is null ? TaxState(pilot)
                : affordable is null ? "Balance unavailable" : null);
            return new LpOffer(sde.TypeName(offer.TypeId), units, lpCost, cost, affordable,
                ak ? null : (proceeds * (1 - tax) - cost) / lpCost, output.Fresh() ? fill.Quantity : null, daily[offer.TypeId], books);
        }).OrderByDescending(r => r.Affordable == true && r.NetPerLp.HasValue)
            .ThenByDescending(r => r.NetPerLp).ToList();
        return (rows, candidates.Count == offers.Count ? null : $"Quoted {candidates.Count:N0} of {offers.Count:N0} offers");
    }

    public async Task<Batch> IndustryAsync(string input, TradeHub hub, double? cost, double freight,
        StoredCharacter? pilot, CancellationToken ct)
    {
        var sde = await staticData.GetAsync(ct);
        var item = Items(input, sde, 1).Single();
        var rates = pilot is null ? null : await fees.ForPilotAsync(pilot, ct);
        var venue = rates is null ? null : await rates.AtAsync(hub.StationId, null, ct);
        var quote = (await QuoteAsync(market, hub, [item.TypeId], ct))[item.TypeId];
        var bid = Sell(quote, item.Quantity);
        var listPrice = quote.Fresh() ? quote.BestSell : null;
        var gross = listPrice * item.Quantity;
        var listing = gross is { } value && venue is not null
            ? value * (1 - (double)venue.SalesTax) - Math.Max(100, value * (double)venue.BrokerRate) - freight : (double?)null;
        var books = Books.From([quote]).With(bid is null ? "Insufficient bid depth" : rates is null ? TaxState(pilot)
            : listPrice is null ? "No asks" : venue is null ? "Broker fee unavailable" : null);
        return new(item, cost, bid * (1 - (double?)rates?.SalesTax) - freight, listing, listPrice, books);
    }

    public async Task<Refining> ReprocessAsync(string input, TradeHub hub, double yield, double refineryTax,
        StoredCharacter? pilot, CancellationToken ct)
    {
        var sde = await staticData.GetAsync(ct);
        var item = Items(input, sde, 1).Single();
        var (leftover, outputs) = EconomyTools.Refine(sde, item.TypeId, item.Quantity, yield);
        var tax = await TaxAsync(pilot, ct);
        var quantities = outputs.Append((TypeId: item.TypeId, Quantity: leftover)).Where(m => m.Quantity > 0)
            .GroupBy(m => m.TypeId).Select(g => (Id: g.Key, Quantity: g.Sum(m => m.Quantity))).ToList();
        var quotes = await QuoteAsync(market, hub, quantities.Select(m => m.Id).Append(item.TypeId), ct);
        var raw = Sell(quotes[item.TypeId], item.Quantity);
        var basket = quantities.Select(m => Sell(quotes[m.Id], m.Quantity)).ToList();
        var net = outputs.Count > 0 && basket.All(v => v.HasValue) ? basket.Sum() * (1 - tax) - refineryTax : null;
        var books = Books.From(quotes.Values).With(outputs.Count == 0 ? "No refine output"
            : raw is null || basket.Any(v => !v.HasValue) ? "Insufficient depth" : tax is null ? TaxState(pilot) : null);
        return new(item, leftover, outputs, raw * (1 - tax), net, books);
    }

    public async Task<double?> TaxAsync(StoredCharacter? pilot, CancellationToken ct) =>
        pilot is null ? null : (double?)(await fees.ForPilotAsync(pilot, ct))?.SalesTax;

    internal static string TaxState(StoredCharacter? pilot) => pilot is null ? "Select pilot" : "Sales tax unavailable";

    internal static double? Buy(Quote quote, long units)
    {
        if (!quote.Fresh()) return null;
        var fill = quote.BuyNow(units);
        return fill.Quantity == units ? fill.Total : null;
    }

    internal static double? Sell(Quote quote, long units)
    {
        if (!quote.Fresh()) return null;
        var fill = quote.InstantSell(units);
        return fill.Quantity == units ? fill.Total : null;
    }

    private async Task<Dictionary<long, double?>> DailyAsync(TradeHub hub, IEnumerable<long> ids, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(6);
        var history = await Task.WhenAll(ids.Distinct().Select(async id =>
        {
            await gate.WaitAsync(ct);
            try { return (id, Value: await market.GetDailyVolumeAsync(hub.RegionId, id, ct)); }
            finally { gate.Release(); }
        }));
        return history.ToDictionary(x => x.id, x => x.Value);
    }
}
