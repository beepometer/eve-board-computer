using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>Which of CCP's two reference prices (/markets/prices) a figure is based on.</summary>
public enum PriceBasis
{
    /// <summary>What an item is roughly worth: CCP's average price, else its adjusted price. For valuing assets, blueprints, LP offers, haul candidates.</summary>
    Estimate,

    /// <summary>CCP's adjusted price only: the game's own "estimated item value", which industry job costs are based on.</summary>
    Adjusted
}

/// <summary>
/// One formula for CCP reference prices, so every tool that estimates a value agrees.
/// Live hub prices (order books, Fuzzwork) are separate: these are for rough estimates and ranking.
/// </summary>
public static class PriceService
{
    public static double Reference(MarketPrice price, PriceBasis basis = PriceBasis.Estimate) => basis switch
    {
        PriceBasis.Adjusted => price.AdjustedPrice ?? 0,
        _ => price.AveragePrice is > 0 ? price.AveragePrice.Value : price.AdjustedPrice ?? 0
    };

    /// <summary>Type → reference price (types CCP lists without any price map to 0).</summary>
    public static Dictionary<long, double> Reference(IEnumerable<MarketPrice> prices, PriceBasis basis = PriceBasis.Estimate)
    {
        var result = new Dictionary<long, double>();
        foreach (var p in prices)
            result[p.TypeId] = Reference(p, basis);
        return result;
    }

    /// <summary>Reference prices for every type (ESI caches /markets/prices for an hour).</summary>
    public static async Task<Dictionary<long, double>> ReferencePricesAsync(this MarketService market, PriceBasis basis, CancellationToken ct)
        => Reference(await market.GetPricesAsync(ct) ?? [], basis);
}
