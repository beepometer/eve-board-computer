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
