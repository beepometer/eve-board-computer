using System.Net;
using EveBoardComputer.Auth;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class ContractFinderTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task StructureLookups_IsolatePilotsAndRetryFailures()
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(_folder.FullName, "tokens.bin") };
        using var http = new HttpClient();
        var store = new TokenStore(options);
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        var alice = new StoredCharacter(1, "Alice", "refresh-alice", [], DateTimeOffset.UtcNow);
        var bob = new StoredCharacter(2, "Bob", "refresh-bob", [], DateTimeOffset.UtcNow);
        store.Upsert(alice);
        store.Upsert(bob);
        sso.SeedAccessToken(alice.CharacterId, "alice", TimeSpan.FromMinutes(20));
        sso.SeedAccessToken(bob.CharacterId, "bob", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, sso, new UniverseService(esi), new SearchService(esi), new MarketService(esi));
        const long id = 1000000000001;
        var structure = new { solar_system_id = 30000142L, name = "Restricted" };

        handler.QueueJsonResponse(structure, expiresIn: TimeSpan.FromMinutes(20))
            .QueueResponse(HttpStatusCode.Forbidden).Queue500().QueueJsonResponse(structure);
        Assert.Equal("Restricted", (await ContractFinder.StructureAsync(me, alice, id, default))?.Name);
        Assert.Null(await ContractFinder.StructureAsync(me, bob, id, default));
        Assert.Null(await ContractFinder.StructureAsync(me, bob, id, default));
        Assert.Equal("Restricted", (await ContractFinder.StructureAsync(me, bob, id, default))?.Name);
        Assert.Equal(new[] { "alice", "bob", "bob", "bob" }, handler.Requests.Select(r => r.Headers.Authorization!.Parameter));
    }
}
