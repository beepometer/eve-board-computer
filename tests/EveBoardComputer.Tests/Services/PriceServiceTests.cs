using EveBoardComputer.Models;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tests.Services;

public sealed class PriceServiceTests
{
    private static readonly MarketPrice Both = new() { TypeId = 1, AveragePrice = 100, AdjustedPrice = 90 };
    private static readonly MarketPrice ZeroAverage = new() { TypeId = 2, AveragePrice = 0, AdjustedPrice = 90 };
    private static readonly MarketPrice AdjustedOnly = new() { TypeId = 3, AdjustedPrice = 90 };
    private static readonly MarketPrice None = new() { TypeId = 4 };

    [Fact]
    public void Estimate_IsTheAverage_ElseTheAdjustedPrice()
    {
        Assert.Equal(100, PriceService.Reference(Both));
        Assert.Equal(90, PriceService.Reference(ZeroAverage)); // an average of 0 means "no trades", not "worthless"
        Assert.Equal(90, PriceService.Reference(AdjustedOnly));
        Assert.Equal(0, PriceService.Reference(None));
    }

    [Fact]
    public void Adjusted_IsTheAdjustedPriceOnly()
    {
        Assert.Equal(90, PriceService.Reference(Both, PriceBasis.Adjusted));
        Assert.Equal(0, PriceService.Reference(new MarketPrice { TypeId = 5, AveragePrice = 100 }, PriceBasis.Adjusted));
    }

    [Fact]
    public async Task ReferencePrices_FromEsi()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[]
        {
            new { type_id = 34, average_price = 5.1, adjusted_price = 4.9 },
            new { type_id = 35, average_price = 0.0, adjusted_price = 12.0 }
        });
        var prices = await new MarketService(client).ReferencePricesAsync(PriceBasis.Estimate, CancellationToken.None);
        Assert.Equal(5.1, prices[34]);
        Assert.Equal(12.0, prices[35]);
    }
}
