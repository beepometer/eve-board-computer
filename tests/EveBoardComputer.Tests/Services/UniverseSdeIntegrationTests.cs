using System.Diagnostics;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

/// <summary>Against CCP's real static data (skips without it): names must match the game exactly.</summary>
public sealed class UniverseSdeIntegrationTests
{
    private static UniverseService? Create()
    {
        var zip = TestData.SdeZip;
        if (!File.Exists(zip)) return null;
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(zip) }, NullLogger<SdeService>.Instance);
        var (client, _) = TestEsiClientFactory.Create();
        return new UniverseService(client, new SdeTables(sde), sde);
    }

    [SdeFact]
    public async Task JitaTradeHub_HasItsInGameName()
    {
        var svc = Create() ?? throw TestData.NoData();

        Assert.Equal("Jita IV - Moon 4 - Caldari Navy Assembly Plant", (await svc.GetStationAsync(60003760))!.Name);
        Assert.Equal("Amarr VIII (Oris) - Emperor Family Academy", (await svc.GetStationAsync(60008494))!.Name);
    }

    [SdeFact]
    public async Task LargeTables_AnswerQuickly()
    {
        var svc = Create() ?? throw TestData.NoData();

        var sw = Stopwatch.StartNew();
        var confessor = await svc.GetTypeAsync(34317);
        var jita = await svc.GetSystemAsync(30000142);
        sw.Stop();

        Assert.Equal("Confessor", confessor!.Name);
        Assert.Equal(7, jita!.Stargates!.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
    }
}
