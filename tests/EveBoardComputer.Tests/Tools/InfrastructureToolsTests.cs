using System.Text.Json;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class InfrastructureToolsTests : IDisposable
{
    private readonly FakeSde _sde = new(tamaSecurity: 0.0346);
    private readonly InfrastructureService _svc;
    private readonly MarketService _market;
    private readonly UniverseService _universe;
    private readonly SearchService _search;
    private readonly MockHttpMessageHandler _handler;

    public InfrastructureToolsTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new InfrastructureService(client);
        _market = new MarketService(client);
        _universe = new UniverseService(client, _sde.Tables, _sde.Service);
        _search = new SearchService(client);
    }

    [Fact]
    public async Task RoutePath_ReturnsNamedHopsWithSecurityBands()
    {
        _handler.QueueJsonResponse(new { route = new[] { 30000142L, 30002813L } });

        var result = await Path("30000142", "30002813", "secure", "30000144", limit: 1);

        var body = _handler.RequestBodies[0]!;
        Assert.Contains("\"preference\":\"Safer\"", body);
        Assert.Contains("\"avoid_systems\":[30000144]", body);
        using var doc = JsonDocument.Parse(result);
        var summary = doc.RootElement.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("jumps").GetInt32());
        Assert.Equal(1, summary.GetProperty("highsec_systems").GetInt32());
        Assert.Equal(1, summary.GetProperty("lowsec_systems").GetInt32());
        Assert.Equal("Jita", Assert.Single(doc.RootElement.GetProperty("data").EnumerateArray()).GetProperty("name").GetString());

        var cursor = doc.RootElement.GetProperty("next_cursor").GetString();
        _handler.QueueJsonResponse(new { route = new[] { 30000142L, 30002813L } });
        using var next = JsonDocument.Parse(await Path("30000142", "30002813", "secure", "30000144", cursor: cursor));
        var hop = Assert.Single(next.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal("Tama", hop.GetProperty("name").GetString());
        Assert.Equal(0.1, hop.GetProperty("security").GetDouble());
        Assert.False(next.RootElement.TryGetProperty("next_cursor", out _));
        Assert.Contains("cursor", await Path("30000142", "30002813", "secure", "30000145", cursor: cursor));
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task RoutePath_InvalidFlag_IsRejectedWithoutHttpCall()
    {
        var result = await Path("1", "2", "fastest&x=1");

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task RoutePath_WhenFails_ReturnsMessage()
    {
        _handler.Queue404();

        var (result, failed) = await ToolRunner.WithErrorTrackingAsync<string>(async () =>
            await Path("1", "2"));

        Assert.True(failed);
        Assert.StartsWith("Could not calculate route", result);
    }

    [Theory]
    [InlineData(1.0, "high")]
    [InlineData(0.45, "high")]
    [InlineData(0.44, "low")]
    [InlineData(0.04, "low")]
    [InlineData(0.0, "null")]
    [InlineData(-0.5, "null")]
    public void SecurityBand_UsesTrueSecurity(double security, string expected)
        => Assert.Equal(expected, StrategyTools.SecurityBand(security));

    private Task<string> Path(string origin, string destination, string flag = "shortest", string? avoid = null,
        int? limit = null, string? cursor = null)
        => StrategyTools.RouteDanger(null!, _svc, _universe, null!, null!, null!, null!, origin, destination,
            flag, view: StrategyTools.RouteView.Path, avoid: avoid, limit: limit, cursor: cursor);

    [Fact]
    public async Task GetSovereignty_FiltersBySystemAndNamesOwners()
    {
        _handler.QueueJsonResponse(new
        {
            solar_systems = new object[]
            {
                new { solar_system_id = 30000001, claim = new { faction = new { faction_id = 500007 } } },
                new { solar_system_id = 30000208, claim = new { alliance = new { alliance_id = 99003581, sovereignty_hub = new { id = 1034510825648, vulnerability_window = new { start = "2026-11-29T09:30:00Z", end = "2026-11-29T12:30:00Z" } } } } }
            }
        });
        _handler.QueueJsonResponse(new[] { new { id = 99003581, name = "Fraternity.", category = "alliance" } });

        var result = await InfrastructureTools.GetSovereignty(_svc, _search, "30000208", null, CancellationToken.None);

        Assert.Contains("Fraternity.", result);
        Assert.Contains("\"owner\":\"alliance\"", result);
        Assert.Contains("2026-11-29T09:30:00Z", result);
        Assert.DoesNotContain("500007", result);
    }

    [Fact]
    public async Task GetSovereignty_ByAlliance_ReturnsCount()
    {
        _handler.QueueJsonResponse(new
        {
            solar_systems = new object[]
            {
                new { solar_system_id = 30000001, claim = new { alliance = new { alliance_id = 99000001 } } },
                new { solar_system_id = 30000002, claim = new { alliance = new { alliance_id = 99000001 } } },
                new { solar_system_id = 30000003, claim = new { alliance = new { alliance_id = 99000002 } } }
            }
        });
        _handler.QueueJsonResponse(Array.Empty<object>());

        var result = await InfrastructureTools.GetSovereignty(_svc, _search, null, 99000001, CancellationToken.None);

        using var doc = JsonDocument.Parse(result);
        Assert.Equal(2, doc.RootElement.GetProperty("systems_held").GetInt32());
    }

    [Fact]
    public async Task GetSovereignty_ReusesResolvedNamesAndRetriesMisses()
    {
        _handler.QueueJsonResponse(new
        {
            solar_systems = new[]
            {
                new { solar_system_id = 30000001, claim = new { alliance = new { alliance_id = 99000001 } } }
            }
        }, expiresIn: TimeSpan.FromMinutes(5));
        _handler.QueueJsonResponse(new[] { new { id = 30000001, name = "Tanoo", category = "solar_system" } });
        _handler.QueueJsonResponse(new[] { new { id = 99000001, name = "Demo Alliance", category = "alliance" } });

        Task<string> Read() => InfrastructureTools.GetSovereignty(_svc, _search, "30000001");
        var first = await Read();
        var second = await Read();
        var third = await Read();

        Assert.Contains("\"system\":\"Tanoo\"", first);
        Assert.Contains("\"system\":\"Tanoo\"", second);
        Assert.Contains("\"alliance\":\"Demo Alliance\"", second);
        Assert.Equal(second, third);
        Assert.Equal(new[] { "/sovereignty/systems", "/universe/names/", "/universe/names/" },
            _handler.Requests.Select(r => r.RequestUri!.AbsolutePath));
        Assert.Equal("[30000001,99000001]", _handler.RequestBodies[1]);
        Assert.Equal("[99000001]", _handler.RequestBodies[2]);
    }

    [Fact]
    public async Task GetSovereignty_WithoutFilter_IsRejectedWithoutHttpCall()
    {
        var result = await InfrastructureTools.GetSovereignty(_svc, _search, null, null, CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task IndustrySites_IndicesFilterBySystem()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { solar_system_id = 30000142, cost_indices = new[] { new { activity = "manufacturing", cost_index = 0.05 } } },
            new { solar_system_id = 30000144, cost_indices = new[] { new { activity = "manufacturing", cost_index = 0.02 } } }
        });

        var result = await InfrastructureTools.IndustrySites(_svc, InfrastructureTools.IndustrySitesView.Indices, systemIds: "30000144");

        Assert.Contains("30000144", result);
        Assert.DoesNotContain("30000142", result);
    }

    [Fact]
    public async Task IndustrySites_FacilitiesContinueBeyondTheOldCap()
    {
        var facilities = Enumerable.Range(1, 310).Reverse().Select(id => new
        {
            facility_id = id, region_id = 10000002, solar_system_id = 30000142, owner_id = 1000035, type_id = 1531
        }).ToArray();
        var received = new List<int>();
        string? cursor = null;
        do
        {
            _handler.QueueJsonResponse(facilities);
            var payload = await InfrastructureTools.IndustrySites(_svc, InfrastructureTools.IndustrySitesView.Facilities,
                regionId: 10000002, limit: 100, cursor: cursor);
            Assert.True(ToolOutput.ByteCount(payload) <= ToolOutput.ByteBudget);
            using var result = JsonDocument.Parse(payload);
            var root = result.RootElement;
            Assert.Equal(facilities.Length, root.GetProperty("total").GetInt32());
            var ids = root.GetProperty("data").EnumerateArray().Select(f => f.GetProperty("facility_id").GetInt32()).ToArray();
            Assert.InRange(ids.Length, 1, 100);
            Assert.Equal(ids.Length, root.GetProperty("returned").GetInt32());
            received.AddRange(ids);
            Assert.InRange(received.Count, 1, facilities.Length);
            cursor = root.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);
        Assert.Equal(Enumerable.Range(1, facilities.Length), received);
    }

    [Fact]
    public async Task GetDogmaAttribute_ReturnsDetails()
    {
        _handler.QueueJsonResponse(new
        {
            attribute_id = 37,
            name = "maxVelocity",
            description = "Maximum velocity"
        });

        var result = await UniverseTools.ItemCatalog(_universe, _market, _svc, UniverseTools.ItemKind.DogmaAttribute, 37);

        Assert.Contains("maxVelocity", result);
        Assert.Contains("/dogma/attributes/37/", Assert.Single(_handler.Requests).RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task GetDogmaAttribute_WhenNotFound_ReturnsMessage()
    {
        _handler.Queue404();

        var result = await UniverseTools.ItemCatalog(_universe, _market, _svc, UniverseTools.ItemKind.DogmaAttribute, 999999);

        Assert.Contains("""{"status":"not_found","message":"Catalogue record not found."}""", result);
    }

    [Fact]
    public async Task LpCataloguePagesRawOffersWithoutPilotStaticDataOrPrices()
    {
        var offers = new[]
        {
            new { offer_id = 2, type_id = 34, quantity = 1000, lp_cost = 100, isk_cost = 50, ak_cost = 4,
                required_items = new[] { new { type_id = 35, quantity = 10 } } },
            new { offer_id = 1, type_id = 36, quantity = 2000, lp_cost = 200, isk_cost = 100, ak_cost = 7,
                required_items = new[] { new { type_id = 37, quantity = 15 } } }
        };
        _handler.QueueJsonResponse(offers).QueueJsonResponse(offers);

        Task<string> Read(string? cursor = null) => MarketAdvisorTools.LpStore(null!, null!, _svc, null!, "1000125",
            view: MarketAdvisorTools.LpView.Catalog, limit: 1, cursor: cursor);

        using var first = JsonDocument.Parse(await Read());
        Assert.Equal(1, first.RootElement.GetProperty("offers")[0].GetProperty("offer_id").GetInt64());
        Assert.Equal(2, first.RootElement.GetProperty("total").GetInt32());
        using var second = JsonDocument.Parse(await Read(first.RootElement.GetProperty("next_cursor").GetString()));
        var offer = Assert.Single(second.RootElement.GetProperty("offers").EnumerateArray());
        Assert.Equal(2, offer.GetProperty("offer_id").GetInt64());
        Assert.Equal(4, offer.GetProperty("ak_cost").GetInt64());
        Assert.Equal(35, offer.GetProperty("required_items")[0].GetProperty("type_id").GetInt64());
        Assert.False(second.RootElement.TryGetProperty("next_cursor", out _));
        Assert.All(_handler.Requests, request => Assert.EndsWith("/loyalty/stores/1000125/offers/",
            request.RequestUri!.AbsolutePath));
    }

    public void Dispose()
    {
        _search.Dispose();
        _sde.Dispose();
    }
}
