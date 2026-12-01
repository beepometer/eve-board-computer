using System.Diagnostics;
using System.Net;
using System.Web;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Tools;

/// <summary>Fuzzwork aggregates: chunking, the short cache, errors, and the third-party pacing. No network: a mock handler answers.</summary>
public sealed class FuzzworkClientTests : IDisposable
{
    private readonly MockHttpMessageHandler _handler = new();
    private readonly Factory _factory;
    private readonly FuzzworkClient _client;
    private readonly FakeTimeProvider _time = new();
    private const long Station = 61_000_001;

    public FuzzworkClientTests()
    {
        _factory = new(_handler);
        _client = new(_factory, _time);
    }

    public void Dispose() => _handler.Dispose();

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public string? Name { get; private set; }
        public HttpClient CreateClient(string name)
        {
            Name = name;
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private static Dictionary<string, object> Answer(IEnumerable<long> types, Func<long, (string Buy, string Sell)>? price = null)
        => types.ToDictionary(t => t.ToString(), t =>
        {
            var (buy, sell) = price?.Invoke(t) ?? ("4.5", "5.25");
            return (object)new { buy = new { percentile = buy, volume = "1000" }, sell = new { percentile = sell, volume = "2000.5" } };
        });

    private static List<long> TypesIn(HttpRequestMessage request)
        => HttpUtility.ParseQueryString(request.RequestUri!.Query)["types"]!.Split(',').Select(long.Parse).ToList();

    [Fact]
    public async Task AskInChunksOf200_AndReadsStringNumbers()
    {
        var station = Station;
        var types = Enumerable.Range(1, 450).Select(i => (long)i).ToList();
        _handler.QueueJsonResponse(Answer(types.Take(200)));
        _handler.QueueJsonResponse(Answer(types.Skip(200).Take(200)));
        _handler.QueueJsonResponse(Answer(types.Skip(400)));

        var quotes = await _client.AggregatesAsync(station, types, CancellationToken.None);

        Assert.Equal(3, _handler.Requests.Count);
        Assert.All(_handler.Requests, r => Assert.True(TypesIn(r).Count <= FuzzworkClient.ChunkSize));
        Assert.Contains($"station={station}", _handler.Requests[0].RequestUri!.Query);
        Assert.Equal(450, quotes.Count);
        Assert.Equal(new FuzzworkQuote(4.5, 1000, 5.25, 2000.5), quotes[7]);
    }

    [Fact]
    public async Task RemembersAnswers_ForFiveMinutes()
    {
        var station = Station;
        _handler.QueueJsonResponse(Answer([34, 35]));
        await _client.AggregatesAsync(station, [34, 35], CancellationToken.None);

        // Cached types are not asked again; only the new one is
        _time.Advance(TimeSpan.FromMinutes(4));
        _handler.QueueJsonResponse(Answer([36]));
        var quotes = await _client.AggregatesAsync(station, [34, 35, 36], CancellationToken.None);
        Assert.Equal(3, quotes.Count);
        Assert.Equal([36L], TypesIn(_handler.LastRequest));

        // After the cache time everything is fresh again
        _time.Advance(TimeSpan.FromMinutes(2));
        _handler.QueueJsonResponse(Answer([34, 35, 36]));
        await _client.AggregatesAsync(station, [34, 35, 36], CancellationToken.None);
        Assert.Equal(3, _handler.Requests.Count);
        Assert.Equal(2, TypesIn(_handler.LastRequest).Count(t => t is 34 or 35));
    }

    [Fact]
    public async Task ServiceDown_IsAnUpstreamError()
    {
        _handler.QueueResponse(HttpStatusCode.ServiceUnavailable);
        var ex = await Assert.ThrowsAsync<UpstreamUnavailableException>(
            () => _client.AggregatesAsync(Station, [34], CancellationToken.None));
        Assert.Equal("Fuzzwork", ex.Service);
        Assert.Equal(503, ex.Status);
        Assert.Single(_handler.Requests);
        Assert.Equal("Fuzzwork's market prices are unavailable right now (503); try again in a few minutes.",
            ToolRunner.Describe(ex));
    }

    [Fact]
    public async Task FuzzworkThrottlePreservesRetryAfterAndStopsLaterChunks()
    {
        _handler.Queue429(TimeSpan.FromSeconds(45));
        var ex = await Assert.ThrowsAsync<UpstreamUnavailableException>(() =>
            _client.AggregatesAsync(Station, Enumerable.Range(1, 201).Select(id => (long)id), default));
        Assert.Equal(429, ex.Status);
        Assert.Equal(TimeSpan.FromSeconds(45), ex.RetryAfter);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task ContractPrices_UseTheThirdPartyClient_AndDropMissingSides()
    {
        _handler.QueueJsonResponse(Answer([34, 35], t => t == 34 ? ("4.5", "5.25") : ("0", "9")));

        var (sell, buy) = await ContractFinder.PricesAsync(_client, Station, [34, 35], CancellationToken.None);

        Assert.Equal(ThirdPartyHttp.Name, _factory.Name);
        Assert.Equal(5.25, sell[34]);
        Assert.Equal(9, sell[35]);
        Assert.Equal(4.5, buy[34]);
        Assert.False(buy.ContainsKey(35));
    }

    [Fact]
    public async Task Pacing_SpacesRequestsToTheSameHost()
    {
        var inner = new MockHttpMessageHandler();
        inner.QueueJsonResponse(new { }).QueueJsonResponse(new { }).QueueJsonResponse(new { });
        using var http = new HttpClient(new ThirdPartyPacing(inner));
        var gap = ThirdPartyHttp.GapFor("market.fuzzwork.co.uk");

        var sw = Stopwatch.StartNew();
        await http.GetStringAsync("https://market.fuzzwork.co.uk/aggregates/?station=1&types=1");
        await http.GetStringAsync("https://market.fuzzwork.co.uk/aggregates/?station=1&types=2");
        await http.GetStringAsync("https://market.fuzzwork.co.uk/aggregates/?station=1&types=3");

        Assert.True(sw.Elapsed >= 2 * gap - TimeSpan.FromMilliseconds(20), $"{sw.ElapsedMilliseconds} ms");
        Assert.Equal(3, inner.Requests.Count);
    }
}
