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

        using var result = JsonDocument.Parse(await SearchTools.Resolve(_svc, SearchTools.ResolveDirection.Names, " jita , Amarr, Tritanuim"));

        Assert.Equal("Jita", Assert.Single(result.RootElement.GetProperty("data").GetProperty("systems").EnumerateArray()).GetProperty("name").GetString());
        Assert.False(result.RootElement.GetProperty("data").TryGetProperty("corporations", out _));
        Assert.Equal(["Amarr", "Tritanuim"], result.RootElement.GetProperty("data").GetProperty("unresolved").EnumerateArray().Select(v => v.GetString()));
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

        var result = await SearchTools.Resolve(_svc, SearchTools.ResolveDirection.Ids, "30000142,34");

        Assert.Contains("Jita", result);
        Assert.Contains("Tritanium", result);
    }

    [Fact]
    public async Task ResolveIdsToNames_ReportsRejectedInputsAndResolvesValidIds()
    {
        _handler.QueueJsonResponse(new[] { new { id = 34, name = "Tritanium", category = "inventory_type" } });
        using var result = JsonDocument.Parse(await SearchTools.Resolve(_svc, SearchTools.ResolveDirection.Ids, "0,34,notanumber,34"));

        Assert.Equal("Tritanium", Assert.Single(result.RootElement.GetProperty("data").GetProperty("names").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(["0", "notanumber"], result.RootElement.GetProperty("data").GetProperty("rejected").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("[34]", Assert.Single(_handler.RequestBodies));
    }

    [Fact]
    public async Task ResolveIdsToNames_RejectsAnInvalidOnlyBatchWithoutARequest()
    {
        using var result = JsonDocument.Parse(await SearchTools.Resolve(_svc, SearchTools.ResolveDirection.Ids, "-1,nope"));

        Assert.False(result.RootElement.GetProperty("data").TryGetProperty("names", out _));
        Assert.Equal(["-1", "nope"], result.RootElement.GetProperty("data").GetProperty("rejected").EnumerateArray().Select(v => v.GetString()));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Resolve_PagesRejectedValuesIncludingOneOversizedToken()
    {
        var token = new string('界', 2000);
        var input = token + ",nope";
        var reconstructed = new System.Text.StringBuilder();
        string? cursor = null;
        do
        {
            var json = await SearchTools.Resolve(_svc, SearchTools.ResolveDirection.Ids, input, limit: 1, cursor: cursor);
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(json), 1, 8192);
            using var response = JsonDocument.Parse(json);
            var page = response.RootElement;
            Assert.True(page.GetProperty("untrusted").GetBoolean());
            Assert.Equal(2, page.GetProperty("summary").GetProperty("rejected_count").GetInt32());
            if (page.TryGetProperty("fragment", out var fragment))
                reconstructed.Append(fragment.GetString());
            else
                Assert.Equal("nope", page.GetProperty("data").GetProperty("rejected")[0].GetString());
            cursor = page.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);

        using var first = JsonDocument.Parse(reconstructed.ToString());
        Assert.Equal(token, first.RootElement.GetProperty("rejected")[0].GetString());
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Resolve_ReportsMissingIdsAndRejectsTooManyNames()
    {
        var tooMany = string.Join(',', Enumerable.Range(1, 501).Select(i => $"Name {i}"));
        Assert.Contains("at most 500", await SearchTools.Resolve(_svc, SearchTools.ResolveDirection.Names, tooMany));
        Assert.Empty(_handler.Requests);

        _handler.Queue500();
        using var result = JsonDocument.Parse(await SearchTools.Resolve(_svc, SearchTools.ResolveDirection.Ids, "34"));
        var data = result.RootElement.GetProperty("data");
        Assert.Equal(34, data.GetProperty("unresolved_ids")[0].GetInt64());
        Assert.Contains("500", data.GetProperty("unavailable")[0].GetString());
    }
}
