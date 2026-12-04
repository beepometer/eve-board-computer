using EveBoardComputer.Auth;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class DestinationResolverTests
{
    private const long PilotId = 90000001, Amarr = 30002187, Academy = 60008494, RetailCenter = 60002569;
    private const string AcademyName = "Amarr VIII (Oris) - Emperor Family Academy";

    [SdeFact]
    public async Task ResolvesStationIdFromStaticDataWithoutEsi()
    {
        var (result, esi) = await ResolveAsync(Academy.ToString());

        Assert.Equal(new RouteService.Destination(Academy, Amarr, AcademyName), result);
        Assert.Empty(esi.Requests);
    }

    [Theory]
    [InlineData(Academy, "station", AcademyName)]
    [InlineData(Amarr, "solar_system", "Amarr")]
    public async Task UsesPublicNamesWhenStaticNamesAreUnavailable(long id, string category, string name)
    {
        var (client, esi) = TestEsiClientFactory.Create();
        var map = category == "station" ? new SdeLite { StationSystem = { [Academy] = Amarr } } : null;
        esi.QueueJsonResponse(new[] { new { id, category, name } });

        var result = await RouteService.ResolveAsync(id.ToString(), map, new SearchService(client), requireSystem: true, default);

        Assert.Equal(new RouteService.Destination(id, Amarr, name), result);
        Assert.Equal("/universe/names/", Assert.Single(esi.Requests).RequestUri!.AbsolutePath);
    }

    [SdeTheory]
    [InlineData(AcademyName, "Amarr VIII", Academy)]
    [InlineData("Amarr VIII (Oris) - Emperor Family", "Amarr VIII", Academy)]
    [InlineData("Amarr VIII (Oris) - Moon 4", "Amarr VIII", RetailCenter)]
    [InlineData("Emperor Family Acad", "Emperor Family Acad", Academy)]
    public async Task ResolvesFullAndPartialStationNames(string input, string searchText, long expectedId)
    {
        var (result, esi) = await ResolveAsync(input);
        Assert.Equal(expectedId, result.Id);
        Assert.Equal(Amarr, result.SystemId);
        Assert.Equal(expectedId == Academy ? AcademyName : "Amarr VIII (Oris) - Moon 4 - Expert Distribution Retail Center", result.Name);
        Assert.Equal(HttpMethod.Get, esi.LastRequest.Method);
        Assert.Contains("categories=solar_system,station", esi.LastRequest.RequestUri!.Query);
        Assert.Contains($"search={Uri.EscapeDataString(searchText)}&strict=false", esi.LastRequest.RequestUri.Query);
    }

    [SdeFact]
    public async Task AmbiguousPartialOffersOnlyTheMatchingStations()
    {
        var error = await Assert.ThrowsAsync<ToolUserException>(() => ResolveAsync("Amarr VIII"));

        Assert.StartsWith("Did you mean", error.Message);
        Assert.Contains($"{AcademyName} ({Academy})", error.Message);
        Assert.Contains($"Expert Distribution Retail Center ({RetailCenter})", error.Message);
        Assert.DoesNotContain("Karan", error.Message);
    }

    private static async Task<(RouteService.Destination Destination, MockHttpMessageHandler Esi)> ResolveAsync(string input)
    {
        using var data = new FakeSde();
        using var http = new HttpClient();
        var sdeService = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var sde = await sdeService.GetAsync();
        var (client, esi) = TestEsiClientFactory.Create();
        var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(data.Folder, "tokens.bin") };
        var store = new TokenStore(options, null);
        var pilot = new StoredCharacter(PilotId, "Demo Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow);
        store.Upsert(pilot);
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(PilotId, "pilot-token", TimeSpan.FromMinutes(20));
        var search = new SearchService(client);
        var me = new CharacterDataService(client, sso, new UniverseService(client, new SdeTables(sdeService), sdeService),
            search, new MarketService(client));
        esi.QueueJsonResponse(new { })
            .QueueJsonResponse(new { station = new[] { 60007708L, RetailCenter, Academy } });

        return (await RouteService.ResolveAsync(input, sde, search, requireSystem: false, CancellationToken.None, me, pilot), esi);
    }
}
