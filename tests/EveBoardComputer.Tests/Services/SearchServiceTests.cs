using System.Text.Json;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tests.Services;

public class SearchServiceTests
{
    private readonly SearchService _svc;
    private readonly MockHttpMessageHandler _handler;

    public SearchServiceTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new SearchService(client);
    }

    [Fact]
    public async Task ResolveNamesToIdsAsync_PostsNamesAndReturnsResult()
    {
        var idsResult = new
        {
            systems = new[] { new { id = 30000142, name = "Jita" } },
            inventory_types = new[] { new { id = 34, name = "Tritanium" } }
        };
        _handler.QueueJsonResponse(idsResult);

        var result = await _svc.ResolveNamesToIdsAsync(new List<string> { "Jita", "Tritanium" });

        Assert.NotNull(result);
        Assert.Equal(HttpMethod.Post, _handler.LastRequest.Method);
        Assert.Contains("/universe/ids/", _handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task LookupPublicNamesAsync_PostsDistinctIdsAndReturnsNames()
    {
        var names = new[]
        {
            new { id = 30000142, name = "Jita", category = "solar_system" },
            new { id = 34, name = "Tritanium", category = "inventory_type" }
        };
        _handler.QueueJsonResponse(names);

        var result = await _svc.LookupPublicNamesAsync([30000142, 34, 34], default);

        Assert.Null(result.Unavailable);
        Assert.Equal("Jita", result.Name(30000142));
        Assert.Equal("Tritanium", result.Name(34));
        Assert.Equal(HttpMethod.Post, _handler.LastRequest.Method);
        Assert.Equal("/universe/names/", _handler.LastRequest.RequestUri!.AbsolutePath);
        Assert.Equal(new long[] { 30000142, 34 }, JsonSerializer.Deserialize<long[]>(_handler.RequestBodies.Single()!));
    }

    [Fact]
    public async Task LookupPublicNamesAsync_SalvagesGoodIdsAfter404()
    {
        _handler.Queue404()
            .QueueJsonResponse(new[] { new { id = 30000142, name = "Jita" } })
            .Queue404();

        var result = await _svc.LookupPublicNamesAsync([30000142, 1], default);

        Assert.Equal("Jita", result.Name(30000142));
        Assert.Equal("Unknown (ID 1)", result.DisplayName(1));
        Assert.Contains("returned no name for ID(s) 1", Assert.Single(result.Unavailable!));
        Assert.Equal(new[] { "[30000142,1]", "[30000142]", "[1]" }, _handler.RequestBodies);
    }

    [Fact]
    public async Task LookupPublicNamesAsync_DoesNotSplitServerErrorsAndContinuesWithNextChunk()
    {
        _handler.Queue500().QueueJsonResponse(new[] { new { id = 30000142, name = "Jita" } });
        var ids = Enumerable.Range(1, 1000).Select(i => (long)i).Append(30000142);

        var result = await _svc.LookupPublicNamesAsync(ids, default);

        Assert.Equal("Jita", result.Name(30000142));
        Assert.Contains("500", Assert.Single(result.Unavailable!));
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Equal(1000, JsonSerializer.Deserialize<long[]>(_handler.RequestBodies[0]!)!.Length);
    }

    [Fact]
    public async Task LookupPublicNamesAsync_ReportsIdsOmittedFromASuccessfulResponse()
    {
        _handler.QueueJsonResponse(new[] { new { id = 30000142, name = "Jita" } });

        var result = await _svc.LookupPublicNamesAsync([30000142, 34], default);

        Assert.Equal("Jita", result.Name(30000142));
        Assert.Contains("returned no name for ID(s) 34", Assert.Single(result.Unavailable!));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task LookupPublicNamesAsync_BoundsRequestsWhenEveryBatchIsRejected()
    {
        for (var i = 0; i < 25; i++)
            _handler.Queue404();

        var result = await _svc.LookupPublicNamesAsync(Enumerable.Range(1, 64).Select(i => (long)i), default);

        Assert.Empty(result.Entries);
        Assert.Contains("retry limit was reached", Assert.Single(result.Unavailable!));
        Assert.Equal(25, _handler.Requests.Count);
    }
}
