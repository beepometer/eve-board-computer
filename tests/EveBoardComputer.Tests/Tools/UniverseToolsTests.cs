using System.Text.Json;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class UniverseToolsTests : IDisposable
{
    private readonly FakeSde _sde = new();
    private readonly UniverseService _svc;

    public UniverseToolsTests()
    {
        var (client, _) = TestEsiClientFactory.Create();
        _svc = new UniverseService(client, _sde.Tables, _sde.Service);
    }

    public void Dispose() => _sde.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActivityDistinguishesUnknownSystemsFromZeroAndMissingFeeds(bool available)
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        var universe = new UniverseService(esi, _sde.Tables, _sde.Service);
        var search = new SearchService(esi);
        for (var i = 0; i < 3; i++)
            if (available) handler.QueueJsonResponse(Array.Empty<object>());
            else handler.Queue404();

        using var jumps = JsonDocument.Parse(await UniverseTools.GetSystemJumps(universe, search, "30000142,1"));
        using var kills = JsonDocument.Parse(await UniverseTools.GetSystemKills(universe, search, "30000142,1"));
        foreach (var (root, field) in new[] { (jumps.RootElement, "ship_jumps"), (kills.RootElement, "ship_kills") })
        {
            Assert.Equal(available ? "available" : "unavailable", root.GetProperty("feed").GetString());
            var rows = root.GetProperty("systems");
            Assert.Equal(available, rows[0].TryGetProperty(field, out var metric));
            if (available) Assert.Equal(0, metric.GetInt64());
            Assert.Equal("unknown_system", rows[1].GetProperty("status").GetString());
            Assert.False(rows[1].TryGetProperty(field, out _));
        }

        using var danger = JsonDocument.Parse(await NavTools.Danger(_sde.Service, universe,
            new DangerBaselineStore(new DataPathOptions(_sde.Folder)), "Jita"));
        var row = danger.RootElement.GetProperty("systems")[0];
        Assert.Equal(available, row.TryGetProperty("verdict", out _));
        Assert.Equal(available, row.TryGetProperty("ship_kills_last_hour", out _));
    }

    [Fact]
    public async Task GetRegions_ReturnsJsonWithRegionIds()
    {
        var result = await UniverseTools.GetRegions(_svc, CancellationToken.None);

        Assert.Contains("10000002", result);
        Assert.Contains("10000043", result);
    }

    [Fact]
    public async Task GetRegion_WhenFound_ReturnsJsonDetails()
    {
        var result = await UniverseTools.GetRegion(_svc, 10000002, CancellationToken.None);

        Assert.Contains("The Forge", result);
    }

    [Fact]
    public async Task GetRegion_WhenNotFound_ReturnsNotFoundMessage()
    {
        var result = await UniverseTools.GetRegion(_svc, 999999, CancellationToken.None);

        Assert.Contains("""{"status":"not_found","message":"Region not found."}""", result);
    }

    [Fact]
    public async Task GetSolarSystem_ReturnsSystemInfo()
    {
        var result = await UniverseTools.GetSolarSystem(_svc, 30000142, CancellationToken.None);

        Assert.Contains("Jita", result);
    }

    [Fact]
    public async Task GetType_ReturnsTypeInfo()
    {
        var result = await UniverseTools.GetType(_svc, 34, CancellationToken.None);

        Assert.Contains("Tritanium", result);
    }

    [Fact]
    public async Task GetFactions_ReturnsFactionList()
    {
        var result = await UniverseTools.GetFactions(_svc, CancellationToken.None);

        Assert.Contains("Caldari", result);
        Assert.Contains("Amarr", result);
    }
}
