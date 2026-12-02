using EveBoardComputer.Esi;
using EveBoardComputer.Auth;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Logging.Abstractions;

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
    public async Task SharedRateLimitHoldsOtherClientsAndPacesDifferentQueuedReads()
    {
        var folder = Path.Combine(Path.GetTempPath(), "evebc-esi-" + Guid.NewGuid().ToString("N"));
        var time = new FakeTimeProvider();
        var options = new EsiClientOptions { CheckRouteHealth = false };
        var firstHttp = new MockHttpMessageHandler();
        var secondHttp = new MockHttpMessageHandler();
        using var first = new EsiClient(new HttpClient(firstHttp), options, NullLogger<EsiClient>.Instance, time, folder);
        using var second = new EsiClient(new HttpClient(secondHttp), options, NullLogger<EsiClient>.Instance, time, folder);
        try
        {
            firstHttp.Queue429(TimeSpan.FromSeconds(70));
            await Assert.ThrowsAsync<EsiApiException>(() => first.GetAsync<int[]>("/test/1"));
            Assert.Empty(secondHttp.Requests);
            await Assert.ThrowsAsync<EsiApiException>(() => second.GetAsync<int[]>("/test/2"));
            Assert.Empty(secondHttp.Requests);

            time.Advance(TimeSpan.FromSeconds(69));
            firstHttp.QueueJsonResponse(new[] { 1 });
            secondHttp.QueueJsonResponse(new[] { 2 });
            var read1 = first.GetAsync<int[]>("/test/1");
            var read2 = second.GetAsync<int[]>("/test/2");
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(read1, read2).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, firstHttp.Requests.Count + secondHttp.Requests.Count);
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.WhenAll(read1, read2).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { 1 }, await read1);
            Assert.Equal(new[] { 2 }, await read2);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredGrantCannotSendQueuedWriteOrRetry(bool retry)
    {
        var time = new FakeTimeProvider();
        var (client, handler) = TestEsiClientFactory.Create(time);
        using var retirement = new CancellationTokenSource();
        var retiring = new EsiAuth(1, "token") { Retired = retirement.Token };
        const string path = "/characters/1/fittings/";
        var delay = TimeSpan.FromSeconds(5);
        handler.Queue429(retry ? delay : TimeSpan.FromSeconds(70)).QueueJsonResponse(new { ok = true });
        if (!retry)
        {
            await Assert.ThrowsAsync<EsiApiException>(() => client.WriteAsync(HttpMethod.Post, path, null, retiring));
            Assert.Single(handler.Requests);
            time.Advance(TimeSpan.FromSeconds(65));
        }
        var write = client.WriteAsync(HttpMethod.Post, path, null, retiring);
        Assert.False(write.IsCompleted);
        Assert.Single(handler.Requests);

        retirement.Cancel();
        time.Advance(delay);

        await Assert.ThrowsAsync<SsoException>(() => write.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(handler.Requests);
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
