using System.Net;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Tools;

public sealed class MeOverviewTests : IDisposable
{
    private const long PilotId = 90000001;
    private const long CorporationId = 98678692;
    private const long SystemId = 30000142;
    private const long StationId = 60003760;
    private const long StructureId = 1_000_000_000_001;
    private const string StationName = "Jita IV - Moon 4 - Caldari Navy Assembly Plant";

    private readonly FakeSde _sde = new();
    private readonly MockHttpMessageHandler _esi;
    private readonly CharacterService _characters;
    private readonly TradingOrderService _trading;
    private readonly CharacterDataService _me;
    private readonly StoredCharacter _pilot = new(PilotId, "Demo Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow);

    public MeOverviewTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _esi = handler;
        _characters = new CharacterService(client);
        var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(_sde.Folder, "tokens.bin") };
        var store = new TokenStore(options, null);
        store.Upsert(_pilot);
        var sso = new EveSsoService(options, store, new HttpClient(), NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(PilotId, "pilot-token", TimeSpan.FromMinutes(20));
        _me = new CharacterDataService(client, sso, new UniverseService(client, _sde.Tables, _sde.Service),
            new SearchService(client), new MarketService(client));
        _trading = new TradingOrderService(_me, sso, new HistoryStore(new() { DataPath = _sde.Folder }));
    }

    [Theory]
    [InlineData("repair", false, 2, null)]
    [InlineData(" ENGINEERING ", false, 2, null)]
    [InlineData("Planet", false, 0, "No trained or queued skills match \"Planet\".")]
    [InlineData("repair", true, 2, null)]
    [InlineData("Planet", true, 0, "No queued skills match \"Planet\".")]
    public async Task Skills_FiltersBothListsAndReportsNoMatch(string filter, bool onlyQueue, int queueCount, string? note)
    {
        var sde = await _sde.Service.GetAsync();
        sde.Groups[269] = new("Engineering", 16);
        sde.Types[112] = new("Drones", 273, true, 1);
        if (!onlyQueue)
            _esi.QueueJsonResponse(new { skills = new[] { new { skill_id = 3393 }, new { skill_id = 112 } } });
        _esi.QueueJsonResponse(new[]
        {
            new { skill_id = 3393, queue_position = 2, finished_level = 5, finish_date = (DateTime?)null },
            new { skill_id = 112, queue_position = 0, finished_level = 2, finish_date = (DateTime?)DateTime.UtcNow.AddDays(1) },
            new { skill_id = 3393, queue_position = 3, finished_level = 3, finish_date = (DateTime?)DateTime.UtcNow.AddDays(-1) },
            new { skill_id = 3393, queue_position = 1, finished_level = 4, finish_date = (DateTime?)null }
        }).QueueJsonResponse(new { charisma = 19 });

        using var response = JsonDocument.Parse(await MeTools.Skills(_me, filter: filter, onlyQueue: onlyQueue));
        var root = response.RootElement;
        var queue = root.GetProperty("queue");
        Assert.Equal(queueCount, queue.GetArrayLength());
        Assert.False(root.GetProperty("queue_paused").GetBoolean());
        if (queueCount > 0)
            Assert.Equal(new[] { "Repair Systems IV", "Repair Systems V" }, queue.EnumerateArray().Select(q => q.GetProperty("skill").GetString()));
        Assert.Equal(note is not null, root.TryGetProperty("note", out var actualNote));
        if (note is not null)
            Assert.Equal(note, actualNote.GetString());
        Assert.Equal(!onlyQueue, root.TryGetProperty("skills", out var skills));
        if (!onlyQueue)
        {
            Assert.Equal(queueCount > 0 ? 1 : 0, skills.GetArrayLength());
            if (queueCount > 0)
                Assert.Equal("Repair Systems", skills[0].GetProperty("name").GetString());
        }
        Assert.Equal(onlyQueue ? 2 : 3, _esi.Requests.Count);
    }

    [Fact]
    public async Task Skills_OmitsCompletedQueueEntriesAndInterpolatesRemainingSp()
    {
        var now = DateTime.UtcNow;
        _esi.QueueJsonResponse(new[]
        {
            new
            {
                skill_id = 3393, queue_position = 0, finished_level = 1,
                start_date = now.AddDays(-2), finish_date = now.AddDays(-1),
                level_start_sp = 0, training_start_sp = 0, level_end_sp = 250
            },
            new
            {
                skill_id = 3393, queue_position = 1, finished_level = 2,
                start_date = now.AddDays(-1), finish_date = now.AddDays(1),
                level_start_sp = 250, training_start_sp = 1000, level_end_sp = 3000
            }
        }).QueueJsonResponse(new { charisma = 19 });

        using var json = JsonDocument.Parse(await MeTools.Skills(_me, onlyQueue: true));
        var training = Assert.Single(json.RootElement.GetProperty("queue").EnumerateArray());
        Assert.Equal("Repair Systems II", training.GetProperty("skill").GetString());
        Assert.InRange(training.GetProperty("sp_to_go").GetInt64(), 999, 1001);
    }

    [Fact]
    public async Task Overview_ResolvesStaticNamesAndRecoversCorporationFromRejectedPublicBatch()
    {
        var map = await _sde.Service.GetAsync();
        map.Systems[SystemId] = map.Systems[SystemId] with { Security = 0.0346 };
        _esi.QueueJsonResponse(new { solar_system_id = SystemId, station_id = StationId })
            .QueueJsonResponse(new { ship_type_id = 587, ship_name = "Test Rifter" })
            .QueueJsonResponse(1000)
            .QueueJsonResponse(new { total_sp = 100_000 })
            .QueueJsonResponse(new[]
            {
                new { skill_id = 2, queue_position = 2, finished_level = 1, finish_date = DateTime.UtcNow.AddDays(2) },
                new { skill_id = 3393, queue_position = 1, finished_level = 5, finish_date = DateTime.UtcNow.AddDays(1) },
                new { skill_id = 3393, queue_position = 0, finished_level = 4, finish_date = DateTime.UtcNow.AddDays(-1) }
            })
            .QueueJsonResponse(new[] { 13283 })
            .QueueJsonResponse(new { corporation_id = CorporationId, alliance_id = 1 })
            .QueueJsonResponse(new { online = true })
            .QueueJsonResponse(new { home_location = new { location_id = StationId, location_type = "station" } })
            .Queue404()
            .QueueJsonResponse(new[] { new { id = CorporationId, name = "Test Corporation" } })
            .Queue404();

        using var json = JsonDocument.Parse(await AdvisorTools.Briefing(_me, new GameplayService(_me.Client), _sde.Service, _trading, _characters,
            view: AdvisorTools.BriefingView.Overview));
        var overview = json.RootElement;
        Assert.Equal("Test Corporation", overview.GetProperty("corporation").GetString());
        Assert.Equal("Jita", overview.GetProperty("location").GetProperty("system").GetString());
        Assert.Equal(0.1, overview.GetProperty("location").GetProperty("security").GetDouble());
        Assert.Equal(StationName, overview.GetProperty("location").GetProperty("docked_at").GetString());
        Assert.Equal("Rifter", overview.GetProperty("ship").GetProperty("type").GetString());
        Assert.Equal("Repair Systems V", overview.GetProperty("skill_queue").GetProperty("training_now").GetString());
        Assert.Equal(2, overview.GetProperty("skill_queue").GetProperty("length").GetInt32());
        Assert.Equal("Limited Ocular Filter", overview.GetProperty("implants")[0].GetString());
        Assert.Equal(StationName, overview.GetProperty("clones").GetProperty("home").GetString());
        Assert.Equal("Unknown (ID 1)", overview.GetProperty("alliance").GetString());
        Assert.Contains("returned no name for ID(s) 1", overview.GetProperty("unavailable")[0].GetString());
        Assert.Equal(new[] { $"[{CorporationId},1]", $"[{CorporationId}]", "[1]" }, _esi.RequestBodies.OfType<string>());
        Assert.All(_esi.Requests.Where(r => r.Method == HttpMethod.Post), r => Assert.Null(r.Headers.Authorization));
    }

    [Theory]
    [InlineData(CorporationId, "Academy Eternal War", "[98678692]")]
    [InlineData(1000035L, "Caldari Navy", null)]
    public async Task Overview_PostsOnlyUnresolvedIdsWithContentLength(long corporationId, string corporationName, string? expectedBody)
    {
        _esi.QueueJsonResponse(new { solar_system_id = SystemId, station_id = StationId })
            .QueueJsonResponse(new { ship_type_id = 587, ship_name = "Test Rifter" })
            .QueueJsonResponse(1000)
            .QueueJsonResponse(new { total_sp = 100_000 })
            .QueueJsonResponse(new[] { new { skill_id = 3393, queue_position = 0, finished_level = 5 } })
            .QueueJsonResponse(new[] { 13283 })
            .QueueJsonResponse(new { corporation_id = corporationId })
            .QueueJsonResponse(new { online = true })
            .QueueJsonResponse(new { home_location = new { location_id = StationId, location_type = "station" } });
        if (expectedBody is not null)
            _esi.QueueJsonResponse(new[] { new { id = corporationId, name = corporationName, category = "corporation" } });

        using var json = JsonDocument.Parse(await AdvisorTools.Briefing(_me, new GameplayService(_me.Client), _sde.Service, _trading, _characters,
            view: AdvisorTools.BriefingView.Overview));
        Assert.Equal(corporationName, json.RootElement.GetProperty("corporation").GetString());
        Assert.True(json.RootElement.GetProperty("skill_queue").GetProperty("paused").GetBoolean());
        Assert.Equal("Repair Systems V", json.RootElement.GetProperty("skill_queue").GetProperty("next_in_queue").GetString());
        Assert.DoesNotContain(_esi.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/orders")
            || r.RequestUri.AbsolutePath.Contains("/journal"));
        Assert.False(json.RootElement.TryGetProperty("unavailable", out _));
        var posts = _esi.Requests.Where(r => r.Method == HttpMethod.Post);
        if (expectedBody is null)
        {
            Assert.Empty(posts);
            return;
        }

        Assert.Equal("/universe/names/", Assert.Single(posts).RequestUri!.AbsolutePath);
        Assert.Equal(expectedBody, _esi.RequestBodies[^1]);
        Assert.Equal((long)expectedBody.Length, _esi.RequestContentLengths[^1]);
    }

    [Fact]
    public async Task LookupNamesAsync_UsesCharacterAuthorizationForStructureOnly()
    {
        _esi.QueueJsonResponse(new { name = "Test Citadel" });

        var lookup = await _me.LookupNamesAsync(_pilot, [SystemId, StructureId], default);

        Assert.Equal("Jita", lookup.Name(SystemId));
        Assert.Equal("Test Citadel", lookup.Name(StructureId));
        Assert.Null(lookup.Unavailable);
        var request = Assert.Single(_esi.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"/universe/structures/{StructureId}/", request.RequestUri!.AbsolutePath);
        Assert.Equal("Bearer pilot-token", request.Headers.Authorization?.ToString());
    }

    [Fact]
    public async Task LookupNamesAsync_UsesEsiWhenTheSdeIsMissing()
    {
        File.Delete(_sde.Service.ZipPath);
        _esi.QueueJsonResponse(new[] { new { id = SystemId, name = "Jita" } });

        var lookup = await _me.LookupNamesAsync(_pilot, [SystemId], default);

        Assert.Equal("Jita", lookup.Name(SystemId));
        Assert.Null(lookup.Unavailable);
        Assert.Equal(HttpMethod.Post, Assert.Single(_esi.Requests).Method);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    [InlineData(HttpStatusCode.InternalServerError, "500")]
    [InlineData(HttpStatusCode.NotFound, "returned no name")]
    public async Task LookupNamesAsync_ReportsStructureFailuresAndKeepsStaticNames(HttpStatusCode status, string expected)
    {
        _esi.QueueResponse(status);

        var lookup = await _me.LookupNamesAsync(_pilot, [StationId, StructureId], default);

        Assert.Equal(StationName, lookup.Name(StationId));
        Assert.Equal($"Unknown (ID {StructureId})", lookup.DisplayName(StructureId));
        var problem = Assert.Single(lookup.Unavailable!);
        Assert.Contains(expected, problem);
        Assert.Contains(StructureId.ToString(), problem);
    }

    public void Dispose() => _sde.Dispose();
}
