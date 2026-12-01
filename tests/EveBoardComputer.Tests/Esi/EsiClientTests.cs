using System.Net;
using System.Text;
using EveBoardComputer.Esi;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Esi;

public class EsiClientTests
{
    [Fact]
    public async Task GetAsync_ReturnsDeserializedResponse()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 10000001L, 10000002L });

        var result = await client.GetAsync<List<long>>("/universe/regions/");

        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Contains(10000002L, result);
    }

    [Fact]
    public async Task GetAsync_SendsUserAgentHeader()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 1L });

        await client.GetAsync<List<long>>("/universe/regions/");

        var ua = handler.LastRequest.Headers.UserAgent.ToString();
        Assert.Contains("eve-mcp-server-tests", ua);
    }

    [Fact]
    public async Task GetAsync_SendsCompatibilityDateHeader()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 1L });

        await client.GetAsync<List<long>>("/universe/regions/");

        Assert.True(handler.LastRequest.Headers.TryGetValues("X-Compatibility-Date", out var values));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", values!.Single());
    }

    [Fact]
    public async Task GetAsync_AppendsDatasource()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 1L });

        await client.GetAsync<List<long>>("/universe/regions/");

        Assert.Contains("datasource=tranquility", handler.LastRequest.RequestUri!.Query);
    }

    [Fact]
    public async Task GetAsync_AppendsDatasource_WithExistingQueryString()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 1L });

        await client.GetAsync<List<long>>("/markets/10000002/orders/?order_type=all");

        var query = handler.LastRequest.RequestUri!.Query;
        Assert.Contains("order_type=all", query);
        Assert.Contains("datasource=tranquility", query);
    }

    [Fact]
    public async Task GetAsync_CachesETagAndSendsIfNoneMatch()
    {
        var (client, handler) = TestEsiClientFactory.Create();

        // First call: returns 200 with ETag
        handler.QueueJsonResponse(new[] { 1L, 2L }, etag: "abc123");
        var first = await client.GetAsync<List<long>>("/universe/regions/");

        // Second call: returns 304 → should use cached value
        handler.Queue304();
        var second = await client.GetAsync<List<long>>("/universe/regions/");

        Assert.Equal(first, second);

        // Verify If-None-Match was sent on second request
        var secondRequest = handler.Requests[1];
        Assert.Contains("\"abc123\"", secondRequest.Headers.IfNoneMatch.ToString());
    }

    [Fact]
    public async Task GetAsync_HonorsExpires_ServesFromCacheWithoutRequest()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 1L, 2L }, etag: "abc123", expiresIn: TimeSpan.FromMinutes(5));

        var first = await client.GetAsync<List<long>>("/universe/regions/");
        // No second response queued: a network call would throw in the mock handler
        var second = await client.GetAsync<List<long>>("/universe/regions/");

        Assert.Equal(first, second);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetAsync_RetriesOn429WithRetryAfter()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.Queue429ThenSuccess(new[] { 42L });

        var result = await client.GetAsync<List<long>>("/test/");

        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal(42L, result[0]);
        Assert.Equal(2, handler.Requests.Count); // 429 + retry
    }

    [Fact]
    public async Task GetAsync_GivesUpAfterRepeated429()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.Queue429().Queue429().Queue429();

        var ex = await Assert.ThrowsAsync<EsiApiException>(() => client.GetAsync<List<long>>("/test/"));

        Assert.Equal(429, ex.StatusCode);
        Assert.Equal(3, handler.Requests.Count); // initial + 2 retries, no infinite loop
    }

    [Fact]
    public async Task LongRetryAfterWithoutAGroupBlocksTheRouteUntilTheFullDeadline()
    {
        var time = new FakeTimeProvider();
        var (client, handler) = TestEsiClientFactory.Create(time);
        var deadline = time.GetUtcNow().AddSeconds(180);
        handler.Queue429(TimeSpan.FromSeconds(180));
        handler.QueueJsonResponse(new[] { 42L });

        var first = await Assert.ThrowsAsync<EsiApiException>(() => client.GetAsync<List<long>>("/characters/1/wallet/"));
        Assert.Equal(429, first.StatusCode);
        Assert.Equal(deadline, first.RetryAfter);
        time.Advance(TimeSpan.FromSeconds(60));
        var other = await Assert.ThrowsAsync<EsiApiException>(() => client.GetAsync<List<long>>("/characters/2/wallet/"));
        Assert.Equal(deadline, other.RetryAfter);

        time.Advance(TimeSpan.FromSeconds(60));
        var retry = client.GetAsync<List<long>>("/characters/1/wallet/");
        var concurrent = client.GetAsync<List<long>>("/characters/2/wallet/");
        handler.QueueJsonResponse(new[] { 42L });
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(retry.IsCompleted);
        Assert.False(concurrent.IsCompleted);
        Assert.Single(handler.Requests);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new[] { 42L }, await retry.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 42L }, await concurrent.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task RateGroupBudgetBelongsToOneApplicationAndCharacter()
    {
        var time = new FakeTimeProvider();
        var (client, handler) = TestEsiClientFactory.Create(time);
        var first = new EsiAuth(1, "token1", "app1");
        var otherCharacter = new EsiAuth(2, "token2", "app1");
        var otherApp = new EsiAuth(1, "token3", "app2");
        handler.QueueWithRateLimit(new[] { 1L }, "wallet", 0, "150/15m")
            .QueueWithRateLimit(new[] { 2L }, "wallet", 100, "150/15m")
            .QueueWithRateLimit(new[] { 3L }, "wallet", 100, "150/15m")
            .QueueWithRateLimit(new[] { 4L }, "wallet", 100, "150/15m");

        await client.GetAsync<List<long>>("/characters/1/wallet/", first);
        Assert.Equal(new[] { 2L }, await client.GetAsync<List<long>>("/characters/2/wallet/", otherCharacter).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 3L }, await client.GetAsync<List<long>>("/characters/1/wallet/", otherApp).WaitAsync(TimeSpan.FromSeconds(5)));

        var held = client.GetAsync<List<long>>("/characters/1/wallet/", first);
        Assert.False(held.IsCompleted);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains(client.Budgets, b => b.CharacterId == 1 && b.Remaining == 0);
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(new[] { 4L }, await held.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task RateGroupMappingsDistinguishMethodsOnTheSameRoute()
    {
        var time = new FakeTimeProvider();
        var (client, handler) = TestEsiClientFactory.Create(time);
        handler.QueueWithRateLimit(new[] { 1L }, "read", 0, "150/15m")
            .QueueWithRateLimit(new[] { 2L }, "write", 100, "150/15m")
            .QueueJsonResponse(new[] { 3L });

        await client.GetAsync<List<long>>("/test/");
        Assert.Equal(new[] { 2L }, await client.PostAsync<List<long>>("/test/").WaitAsync(TimeSpan.FromSeconds(5)));
        var held = client.GetAsync<List<long>>("/test/");
        Assert.False(held.IsCompleted);
        Assert.Equal(2, handler.Requests.Count);
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(new[] { 3L }, await held.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task GetAsync_ReturnsNullOn404()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.Queue404();

        var result = await client.GetAsync<List<long>>("/test/");

        Assert.Null(result);
    }

    [Fact]
    public async Task GetAsync_ThrowsOn5xx()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.Queue500();

        var ex = await Assert.ThrowsAsync<EsiApiException>(() => client.GetAsync<List<long>>("/test/"));

        Assert.Equal(500, ex.StatusCode);
    }

    [Fact]
    public async Task GetAsync_ThrowsOn4xxOtherThan404()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueResponse(HttpStatusCode.BadRequest, new { error = "invalid parameter" });

        var ex = await Assert.ThrowsAsync<EsiApiException>(() => client.GetAsync<List<long>>("/test/"));

        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("400", ex.Message);
        Assert.DoesNotContain("invalid parameter", ex.Message);
    }

    [Fact]
    public async Task PostAsync_SendsJsonBodyAndReturnsResult()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        var expected = new { characters = new[] { new { id = 123L, name = "Test" } } };
        handler.QueueJsonResponse(expected);

        var result = await client.PostAsync<object>("/universe/ids/", new[] { "Test" });

        Assert.NotNull(result);
        Assert.Equal(HttpMethod.Post, handler.LastRequest.Method);
    }

    [Fact]
    public async Task WriteAsync_SendsFittingJsonBodyWithContentLength()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueResponse(HttpStatusCode.Created, new { fitting_id = 42 });
        var fitting = new
        {
            name = "Test fit",
            description = "Saved by your board computer",
            ship_type_id = 587,
            items = new[] { new { type_id = 34, flag = "Cargo", quantity = 100 } }
        };
        const string expectedBody = """{"name":"Test fit","description":"Saved by your board computer","ship_type_id":587,"items":[{"type_id":34,"flag":"Cargo","quantity":100}]}""";

        await client.WriteAsync(HttpMethod.Post, "/characters/1/fittings", fitting, new EsiAuth(1, "token"));

        Assert.Equal(expectedBody, Assert.Single(handler.RequestBodies));
        Assert.Equal((long)Encoding.UTF8.GetByteCount(expectedBody), Assert.Single(handler.RequestContentLengths));
    }

    [Fact]
    public async Task PostAsync_RetriesOn429()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.Queue429ThenSuccess(new[] { 1L, 2L });

        var result = await client.PostAsync<List<long>>("/test/", new[] { "a" });

        Assert.NotNull(result);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task PostAsync_GivesUpAfterRepeated429()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.Queue429().Queue429().Queue429();

        var ex = await Assert.ThrowsAsync<EsiApiException>(() => client.PostAsync<List<long>>("/test/", new[] { "a" }));

        Assert.Equal(429, ex.StatusCode);
        Assert.Equal(3, handler.Requests.Count);
    }
}
