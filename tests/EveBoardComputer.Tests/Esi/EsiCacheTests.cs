using System.Net;
using EveBoardComputer.Esi;
using EveBoardComputer.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Esi;

/// <summary>Response cache: UTF-8 bodies, Expires/ETag semantics, and the separate bulk cache (#20).</summary>
public class EsiCacheTests
{
    private static (EsiClient Client, MockHttpMessageHandler Handler) Create(long mainBytes, long bulkBytes)
    {
        var handler = new MockHttpMessageHandler();
        var client = new EsiClient(new HttpClient(handler), new EsiClientOptions
        {
            UserAgent = "eve-mcp-server-tests/1.0.0",
            CheckRouteHealth = false,
            MaxCacheSizeBytes = mainBytes,
            MaxBulkCacheSizeBytes = bulkBytes
        }, NullLogger<EsiClient>.Instance);
        return (client, handler);
    }

    private sealed record Thing(long Id, string Name);

    [Fact]
    public async Task Hit_ReturnsAFreshCopyEachTime()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new List<long> { 1, 2, 3 }, expiresIn: TimeSpan.FromMinutes(5));

        var first = await client.GetAsync<List<long>>("/universe/regions/");
        first!.Clear(); // a caller editing its result must not change the cached response
        var second = await client.GetAsync<List<long>>("/universe/regions/");

        Assert.Equal([1L, 2L, 3L], second);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Hit_RoundTripsNonAsciiText()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new Thing(7, "Jita IV - Moon 4 · Caldari Navy Assembly Plant ✓ Ærøskøbing"), expiresIn: TimeSpan.FromMinutes(5));

        var first = await client.GetAsync<Thing>("/universe/stations/7/");
        var second = await client.GetAsync<Thing>("/universe/stations/7/");

        Assert.Equal(first, second);
        Assert.Equal("Jita IV - Moon 4 · Caldari Navy Assembly Plant ✓ Ærøskøbing", second!.Name);
    }

    [Fact]
    public async Task ExpiredEntry_RevalidatesWithETag_AndKeepsPages()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 5L }, etag: "v1", expiresIn: TimeSpan.FromSeconds(-1), pages: 3);
        handler.Queue304();

        var first = await client.GetPageAsync<List<long>>("/markets/10000002/orders/?page=1");
        var second = await client.GetPageAsync<List<long>>("/markets/10000002/orders/?page=1");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("\"v1\"", handler.Requests[1].Headers.IfNoneMatch.ToString());
        Assert.Equal(first.Data, second.Data);
        Assert.Equal(3, second.TotalPages);
    }

    [Fact]
    public async Task NoETagNoExpires_IsNotCached()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 1L }).QueueJsonResponse(new[] { 2L });

        var first = await client.GetAsync<List<long>>("/test/");
        var second = await client.GetAsync<List<long>>("/test/");

        Assert.Equal([1L], first);
        Assert.Equal([2L], second);
        Assert.Empty(handler.Requests[1].Headers.IfNoneMatch);
    }

    [Fact]
    public async Task NoCacheRequiresValidationEvenWithFutureExpires()
    {
        const string path = "/characters/1/skillqueue/";
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueResponse(HttpStatusCode.OK, new[] { 1 }, etag: "v1", expiresIn: TimeSpan.FromHours(1), cacheControl: "no-cache")
            .Queue304().Queue304();

        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(1), r => Assert.Contains("\"v1\"", r.Headers.IfNoneMatch.ToString()));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotModified)]
    public async Task NoStoreEvictsAnExistingValidator(HttpStatusCode status)
    {
        const string path = "/characters/1/skillqueue/";
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 1 }, etag: "v1")
            .QueueResponse(status, status == HttpStatusCode.OK ? new[] { 2 } : null, etag: "v1",
                expiresIn: TimeSpan.FromHours(1), cacheControl: "no-store")
            .QueueJsonResponse(new[] { 3 });

        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        Assert.Equal([status == HttpStatusCode.OK ? 2 : 1], await client.GetAsync<List<int>>(path));
        Assert.Equal([3], await client.GetAsync<List<int>>(path));
        Assert.Empty(handler.LastRequest.Headers.IfNoneMatch);
    }

    [Fact]
    public async Task MaxAgeOverridesExpiresAndRevalidationCanChangeThePolicy()
    {
        const string path = "/characters/1/skillqueue/";
        var time = new FakeTimeProvider();
        var (client, handler) = TestEsiClientFactory.Create(time);
        handler.QueueResponse(HttpStatusCode.OK, new[] { 1 }, etag: "v1", expiresIn: TimeSpan.FromHours(1),
                cacheControl: "max-age=30", age: TimeSpan.FromSeconds(20))
            .QueueResponse(HttpStatusCode.NotModified, expiresIn: TimeSpan.FromHours(1), cacheControl: "no-cache")
            .QueueResponse(HttpStatusCode.NotModified, cacheControl: "max-age=60");

        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        Assert.Single(handler.Requests);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal([1], await client.GetAsync<List<int>>(path));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task AuthenticatedEntries_AreKeptPerCharacter()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[] { 1L }, expiresIn: TimeSpan.FromMinutes(5))
               .QueueJsonResponse(new[] { 2L }, expiresIn: TimeSpan.FromMinutes(5));

        var a = await client.GetAsync<List<long>>("/characters/1/wallet/", new EsiAuth(1, "t1"));
        var b = await client.GetAsync<List<long>>("/characters/1/wallet/", new EsiAuth(2, "t2"));
        var a2 = await client.GetAsync<List<long>>("/characters/1/wallet/", new EsiAuth(1, "t1"));

        Assert.Equal([1L], a);
        Assert.Equal([2L], b);
        Assert.Equal([1L], a2);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("/contracts/public/10000002?page=1", true)]
    [InlineData("/contracts/public/items/123", true)]
    [InlineData("/characters/1/contracts/", false)]
    [InlineData("/markets/10000002/orders/", false)]
    public void BulkRoutes_AreContractsOnly(string path, bool bulk)
        => Assert.Equal(bulk, EsiClient.IsBulkRoute(path));

    [Fact]
    public async Task ContractPages_UseTheBulkCache_NotTheSharedOne()
    {
        // Shared cache far too small for a contract page; the bulk cache has room.
        var (client, handler) = Create(mainBytes: 4 * 1024, bulkBytes: 1024 * 1024);
        var page = Enumerable.Range(0, 500).Select(i => new Thing(i, $"contract {i} with a long enough title")).ToList();
        handler.QueueJsonResponse(new[] { 30000142L }, expiresIn: TimeSpan.FromMinutes(5));
        handler.QueueJsonResponse(page, etag: "p1", expiresIn: TimeSpan.FromMinutes(5), pages: 1);

        await client.GetAsync<List<long>>("/characters/1/location/");
        var first = await client.GetPageAsync<List<Thing>>("/contracts/public/10000002?page=1");
        // Both served from their caches: no more responses are queued.
        var again = await client.GetPageAsync<List<Thing>>("/contracts/public/10000002?page=1");
        var small = await client.GetAsync<List<long>>("/characters/1/location/");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(first.Data, again.Data);
        Assert.Equal([30000142L], small);
    }

    [Fact]
    public async Task DiagnosticsStoreRouteTemplatesAndStatusWithoutPrivateIdentifiers()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            const string id = "900000001";
            const string hash = "demo-killmail-capability";
            using var logs = new FileLoggerProvider(Path.Combine(temp.FullName, "app.log"));
            using var logFactory = LoggerFactory.Create(b => b.AddProvider(logs));
            var handler = new MockHttpMessageHandler();
            handler.QueueResponse(HttpStatusCode.Forbidden, new { error = $"echo {id} {hash}" });
            handler.QueueResponse(HttpStatusCode.BadRequest, new { error = hash });
            using var client = new EsiClient(new HttpClient(handler), new() { CheckRouteHealth = false },
                logFactory.CreateLogger<EsiClient>());
            var first = await Assert.ThrowsAsync<EsiApiException>(() => client.GetAsync<object>($"/characters/{id}/killmails/recent/"));
            var second = await Assert.ThrowsAsync<EsiApiException>(() => client.GetAsync<object>($"/killmails/123456/{hash}/"));
            var saved = File.ReadAllText(Path.Combine(temp.FullName, "app.log"));
            Assert.Contains("403 for /characters/{}/killmails/recent", saved);
            Assert.Contains("400 for /killmails/{}/{}", saved);
            Assert.DoesNotContain("123456", saved);
            foreach (var message in new[] { saved, first.Message, second.Message })
            {
                Assert.DoesNotContain(id, message);
                Assert.DoesNotContain(hash, message);
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task ContractScan_CannotEvictSmallRoutes()
    {
        using var handler = new MockHttpMessageHandler();
        using var main = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 * 1024 });
        using var bulk = new MemoryCache(new MemoryCacheOptions { SizeLimit = 8 * 1024, TrackStatistics = true });
        using var client = new EsiClient(new HttpClient(handler), new() { CheckRouteHealth = false },
            NullLogger<EsiClient>.Instance, null, main, bulk);
        handler.QueueJsonResponse(new[] { 1L }, etag: "small", expiresIn: TimeSpan.FromMinutes(5));
        await client.GetAsync<List<long>>("/status/");

        var page = Enumerable.Range(0, 200).Select(i => new Thing(i, $"contract {i}")).ToList();
        const string firstPage = "/contracts/public/10000002?page=1";
        handler.QueueJsonResponse(page, etag: "first", expiresIn: TimeSpan.FromMinutes(5), pages: 2);
        await client.GetPageAsync<List<Thing>>(firstPage);
        Assert.Equal(1, bulk.Count);
        Assert.Equal(1, main.Count);
        var size = bulk.GetCurrentStatistics()!.CurrentEstimatedSize!.Value;
        Assert.InRange(size, 4 * 1024 + 1, 8 * 1024);

        handler.QueueJsonResponse(page, etag: "second", expiresIn: TimeSpan.FromMinutes(5), pages: 2);
        await client.GetPageAsync<List<Thing>>("/contracts/public/10000002?page=2");
        Assert.InRange(bulk.GetCurrentStatistics()!.CurrentEstimatedSize!.Value, 0, size);
        bulk.Compact(1);
        Assert.Equal(0, bulk.Count);

        var requests = handler.Requests.Count;
        var small = await client.GetAsync<List<long>>("/status/");
        Assert.Equal([1L], small);
        Assert.Equal(requests, handler.Requests.Count);
    }
}
