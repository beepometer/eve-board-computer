using EveBoardComputer.Computer;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

internal static class HaulPlanning
{
    internal sealed record VerifiedHaul(long TypeId, double Volume, HaulFill Fill,
        DateTimeOffset OriginAt, DateTimeOffset DestinationAt)
    {
        public DateTimeOffset EvidenceAt => OriginAt < DestinationAt ? OriginAt : DestinationAt;
    }

    internal static async Task<object> RefreshHaulQuoteAsync(MarketService market, HaulQuoteIds quoteIds, string quoteId, CancellationToken ct)
    {
        var route = HaulBoardRoute.Parse(quoteId);
        var (origin, destination) = await MarketQuotes.PairAsync(market, TradeHubs.Resolve(route.From),
            TradeHubs.Resolve(route.To), route.TypeId, ct);
        var now = DateTimeOffset.UtcNow;
        var buy = origin.Fresh(now, requireBids: false) ? origin.BuyNow(route.Units, now: now) : default;
        var sell = destination.Fresh(now) ? destination.InstantSell(route.Units, now: now) : default;
        var executable = buy.Quantity == route.Units && sell.Quantity == route.Units;
        return new
        {
            previous_quote_id = quoteId,
            quote_id = executable ? quoteIds.Issue(route, origin.ObservedAt!.Value, destination.ObservedAt!.Value) : null,
            evidence_at = executable ? (origin.ObservedAt < destination.ObservedAt ? origin.ObservedAt : destination.ObservedAt) : null,
            haul_route = route,
            origin_at = origin.ObservedAt,
            destination_at = destination.ObservedAt,
            origin_coverage = QuoteStatus(origin.SellStatus(route.Units, buy, now)),
            destination_coverage = QuoteStatus(destination.BuyStatus(route.Units, sell, now)),
            cost = buy.Quantity == route.Units ? Format.IskAmount(buy.Total) : (double?)null,
            gross_proceeds = sell.Quantity == route.Units ? Format.IskAmount(sell.Total) : (double?)null
        };

        static string QuoteStatus(string status) => status == "available" ? "executable" : status;
    }

    internal static double? CargoVolume(SdeLite sde, long typeId)
    {
        if (!sde.Types.TryGetValue(typeId, out var type)) return null;
        var volume = type.PackagedVolume ?? (sde.Groups.GetValueOrDefault(type.GroupId)?.CategoryId == 6 ? null : type.Volume);
        return volume is > 0 && double.IsFinite(volume.Value) ? volume : null;
    }

    internal static long UnitCapacity(double cargo, double volume)
        => (long)Math.Min(long.MaxValue / 2, Math.Floor(cargo / volume));

    internal static async Task<(List<long> Ids, int Scanned, int Priced, int Affordable)> ShortlistHaulsAsync(
        SdeLite sde, MarketService market, FuzzworkClient fuzzwork, TradeHub origin, TradeHub destination,
        double cargo, double budget, double tax, double minMargin, double minProfit, int limit, CancellationToken ct)
    {
        var reference = await market.ReferencePricesAsync(PriceBasis.Estimate, ct);
        var candidates = reference.Where(p => p.Value >= 50_000).Select(p => p.Key)
            .Where(t => !MarketService.TradesGlobally(t) && sde.Types.TryGetValue(t, out var type)
            && type.Published && CargoVolume(sde, t) is { } volume && volume <= cargo).ToList();
        var asks = await fuzzwork.AggregatesAsync(origin.StationId, candidates, ct);
        var bids = await fuzzwork.AggregatesAsync(destination.StationId, candidates, ct);

        var priced = 0;
        var ranked = new List<(long Id, bool EstimateMeetsThresholds, double EstimatedProfit,
            bool BestPricesMeetThresholds, double UnitProfit)>();
        foreach (var id in candidates)
        {
            if (!asks.TryGetValue(id, out var a) || !bids.TryGetValue(id, out var b)) continue;
            var bestAsk = Positive(a.LowestAsk) ? a.LowestAsk : a.SellPrice;
            var bestBid = Positive(b.HighestBid) ? b.HighestBid : b.BuyPrice;
            if (!Positive(bestAsk) || !Positive(bestBid) || !Positive(a.SellVolume) || !Positive(b.BuyVolume)) continue;
            priced++;

            var capacity = UnitCapacity(cargo, CargoVolume(sde, id)!.Value);
            var maxUnits = Math.Floor(Math.Min(Math.Min(a.SellVolume, b.BuyVolume), Math.Min(capacity, budget / bestAsk)));
            if (maxUnits < 1) continue;

            var ask = Positive(a.SellPrice) ? a.SellPrice : bestAsk;
            var bid = Positive(b.BuyPrice) ? b.BuyPrice : bestBid;
            // Fuzzwork's percentile prices cover 5% of the volume, with at least one unit to probe thin books.
            var depth = Math.Max(1, Math.Min(a.SellVolume, b.BuyVolume) / 20);
            var units = Math.Floor(Math.Min(depth, Math.Min(capacity, budget / ask)));
            var profit = bid * (1 - tax) - ask;
            var estimate = units >= 1 ? units * profit : double.NegativeInfinity;
            var unitProfit = bestBid * (1 - tax) - bestAsk;
            ranked.Add((id, estimate >= minProfit && profit / ask * 100 >= minMargin, estimate,
                maxUnits * unitProfit >= minProfit && unitProfit / bestAsk * 100 >= minMargin, unitProfit));
        }

        var byDepth = ranked.OrderByDescending(row => row.EstimateMeetsThresholds)
            .ThenByDescending(row => row.EstimatedProfit).ThenBy(row => row.Id);
        var bySpread = ranked.OrderByDescending(row => row.BestPricesMeetThresholds)
            .ThenByDescending(row => row.UnitProfit).ThenBy(row => row.Id);
        // Reserve probes for strong individual orders that the percentile average can hide.
        var ids = byDepth.Zip(bySpread, (depth, spread) => (depth.Id, spread.Id))
            .SelectMany(pair => new[] { pair.Item1, pair.Item2 }).Distinct().Take(limit).ToList();
        return (ids, candidates.Count, priced, ranked.Count);

        static bool Positive(double value) => value > 0 && double.IsFinite(value);
    }

    internal sealed record HaulFill(long Units, double Cost, double Proceeds, double Profit, double Margin,
        long BuyDepth, long SellDepth, DateTimeOffset? ExpiresAt);

    internal sealed record HaulEvaluation(HaulFill? Deal, HaulFill? BestFill, string? NoFillReason = null);

    internal static string ThresholdMiss(HaulFill fill, double minMargin, double minProfit)
        => fill.Margin < minMargin ? fill.Profit < minProfit ? "below_margin_and_profit" : "below_margin" : "below_profit";

    internal static HaulFill? VerifyHaul(MarketQuotes.Quote origin, MarketQuotes.Quote destination,
        long capacity, double budget, double tax, double minMargin, double minProfit, long? exactUnits = null)
        => EvaluateHaul(origin, destination, capacity, budget, tax, minMargin, minProfit, exactUnits).Deal;

    internal static HaulEvaluation EvaluateHaul(MarketQuotes.Quote origin, MarketQuotes.Quote destination,
        long capacity, double budget, double tax, double minMargin, double minProfit, long? exactUnits = null)
    {
        if (origin.Coverage != "complete" || destination.Coverage != "complete" || destination.BidRangeIncomplete)
            return new(null, null, "books_unavailable");
        if (capacity <= 0) return new(null, null, "over_cargo");
        var now = DateTimeOffset.UtcNow;
        var asks = origin.ActiveAsks(now);
        var bids = destination.ActiveBids(now);
        if (!asks.Any() || !bids.Any()) return new(null, null, "insufficient_depth");
        var maxBuy = origin.BuyNow(capacity, budget, now);
        var max = maxBuy.Quantity;
        if (max == 0)
            return new(null, null, origin.BuyNow(capacity, now: now).Quantity > 0 ? "over_budget" : "insufficient_depth");
        var maxSell = destination.InstantSell(max, now: now);

        if (exactUnits is { } requested)
        {
            if (requested > max) return new(null, null, "insufficient_depth");
            var exactBuy = origin.BuyNow(requested, budget, now);
            var exactSell = destination.InstantSell(requested, now: now);
            if (exactBuy.Quantity != requested || exactSell.Quantity != requested)
                return new(null, null, "insufficient_depth");
            var profit = exactSell.Total * (1 - tax) - exactBuy.Total;
            var margin = profit / exactBuy.Total * 100;
            var exact = new HaulFill(requested, exactBuy.Total, exactSell.Total, profit, margin, max,
                maxSell.Quantity, EarliestExpiry(exactBuy, exactSell));
            return new(margin >= minMargin && profit >= minProfit ? exact : null, exact);
        }

        var quantities = new HashSet<long> { max };
        // Try depth tiers as smaller alternatives when a full hold would erode the margin.
        foreach (var orders in new[] { asks, bids })
        {
            long depth = 0;
            foreach (var order in orders)
            {
                var minimum = Math.Min(Math.Max(1, order.MinVolume), order.VolumeRemain);
                if (minimum > max - depth) continue;
                quantities.Add(depth + minimum - 1);
                quantities.Add(depth + minimum);
                depth += Math.Min(order.VolumeRemain, max - depth);
                quantities.Add(depth);
                if (depth == max) break;
            }
        }

        HaulFill? bestDeal = null;
        HaulFill? bestFill = null;
        foreach (var quantity in quantities.Where(q => q > 0))
        {
            var buy = origin.BuyNow(quantity, budget, now);
            var sell = destination.InstantSell(buy.Quantity, now: now);
            if (sell.Quantity == 0) continue;
            if (sell.Quantity != buy.Quantity)
            {
                buy = origin.BuyNow(sell.Quantity, budget, now);
                if (buy.Quantity != sell.Quantity) continue;
            }
            var profit = sell.Total * (1 - tax) - buy.Total;
            var margin = profit / buy.Total * 100;
            var fill = new HaulFill(buy.Quantity, buy.Total, sell.Total, profit, margin, max,
                Math.Max(buy.Quantity, maxSell.Quantity), EarliestExpiry(buy, sell));
            if (bestFill is null || profit > bestFill.Profit)
                bestFill = fill;
            if (margin >= minMargin && profit >= minProfit && (bestDeal is null || profit > bestDeal.Profit))
                bestDeal = fill;
        }
        return new(bestDeal, bestFill, bestFill is null ? "insufficient_depth" : null);

        DateTimeOffset? EarliestExpiry(MarketQuotes.Fill buy, MarketQuotes.Fill sell)
            => new[] { buy.ExpiresAt, sell.ExpiresAt, maxBuy.ExpiresAt, maxSell.ExpiresAt }.Min();
    }
}
