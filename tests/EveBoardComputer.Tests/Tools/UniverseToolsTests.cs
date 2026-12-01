using System.Text.Json;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class UniverseToolsTests : IDisposable
{
    private readonly FakeSde _sde = new();
    private readonly UniverseService _svc;
    private readonly CharacterService _characters;
    private readonly MarketService _market;
    private readonly InfrastructureService _infrastructure;

    public UniverseToolsTests()
    {
        var (client, _) = TestEsiClientFactory.Create();
        _svc = new UniverseService(client, _sde.Tables, _sde.Service);
        _characters = new CharacterService(client);
        _market = new MarketService(client);
        _infrastructure = new InfrastructureService(client);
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
        var result = await UniverseTools.Map(_svc, UniverseTools.MapKind.Region);

        Assert.Contains("10000002", result);
        Assert.Contains("10000043", result);
    }

    [Fact]
    public async Task GetRegion_WhenFound_ReturnsJsonDetails()
    {
        var result = await UniverseTools.Map(_svc, UniverseTools.MapKind.Region, 10000002);

        Assert.Contains("The Forge", result);
    }

    [Fact]
    public async Task GetRegion_WhenNotFound_ReturnsNotFoundMessage()
    {
        var result = await UniverseTools.Map(_svc, UniverseTools.MapKind.Region, 999999);

        Assert.Contains("""{"status":"not_found","message":"Map object not found."}""", result);
    }

    [Fact]
    public async Task GetSolarSystem_ReturnsSystemInfo()
    {
        var result = await UniverseTools.Map(_svc, UniverseTools.MapKind.System, 30000142);

        Assert.Contains("Jita", result);
    }

    [Fact]
    public async Task GetType_ReturnsTypeInfo()
    {
        var result = await UniverseTools.ItemCatalog(_svc, _market, _infrastructure, UniverseTools.ItemKind.Type, 34);

        Assert.Contains("Tritanium", result);
    }

    [Fact]
    public async Task GetFactions_ReturnsFactionList()
    {
        var result = await CharacterTools.Entity(_characters, _svc, CharacterTools.EntityKind.Faction);

        Assert.Contains("Caldari", result);
        Assert.Contains("Amarr", result);
    }

    [Fact]
    public async Task Map_PagesChildrenAndResolvesTheStar()
    {
        using var system = JsonDocument.Parse(await UniverseTools.Map(_svc, UniverseTools.MapKind.System, 30000142));
        var root = system.RootElement;
        Assert.False(root.TryGetProperty("stations", out _));
        Assert.False(root.TryGetProperty("planets", out _));
        var starId = root.GetProperty("star_id").GetInt64();
        using var star = JsonDocument.Parse(await UniverseTools.Map(_svc, UniverseTools.MapKind.Star, starId));
        Assert.Equal(3500, star.RootElement.GetProperty("temperature").GetInt64());

        string? cursor = null;
        var children = new Dictionary<string, long>();
        do
        {
            using var result = JsonDocument.Parse(await UniverseTools.Map(
                _svc, UniverseTools.MapKind.System, 30000142, "children", limit: 1, cursor: cursor));
            var page = result.RootElement;
            var child = Assert.Single(page.GetProperty("data").EnumerateArray());
            var kind = child.GetProperty("kind").GetString()!;
            children.Add(kind, child.GetProperty("id").GetInt64());
            if (kind == "moon")
                Assert.Equal(40009077, child.GetProperty("planet_id").GetInt64());
            cursor = page.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);

        Assert.Equal(60003760, children["station"]);
        Assert.Equal(40009077, children["planet"]);
        Assert.Equal(40009081, children["moon"]);
        Assert.Equal(50001248, children["stargate"]);
    }

    [Fact]
    public async Task ItemCatalog_SeparatesHierarchyAndDogmaViews()
    {
        using var category = JsonDocument.Parse(await UniverseTools.ItemCatalog(
            _svc, _market, _infrastructure, UniverseTools.ItemKind.Category, 6, "children"));
        Assert.Equal(25, Assert.Single(category.RootElement.GetProperty("data").EnumerateArray()).GetInt64());

        using var group = JsonDocument.Parse(await UniverseTools.ItemCatalog(
            _svc, _market, _infrastructure, UniverseTools.ItemKind.Group, 25, "children"));
        Assert.Equal(587, Assert.Single(group.RootElement.GetProperty("data").EnumerateArray()).GetInt64());

        using var dogma = JsonDocument.Parse(await UniverseTools.ItemCatalog(
            _svc, _market, _infrastructure, UniverseTools.ItemKind.Type, 587, "dogma", limit: 1));
        var root = dogma.RootElement;
        Assert.Equal(9, root.GetProperty("data")[0].GetProperty("attribute_id").GetInt64());
        var cursor = root.GetProperty("next_cursor").GetString();
        using var next = JsonDocument.Parse(await UniverseTools.ItemCatalog(
            _svc, _market, _infrastructure, UniverseTools.ItemKind.Type, 587, "dogma", cursor: cursor));
        Assert.Equal(5779, next.RootElement.GetProperty("data")[0].GetProperty("effect_id").GetInt64());
        Assert.Contains("Invalid parameter", await UniverseTools.ItemCatalog(
            _svc, _market, _infrastructure, UniverseTools.ItemKind.Type, 587, "description", cursor: cursor));
        Assert.Contains("Invalid parameter", await UniverseTools.ItemCatalog(
            _svc, _market, _infrastructure, UniverseTools.ItemKind.Group, 25, "dogma"));
    }

    [Fact]
    public async Task Entity_ResolvesLoreAndAttributes()
    {
        using var result = JsonDocument.Parse(await CharacterTools.Entity(_characters, _svc, CharacterTools.EntityKind.Bloodline, 5));
        Assert.Equal(4, result.RootElement.GetProperty("race_id").GetInt64());
        Assert.Equal(7, result.RootElement.GetProperty("intelligence").GetInt32());
        using var lore = JsonDocument.Parse(await CharacterTools.Entity(_characters, _svc, CharacterTools.EntityKind.Race, 4, "description"));
        Assert.Equal("Holy", lore.RootElement.GetProperty("data").GetString());
    }
}
