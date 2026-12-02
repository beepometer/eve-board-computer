using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using static EveBoardComputer.Services.CharacterDataService;
using static EveBoardComputer.Services.MarketQuotes;
using static EveBoardComputer.Services.ItemList;

namespace EveBoardComputer.Services;

internal sealed class TradingOpportunities(SdeService staticData, MarketService market, TradingFeeService fees,
    FuzzworkClient fuzzwork, HaulQuoteIds quoteIds)
{
    internal sealed record Books(DateTimeOffset? ObservedAt, DateTimeOffset? FreshUntil, string? Problem = null)
    {
        public string? State(DateTimeOffset now) => FreshUntil <= now ? "Stale" : Problem;

        public static Books From(IEnumerable<Quote> quotes)
        {
            var books = quotes.ToArray();
            var now = DateTimeOffset.UtcNow;
            return new(books.Min(q => q.ObservedAt), books.Min(q => q.FreshUntil),
                books.Any(q => q.At(now) == "partial") ? "Partial book"
                : books.Any(q => q.At(now) == "unavailable") ? "Book unavailable" : null);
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

    internal sealed record LpInput(long TypeId, long Units, long? Fillable, string Status);
    internal sealed record LpOffer(long TypeId, long Units, long Lp, long StoreIsk, long? AnalysisKredits,
        double? Cost, bool? Affordable, bool? IskAffordable, double? GrossPerLp, double? NetPerLp, long? BidDepth,
        IReadOnlyList<LpInput> Inputs, string SaleStatus, double? UnitsPerDay, Books Books);
    internal sealed record LpReport(long? Points, decimal? Wallet, int Offers, IReadOnlyList<LpOffer> Rows);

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
        var history = await DailyAsync(market, destination, ids, ct);
        return items.Select(item =>
        {
            var a = asks[item.TypeId];
            var b = bids[item.TypeId];
            var ask = Buy(a, item.Quantity) / item.Quantity;
            var bid = Sell(b, item.Quantity) / item.Quantity;
            return new Gap(item, origin, destination, ask, bid, history[item.TypeId],
                Books.From([a with { BidRangeIncomplete = false }, b]).With(ask is null || bid is null ? "Insufficient depth" : null));
        }).OrderByDescending(row => row.Difference).ToList();
    }

    public async Task<(List<Haul> Rows, string? Coverage)> HaulAsync(string? item, TradeHub origin, TradeHub destination, double budget,
        double cargo, double freight, StoredCharacter? pilot, CancellationToken ct, HaulBoardRoute? saved = null)
    {
        if (origin == destination) throw new ArgumentException("Choose different hubs");
        var sde = await staticData.GetAsync(ct);
        var tax = await TaxAsync(pilot, ct);
        var discover = saved is null && string.IsNullOrWhiteSpace(item);
        var ids = saved is { } plan ? [plan.TypeId] : discover
            ? (await HaulPlanning.ShortlistHaulsAsync(sde, market, fuzzwork, origin, destination, cargo, budget, tax ?? 0, 0, freight, 24, ct)).Ids
            : Items(item!, sde, 1).Select(i => i.TypeId).ToList();
        if (ids.Any(MarketService.TradesGlobally)) throw new ArgumentException("Global market · PLEX");
        var asks = await QuoteAsync(market, origin, ids, ct);
        var bids = await QuoteAsync(market, destination, ids, ct);
        var rows = ids.Select(id =>
        {
            var a = asks[id];
            var b = bids[id];
            var volume = HaulPlanning.CargoVolume(sde, id);
            var books = Books.From([a with { BidRangeIncomplete = false }, b]);
            HaulPlanning.HaulFill? fill = null;
            if (a.Fresh(requireBids: false) && b.Fresh() && volume is { } size && tax is { } rate)
                fill = HaulPlanning.VerifyHaul(a, b, saved?.Units ?? HaulPlanning.UnitCapacity(cargo, size), budget, rate,
                    double.NegativeInfinity, double.NegativeInfinity, saved?.Units);
            if (fill?.ExpiresAt is { } expires && expires < books.FreshUntil)
                books = books with { FreshUntil = expires };
            var route = fill is null ? null : new HaulBoardRoute(origin.Key, destination.Key, id, fill.Units);
            return new Haul(sde.TypeName(id), id, fill?.Units * volume, fill?.Units, fill?.Cost,
                fill?.Proceeds * (1 - tax), fill?.Profit - freight,
                books.With(volume is null ? "Volume unknown" : tax is null ? TaxState(pilot) : fill is null ? "No load" : null),
                fill?.BuyDepth, fill?.SellDepth, route is null ? null : quoteIds.Issue(route, a.ObservedAt!.Value, b.ObservedAt!.Value), route);
        }).OrderByDescending(r => r.Profit).ToList();
        return (rows, discover ? $"Shortlist · {ids.Count:N0} books" : null);
    }

    internal static async Task<LpReport> LpAsync(long corpId, long redemptions, TradeHub hub, StoredCharacter? pilot,
        MarketService market, CharacterDataService me, InfrastructureService infrastructure, int maxOffers, CancellationToken ct)
    {
        var offers = await infrastructure.GetLoyaltyStoreOffersAsync(corpId, ct)
            ?? throw new ArgumentException("LP store unavailable");
        if (offers.Count == 0) return new(null, null, 0, []);

        var tax = pilot is null ? null : (double?)(await new TradingFeeService(me).ForPilotAsync(pilot, ct))?.SalesTax;
        EsiPage<List<LpBalance>>? points = null;
        EsiPage<decimal?>? cash = null;
        if (pilot is not null)
        {
            points = await TryReadAsync(() => me.GetPageAsync<List<LpBalance>>(pilot, "loyalty/points", ct), ct);
            cash = await TryReadAsync(() => me.GetPageAsync<decimal?>(pilot, "wallet", ct), ct);
        }

        var prices = await market.ReferencePricesAsync(PriceBasis.Estimate, ct);
        double? DiscoveryScore(LoyaltyStoreOffer o)
        {
            if (prices.GetValueOrDefault(o.TypeId) <= 0 || o.RequiredItems.Any(r => prices.GetValueOrDefault(r.TypeId) <= 0)) return null;
            return (prices[o.TypeId] * o.Quantity - o.IskCost - o.RequiredItems.Sum(r => prices[r.TypeId] * r.Quantity)) / o.LpCost;
        }
        var eligible = offers.Where(o => o.LpCost > 0 && o.Quantity > 0 && o.IskCost >= 0 && o.RequiredItems.All(r => r.Quantity > 0));
        var ranked = eligible.OrderByDescending(DiscoveryScore).ThenBy(o => o.OfferId).ToArray();
        long? Points() => points?.Data is { } balances && IsFresh(points)
            ? balances.FirstOrDefault(b => b.CorporationId == corpId)?.LoyaltyPoints ?? 0 : null;
        var lp = Points();
        var candidates = ranked.Take(maxOffers)
            .Concat(ranked.Where(o => lp >= o.LpCost * (decimal)redemptions && o.AkCost is null or 0).Take(10))
            .DistinctBy(o => o.OfferId).ToArray();
        var quotes = await QuoteAsync(market, hub,
            candidates.Select(o => o.TypeId).Concat(candidates.SelectMany(o => o.RequiredItems.Select(r => r.TypeId))), ct);
        var daily = await DailyAsync(market, hub, candidates.Select(o => o.TypeId), ct);
        var now = DateTimeOffset.UtcNow;
        lp = Points();
        var wallet = cash is not null && IsFresh(cash) ? cash.Data : null;
        var rows = candidates.Select(o => ValueLp(o, redemptions, quotes, daily[o.TypeId], lp, wallet, tax, now))
            .OrderByDescending(r => r.NetPerLp ?? r.GrossPerLp).ToArray();
        return new(lp, wallet, offers.Count, rows);
    }

    internal static LpOffer ValueLp(LoyaltyStoreOffer offer, long redemptions, IReadOnlyDictionary<long, Quote> quotes,
        double? unitsPerDay, long? lpBalance, decimal? wallet, double? tax, DateTimeOffset now)
    {
        var units = checked(offer.Quantity * redemptions);
        var lpCost = checked(offer.LpCost * redemptions);
        var iskCost = checked(offer.IskCost * redemptions);
        var akCost = offer.AkCost is > 0 ? checked(offer.AkCost * redemptions) : null;
        var inputs = offer.RequiredItems.GroupBy(r => r.TypeId).Select(g =>
        {
            var quantity = checked(g.Sum(i => i.Quantity) * redemptions);
            var quote = quotes[g.Key];
            var fill = quote.BuyNow(quantity);
            var status = quote.SellStatus(quantity, fill, now);
            return (Input: new LpInput(g.Key, quantity, quote.Fresh(now, requireBids: false) ? fill.Quantity : null, status),
                Cost: status == "available" ? fill.Total : (double?)null);
        }).ToArray();
        var cost = inputs.All(v => v.Cost.HasValue) ? inputs.Sum(v => v.Cost) + iskCost : null;
        var iskAffordable = wallet < iskCost || wallet.HasValue && cost > (double)wallet ? false
            : wallet.HasValue && cost.HasValue ? true : (bool?)null;
        var affordable = lpBalance < lpCost || iskAffordable == false ? false
            : akCost is null && lpBalance.HasValue && iskAffordable == true ? true : (bool?)null;
        var output = quotes[offer.TypeId];
        var sale = output.InstantSell(units);
        var saleStatus = output.BuyStatus(units, sale, now);
        var gross = akCost is null && saleStatus == "available" ? (sale.Total - cost) / lpCost : null;
        var net = gross - sale.Total * tax / lpCost;
        var books = Books.From(inputs.Select(i => quotes[i.Input.TypeId] with { BidRangeIncomplete = false }).Append(output));
        return new(offer.TypeId, units, lpCost, iskCost, akCost, cost, affordable, iskAffordable, gross, net,
            output.Fresh(now) ? sale.Quantity : null, inputs.Select(i => i.Input).ToArray(), saleStatus, unitsPerDay, books);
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
        var listPrice = quote.Fresh(requireBids: false) ? quote.BestSell : null;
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
        var (leftover, outputs) = Reprocessing.Refine(sde, item.TypeId, item.Quantity, yield);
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
        if (!quote.Fresh(requireBids: false)) return null;
        var fill = quote.BuyNow(units);
        return fill.Quantity == units ? fill.Total : null;
    }

    internal static double? Sell(Quote quote, long units)
    {
        if (!quote.Fresh()) return null;
        var fill = quote.InstantSell(units);
        return fill.Quantity == units ? fill.Total : null;
    }

    private static async Task<Dictionary<long, double?>> DailyAsync(MarketService market, TradeHub hub, IEnumerable<long> ids, CancellationToken ct)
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
