using System.Text.Json;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

internal static class MarketQuotes
{
    internal sealed record Quote(List<MarketOrder> Asks, List<MarketOrder> Bids, string Coverage,
        DateTimeOffset? ObservedAt = null, DateTimeOffset? FreshUntil = null)
    {
        public bool Fresh(DateTimeOffset? now = null) => Coverage == "complete" && ObservedAt.HasValue
            && FreshUntil > (now ?? DateTimeOffset.UtcNow);

        public double? BestSell => Asks.FirstOrDefault()?.Price;
        public double? BestBuy => Bids.FirstOrDefault()?.Price;
        public string? EmptyStatus => Coverage == "complete" && Asks.Count == 0 && Bids.Count == 0 ? "no_orders" : null;

        public Fill BuyNow(long quantity, double budget = double.PositiveInfinity) => FillOrders(Asks, quantity, budget);
        public Fill InstantSell(long quantity) => FillOrders(Bids, quantity, double.PositiveInfinity);

        public string SellStatus(long requested, Fill fill) => SideStatus(Asks, requested, fill);
        public string BuyStatus(long requested, Fill fill) => SideStatus(Bids, requested, fill);

        private string SideStatus(List<MarketOrder> orders, long requested, Fill fill) => Coverage != "complete" ? Coverage :
            orders.Count == 0 ? "empty" : fill.Quantity < requested ? "insufficient_depth" : "available";

        private static Fill FillOrders(List<MarketOrder> orders, long quantity, double budget)
        {
            if (quantity <= 0) return default;
            long filled = 0;
            double total = 0;
            decimal? exact = 0;
            foreach (var order in orders)
            {
                var take = Math.Min(quantity - filled, order.VolumeRemain);
                if (take * order.Price > budget - total)
                    take = Math.Max(0, (long)Math.Floor((budget - total) / order.Price));
                if (take < Math.Min(Math.Max(1, order.MinVolume), order.VolumeRemain))
                    continue;
                filled += take;
                total += take * order.Price;
                try { exact += take * (decimal)order.Price; }
                catch (OverflowException) { exact = null; }
                if (filled == quantity) break;
            }
            return new Fill(filled, total, exact);
        }
    }

    internal readonly record struct Fill(long Quantity, double Total, decimal? ExactTotal)
    {
        public double? QuotedTotal => Quantity == 0 ? null : Math.Round(Total);
    }

    /// <summary>Orders at one station for many types, with coverage (bounded parallel reads).</summary>
    internal static async Task<Dictionary<long, Quote>> QuoteAsync(MarketService market, TradeHub hub, IEnumerable<long> typeIds, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(6);
        var quotes = await Task.WhenAll(typeIds.Distinct().Select(async id =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var snapshot = await market.GetOrderBookAsync(hub.RegionId, id, 3, ct);
                var book = snapshot.Orders.Where(o => (MarketService.TradesGlobally(id) || o.LocationId == hub.StationId)
                    && o.VolumeRemain > 0 && double.IsFinite(o.Price) && o.Price > 0).ToList();
                return (id, new Quote(book.Where(o => !o.IsBuyOrder).OrderBy(o => o.Price).ToList(),
                    book.Where(o => o.IsBuyOrder).OrderByDescending(o => o.Price).ToList(),
                    snapshot.TotalPages == 0 ? "unavailable" : snapshot.Partial ? "partial" : "complete",
                    snapshot.ObservedAt, snapshot.FreshUntil));
            }
            catch (Exception ex) when (ex is Esi.EsiApiException or JsonException)
            {
                return (id, new Quote([], [], "unavailable"));
            }
            finally
            {
                gate.Release();
            }
        }));
        return quotes.ToDictionary(q => q.id, q => q.Item2);
    }
    internal static async Task<(Quote Origin, Quote Destination)> PairAsync(
        MarketService market, TradeHub origin, TradeHub destination, long typeId, CancellationToken ct)
    {
        var asks = QuoteAsync(market, origin, [typeId], ct);
        var bids = QuoteAsync(market, destination, [typeId], ct);
        await Task.WhenAll(asks, bids);
        return ((await asks)[typeId], (await bids)[typeId]);
    }

}
