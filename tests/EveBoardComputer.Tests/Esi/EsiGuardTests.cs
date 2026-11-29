using EveBoardComputer.Esi;
using Microsoft.Extensions.Time.Testing;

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

    [Fact]
    public async Task AFailedHealthRefreshDoesNotBlockARecoveredRoute()
    {
        var time = new FakeTimeProvider();
        var (client, handler) = TestEsiClientFactory.Create(time, checkRouteHealth: true);
        handler.QueueJsonResponse(new { routes = new[] { new { method = "GET", path = "/test/", status = "Down" } } })
            .Queue500();

        await Assert.ThrowsAsync<EsiApiException>(() => client.GetAsync<int[]>("/test/"));
        Assert.Equal(["GET /test: Down"], client.UnhealthyRoutes);
        Assert.Equal("/test/", handler.LastRequest.RequestUri!.AbsolutePath);

        for (var i = 0; i < 2; i++)
        {
            time.Advance(TimeSpan.FromMinutes(5));
            handler.Queue500().QueueJsonResponse(new[] { 1 });
            Assert.Equal([1], await client.GetAsync<List<int>>("/test/"));
        }
        Assert.Empty(client.UnhealthyRoutes);
        Assert.Equal(3, handler.Requests.Count(r => r.RequestUri!.AbsolutePath == "/meta/status"));
    }
}
