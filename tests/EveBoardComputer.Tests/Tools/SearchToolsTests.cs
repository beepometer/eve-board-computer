using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using System.Text.Json;

namespace EveBoardComputer.Tests.Tools;

public class SearchToolsTests
{
    private readonly SearchService _svc;
    private readonly MockHttpMessageHandler _handler;

    public SearchToolsTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new SearchService(client);
    }

    [Fact]
    public async Task ResolveNamesToIds_SplitsCommaDelimitedNames()
    {
        _handler.QueueJsonResponse(new
        {
            systems = new[] { new { id = 30000142, name = "Jita" } },
            corporations = new[] { new { id = 42, name = "Jita Holdings" }, new { id = 44, name = "Other Corporation" } }
        });

        using var result = JsonDocument.Parse(await SearchTools.ResolveNamesToIds(_svc, " jita , Amarr, Tritanuim", CancellationToken.None));

        Assert.Equal("Jita", Assert.Single(result.RootElement.GetProperty("systems").EnumerateArray()).GetProperty("name").GetString());
        Assert.False(result.RootElement.TryGetProperty("corporations", out _));
        Assert.Equal(["Amarr", "Tritanuim"], result.RootElement.GetProperty("unresolved").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(HttpMethod.Post, _handler.LastRequest.Method);
    }

    [Fact]
    public async Task ResolveIdsToNames_SplitsCommaDelimitedIds()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { id = 30000142, name = "Jita", category = "solar_system" },
            new { id = 34, name = "Tritanium", category = "inventory_type" }
        });

        var result = await SearchTools.ResolveIdsToNames(_svc, "30000142,34", CancellationToken.None);

        Assert.Contains("Jita", result);
        Assert.Contains("Tritanium", result);
    }

    [Fact]
    public async Task ResolveIdsToNames_ReportsRejectedInputsAndResolvesValidIds()
    {
        _handler.QueueJsonResponse(new[] { new { id = 34, name = "Tritanium", category = "inventory_type" } });
        using var result = JsonDocument.Parse(await SearchTools.ResolveIdsToNames(_svc, "0,34,notanumber,34"));

        Assert.Equal("Tritanium", Assert.Single(result.RootElement.GetProperty("names").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(["0", "notanumber"], result.RootElement.GetProperty("rejected").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("[34]", Assert.Single(_handler.RequestBodies));
    }

    [Fact]
    public async Task ResolveIdsToNames_RejectsAnInvalidOnlyBatchWithoutARequest()
    {
        using var result = JsonDocument.Parse(await SearchTools.ResolveIdsToNames(_svc, "-1,nope"));

        Assert.Empty(result.RootElement.GetProperty("names").EnumerateArray());
        Assert.Equal(["-1", "nope"], result.RootElement.GetProperty("rejected").EnumerateArray().Select(v => v.GetString()));
        Assert.Empty(_handler.Requests);
    }
}
