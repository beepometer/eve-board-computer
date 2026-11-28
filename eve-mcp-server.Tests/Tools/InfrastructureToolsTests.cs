using System.Text.Json;
using eve_mcp_server.Services;
using eve_mcp_server.Tools;

namespace eve_mcp_server.Tests.Tools;

public class InfrastructureToolsTests
{
    private readonly InfrastructureService _svc;
    private readonly UniverseService _universe;
    private readonly MockHttpMessageHandler _handler;

    public InfrastructureToolsTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new InfrastructureService(client);
        _universe = new UniverseService(client);
    }

    [Fact]
    public async Task GetRoute_ReturnsNamedHopsWithSecurityBands()
    {
        _handler.QueueJsonResponse(new[] { 30000142L, 30002813L });
        _handler.QueueJsonResponse(new { system_id = 30000142, name = "Jita", security_status = 0.9459 });
        _handler.QueueJsonResponse(new { system_id = 30002813, name = "Tama", security_status = 0.3 });

        var result = await InfrastructureTools.GetRoute(_svc, _universe, 30000142, 30002813, "secure", "30000144", CancellationToken.None);

        var uri = _handler.Requests[0].RequestUri!.ToString();
        Assert.Contains("flag=secure", uri);
        Assert.Contains("avoid=30000144", uri);
        using var doc = JsonDocument.Parse(result);
        Assert.Equal(1, doc.RootElement.GetProperty("jumps").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("highsec").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("lowsec").GetInt32());
        Assert.Equal("Tama", doc.RootElement.GetProperty("route")[1].GetProperty("name").GetString());
    }

    [Fact]
    public async Task GetRoute_InvalidFlag_IsRejectedWithoutHttpCall()
    {
        var result = await InfrastructureTools.GetRoute(_svc, _universe, 1, 2, "fastest&x=1", null, CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task GetRoute_WhenFails_ReturnsMessage()
    {
        _handler.Queue404();

        var result = await InfrastructureTools.GetRoute(_svc, _universe, 1, 2, "shortest", null, CancellationToken.None);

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
        => Assert.Equal(expected, InfrastructureTools.SecurityBand(security));

    [Fact]
    public async Task GetSovereigntyMap_FiltersBySystem()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { system_id = 30000001, alliance_id = 99000001 },
            new { system_id = 30000002, alliance_id = 99000002 }
        });

        var result = await InfrastructureTools.GetSovereigntyMap(_svc, "30000001", null, CancellationToken.None);

        Assert.Contains("30000001", result);
        Assert.DoesNotContain("30000002", result);
    }

    [Fact]
    public async Task GetSovereigntyMap_ByAlliance_ReturnsCount()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { system_id = 30000001, alliance_id = 99000001 },
            new { system_id = 30000002, alliance_id = 99000001 },
            new { system_id = 30000003, alliance_id = 99000002 }
        });

        var result = await InfrastructureTools.GetSovereigntyMap(_svc, null, 99000001, CancellationToken.None);

        using var doc = JsonDocument.Parse(result);
        Assert.Equal(2, doc.RootElement.GetProperty("systems_held").GetInt32());
    }

    [Fact]
    public async Task GetSovereigntyMap_WithoutFilter_IsRejectedWithoutHttpCall()
    {
        var result = await InfrastructureTools.GetSovereigntyMap(_svc, null, null, CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task GetIndustrySystems_FiltersBySystem()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { solar_system_id = 30000142, cost_indices = new[] { new { activity = "manufacturing", cost_index = 0.05 } } },
            new { solar_system_id = 30000144, cost_indices = new[] { new { activity = "manufacturing", cost_index = 0.02 } } }
        });

        var result = await InfrastructureTools.GetIndustrySystems(_svc, "30000144", CancellationToken.None);

        Assert.Contains("30000144", result);
        Assert.DoesNotContain("30000142", result);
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

        var result = await InfrastructureTools.GetDogmaAttribute(_svc, 37, CancellationToken.None);

        Assert.Contains("maxVelocity", result);
    }

    [Fact]
    public async Task GetDogmaAttribute_WhenNotFound_ReturnsMessage()
    {
        _handler.Queue404();

        var result = await InfrastructureTools.GetDogmaAttribute(_svc, 999999, CancellationToken.None);

        Assert.Equal("Dogma attribute not found.", result);
    }

    [Fact]
    public async Task GetLoyaltyStoreOffers_ReturnsOffers()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { offer_id = 1, type_id = 34, quantity = 1000, lp_cost = 100 }
        });

        var result = await InfrastructureTools.GetLoyaltyStoreOffers(_svc, 1000125, CancellationToken.None);

        Assert.Contains("34", result);
    }
}
