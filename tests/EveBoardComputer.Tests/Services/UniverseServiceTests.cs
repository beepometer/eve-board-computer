using EveBoardComputer.Services;

namespace EveBoardComputer.Tests.Services;

/// <summary>Static universe data now comes from CCP's static data export, not ESI (routes removed at 2026-11-19).</summary>
public sealed class UniverseServiceTests : IDisposable
{
    private readonly FakeSde _sde = new();
    private readonly UniverseService _svc;
    private readonly MockHttpMessageHandler _handler;

    public UniverseServiceTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new UniverseService(client, _sde.Tables, _sde.Service);
    }

    public void Dispose() => _sde.Dispose();

    [Fact]
    public async Task Regions_ComeFromStaticData_NotEsi()
    {
        var ids = await _svc.GetRegionsAsync();
        var forge = await _svc.GetRegionAsync(10000002);

        Assert.Equal([10000002L, 10000043L], ids);
        Assert.Equal("The Forge", forge!.Name);
        Assert.Equal([20000020L], forge.Constellations);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task System_HasSecurityGatesPlanetsAndStations()
    {
        var jita = await _svc.GetSystemAsync(30000142);

        Assert.NotNull(jita);
        Assert.Equal("Jita", jita.Name);
        Assert.Equal(0.945913, jita.SecurityStatus, 6);
        Assert.Equal([50001248L], jita.Stargates);
        Assert.Equal([60003760L], jita.Stations);
        Assert.Equal([40009081L], jita.Planets![0].Moons);
    }

    [Fact]
    public async Task System_WithoutDetails_SkipsPlanetsAndStations()
    {
        var jita = await _svc.GetSystemAsync(30000142, details: false);

        Assert.Equal("Jita", jita!.Name);
        Assert.Null(jita.Planets);
        Assert.Null(jita.Stations);
    }

    [Fact]
    public async Task Station_GetsTheGameStyleName()
    {
        var station = await _svc.GetStationAsync(60003760);

        Assert.Equal("Jita IV - Moon 4 - Caldari Navy Assembly Plant", station!.Name);
        Assert.Equal(["Bounty Missions"], station.Services);
        Assert.Equal(1000035, station.Owner);
    }

    [Fact]
    public async Task Celestials_AreNamedLikeInGame()
    {
        Assert.Equal("Jita IV", (await _svc.GetPlanetAsync(40009077))!.Name);
        Assert.Equal("Jita IV - Moon 4", (await _svc.GetMoonAsync(40009081))!.Name);
        Assert.Equal("Stargate (Tama)", (await _svc.GetStargateAsync(50001248))!.Name);
        Assert.Equal("Jita - Star", (await _svc.GetStarAsync(40009076))!.Name);
    }

    [Fact]
    public async Task Type_IncludesDogma()
    {
        var rifter = await _svc.GetTypeAsync(587);

        Assert.Equal("Rifter", rifter!.Name);
        Assert.Equal(1067000.0, rifter.Mass);
        Assert.Equal(350.0, rifter.DogmaAttributes!.Single(a => a.AttributeId == 9).Value);
        Assert.Null(await _svc.GetTypeAsync(999999));
    }

    [Fact]
    public async Task FactionsRacesBloodlinesAncestries()
    {
        Assert.Equal(2, (await _svc.GetFactionsAsync())!.Count);
        Assert.Equal("Amarr", (await _svc.GetRacesAsync())!.Single().Name);
        Assert.Equal(10, (await _svc.GetBloodlinesAsync())!.Single().Willpower);
        Assert.Equal(5, (await _svc.GetAncestriesAsync())!.Single().BloodlineId);
    }

    [Fact]
    public async Task Categories_ListTheirGroups()
    {
        var ship = await _svc.GetCategoryAsync(6);

        Assert.Equal("Ship", ship!.Name);
        Assert.Equal([25L], ship.Groups);
        Assert.Equal([4L, 6L], await _svc.GetCategoriesAsync());
    }

    [Fact]
    public async Task LiveCounts_StillComeFromEsi()
    {
        _handler.QueueJsonResponse(new[] { new { system_id = 30000142, ship_kills = 3, npc_kills = 10, pod_kills = 1 } });

        var kills = await _svc.GetSystemKillsAsync();

        Assert.Single(kills!);
        Assert.Contains("/universe/system_kills", _handler.LastRequest.RequestUri!.ToString());
    }
}
