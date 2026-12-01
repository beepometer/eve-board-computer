using System.Text.Json;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

internal static class MarketQuotes
{
    internal sealed record Quote(List<MarketOrder> Asks, List<MarketOrder> Bids, string Coverage,
        DateTimeOffset? ObservedAt = null, DateTimeOffset? FreshUntil = null, bool BidRangeIncomplete = false)
    {
        public string At(DateTimeOffset now, bool requireBids = true)
            => Coverage == "unavailable" ? Coverage
                : ObservedAt is null || FreshUntil is null ? "unavailable"
                : FreshUntil <= now ? "stale"
                : requireBids && BidRangeIncomplete ? "partial" : Coverage;

        public bool Fresh(DateTimeOffset? now = null, bool requireBids = true)
            => At(now ?? DateTimeOffset.UtcNow, requireBids) == "complete";

        public double? BestSell => Asks.FirstOrDefault()?.Price;
        public double? BestBuy => Bids.FirstOrDefault()?.Price;
        public string? EmptyStatus => Coverage == "complete" && Asks.Count == 0 && Bids.Count == 0 ? "no_orders" : null;

        public Fill BuyNow(long quantity, double budget = double.PositiveInfinity) => FillOrders(Asks, quantity, budget);
        public Fill InstantSell(long quantity, decimal? floor = null)
            => FillOrders(floor is { } minimum ? Bids.TakeWhile(o => (decimal)o.Price >= minimum) : Bids,
                quantity, double.PositiveInfinity);

        public string SellStatus(long requested, Fill fill, DateTimeOffset? now = null)
            => SideStatus(Asks, requested, fill, At(now ?? DateTimeOffset.UtcNow, requireBids: false));
        public string BuyStatus(long requested, Fill fill, DateTimeOffset? now = null)
            => SideStatus(Bids, requested, fill, At(now ?? DateTimeOffset.UtcNow));

        private static string SideStatus(List<MarketOrder> orders, long requested, Fill fill, string coverage)
            => coverage != "complete" ? coverage : orders.Count == 0 ? "empty"
                : fill.Quantity < requested ? "insufficient_depth" : "available";

        private static Fill FillOrders(IEnumerable<MarketOrder> orders, long quantity, double budget)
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
        var reach = new Lazy<Task<(SdeLite? Map, long System, Dictionary<long, int>? Distances)>>(async () =>
        {
            var map = market.Universe is { } universe
                ? await CharacterDataService.TryReadAsync(() => universe.LiteAsync(ct), ct) : null;
            var system = map?.StationSystem.GetValueOrDefault(hub.StationId) ?? 0;
            return (map, system, system == 0 ? null : Galaxy.Distances(map!, system, 40, false));
        });
        using var gate = new SemaphoreSlim(6);
        var quotes = await Task.WhenAll(typeIds.Distinct().Select(async id =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var snapshot = await market.GetOrderBookAsync(hub.RegionId, id, 3, ct);
                var global = MarketService.TradesGlobally(id);
                var book = snapshot.Orders.Where(o => o.VolumeRemain > 0 && double.IsFinite(o.Price) && o.Price > 0).ToList();
                var asks = book.Where(o => !o.IsBuyOrder && (global || o.LocationId == hub.StationId)).OrderBy(o => o.Price).ToList();
                var bids = new List<MarketOrder>();
                var unresolved = false;
                foreach (var bid in book.Where(o => o.IsBuyOrder).OrderByDescending(o => o.Price))
                {
                    bool? eligible = global || bid.LocationId == hub.StationId || bid.Range == "region"
                        ? true : bid.Range == "station" ? false : await ReachesHubAsync(bid);
                    if (eligible == true) bids.Add(bid);
                    else if (eligible is null) unresolved = true;
                }
                return (id, new Quote(asks, bids,
                    snapshot.TotalPages == 0 ? "unavailable" : snapshot.Partial ? "partial" : "complete",
                    snapshot.ObservedAt, snapshot.FreshUntil, unresolved));
            }
            catch (Exception ex) when (ex is Esi.EsiApiException or JsonException or HttpRequestException or IOException
                || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return (id, new Quote([], [], "unavailable"));
            }
            finally
            {
                gate.Release();
            }
        }));
        return quotes.ToDictionary(q => q.id, q => q.Item2);

        async Task<bool?> ReachesHubAsync(MarketOrder bid)
        {
            var (map, system, distances) = await reach.Value;
            if (system == 0 || bid.SystemId <= 0 || map?.Systems.ContainsKey(bid.SystemId) != true) return null;
            if (bid.Range == "solarsystem") return bid.SystemId == system;
            if (!int.TryParse(bid.Range, out var jumps) || jumps is <= 0 or > 40) return null;
            return distances!.TryGetValue(bid.SystemId, out var distance) && distance <= jumps;
        }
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
