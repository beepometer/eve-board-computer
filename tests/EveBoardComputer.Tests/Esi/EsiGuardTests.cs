using EveBoardComputer.Esi;

namespace EveBoardComputer.Tests.Esi;

public sealed class EsiGuardTests
{
    [Theory]
    [InlineData("/characters/90000001/wallet/?datasource=tranquility", "/characters/{}/wallet")]
    [InlineData("/markets/10000002/orders/?type_id=34", "/markets/{}/orders")]
    [InlineData("/universe/system_kills/", "/universe/system_kills")]
    [InlineData("/route/30000142/30002187", "/route/{}/{}")]
    public void Template_ReplacesIds(string path, string template)
        => Assert.Equal(template, EsiClient.Template(path));

    [Fact]
    public async Task Budgets_AreLearnedFromRateLimitHeaders()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueWithRateLimit(new[] { 1 }, "char-wallet", 140, "150/15m");

        await client.GetAsync<int[]>("/characters/1/wallet/");

        var budget = Assert.Single(client.Budgets);
        Assert.Equal("char-wallet", budget.Group);
        Assert.Equal(140, budget.Remaining);
        Assert.Equal(150, budget.Limit);
        Assert.Equal("15m", budget.Window);
    }
}
