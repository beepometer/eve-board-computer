using System.Net;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Tools;

/// <summary>In-game action and character tools against a mocked ESI with a fake logged-in pilot.</summary>
public sealed class ActionToolsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "evebc-actions-" + Guid.NewGuid().ToString("N"));
    private readonly MockHttpMessageHandler _handler;
    private readonly CharacterDataService _me;
    private readonly EveSsoService _sso;
    private readonly SearchService _search;
    private readonly SdeService _sde;

    public ActionToolsTests() : this(SsoOptions.DefaultScopes.ToList()) { }

    private ActionToolsTests(List<string> scopes)
    {
        Directory.CreateDirectory(_dir);
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        store.Upsert(new StoredCharacter(90000001, "Test Pilot", "refresh", scopes, DateTimeOffset.UtcNow));
        _sso = new EveSsoService(options, store, new HttpClient(), NullLogger<EveSsoService>.Instance);
        _sso.SeedAccessToken(90000001, "access-token", TimeSpan.FromMinutes(20));
        _search = new SearchService(client);
        _me = new CharacterDataService(client, _sso, new UniverseService(client), _search, new MarketService(client));
        _sde = new SdeService(new SdeOptions { Path = Path.Combine(_dir, "no-sde") }, NullLogger<SdeService>.Instance);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static object JitaIds() => new
    {
        systems = new[] { new { id = 30000142, name = "Jita" } },
        corporations = new[] { new { id = 383768304, name = "Jita" } }
    };

    [Fact]
    public async Task SetDestination_PrefersTheSystemOverASameNamedCorporation()
    {
        _handler.QueueJsonResponse(JitaIds());
        _handler.QueueResponse(HttpStatusCode.NoContent);

        var result = await ActionTools.SetDestination(_me, _sso, _search, _sde, "Jita", ct: CancellationToken.None);

        Assert.Contains("destination set", result);
        var post = _handler.Requests[1];
        Assert.Equal(HttpMethod.Post, post.Method);
        var url = post.RequestUri!.ToString();
        Assert.Contains("/ui/autopilot/waypoint", url);
        Assert.Contains("destination_id=30000142", url);
        Assert.Contains("clear_other_waypoints=true", url);
        Assert.Equal("access-token", post.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task OpenWindow_InfoRefusesSystemsBecauseCcpIgnoresThem()
    {
        _handler.QueueJsonResponse(new { systems = new[] { new { id = 30000142, name = "Jita" } } });

        var result = await ActionTools.OpenWindow(_me, _sso, _search, _sde, "info", "Jita", ct: CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Contains("characters, corporations and alliances", result);
        Assert.Single(_handler.Requests); // never sent the window request
    }

    [Fact]
    public async Task OpenWindow_MarketOpensTheItem()
    {
        _handler.QueueJsonResponse(new { inventory_types = new[] { new { id = 44992, name = "PLEX" } } });
        _handler.QueueResponse(HttpStatusCode.NoContent);

        var result = await ActionTools.OpenWindow(_me, _sso, _search, _sde, "market", "PLEX", ct: CancellationToken.None);

        Assert.Contains("44992", result);
        Assert.Contains("/ui/openwindow/marketdetails?type_id=44992", _handler.LastRequest.RequestUri!.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Web_OpenContractReflectsEsiAcknowledgement(bool hasScope)
    {
        using var pilot = new ActionToolsTests(hasScope ? ["esi-ui.open_window.v1"] : []);
        using var services = new ServiceCollection().AddSingleton(pilot._sso).AddSingleton(pilot._me)
            .AddSingleton(pilot._search).AddSingleton(pilot._sde).BuildServiceProvider();
        if (hasScope)
            pilot._handler.QueueResponse(HttpStatusCode.NoContent);
        var tools = new ToolInvoker(services);
        using var args = JsonDocument.Parse("""{"window":"contract","target":"12345"}""");
        var unconfirmed = await WebUiEndpoints.RunWebToolAsync(tools, "eve_open_window", args.RootElement, false, CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(unconfirmed).StatusCode);
        Assert.Empty(pilot._handler.Requests);

        var result = await WebUiEndpoints.RunWebToolAsync(tools, "eve_open_window", args.RootElement, true, CancellationToken.None);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
        if (hasScope)
        {
            Assert.Equal(StatusCodes.Status200OK, status);
            Assert.Contains("/ui/openwindow/contract?contract_id=12345", Assert.Single(pilot._handler.Requests).RequestUri!.ToString());
        }
        else
        {
            Assert.Equal(StatusCodes.Status400BadRequest, status);
            Assert.Contains("lacks esi-ui.open_window.v1", JsonSerializer.Serialize(Assert.IsAssignableFrom<IValueHttpResult>(result).Value));
            Assert.Empty(pilot._handler.Requests);
        }
    }

    [Fact]
    public async Task Actions_RefuseWithoutTheActionScope()
    {
        using var readOnly = new ReadOnlyFixture();
        readOnly.Handler.QueueJsonResponse(JitaIds());

        var result = await ActionTools.SetDestination(readOnly.Me, readOnly.Sso, readOnly.Search, readOnly.Sde, "Jita", ct: CancellationToken.None);

        Assert.Contains("lacks esi-ui.write_waypoint.v1", result);
        Assert.Single(readOnly.Handler.Requests); // only the name lookup
    }

    [Fact]
    public async Task SendMail_OnlyToCharactersCorporationsAlliances()
    {
        _handler.QueueJsonResponse(new { systems = new[] { new { id = 30000142, name = "Jita" } } });

        var result = await ActionTools.SendMail(_me, _sso, _search, "Jita", "hi", "body", ct: CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Single(_handler.Requests);
    }

    [Theory]
    [InlineData("../../corporations/1/wallets")]
    [InlineData("https://evil.example/steal")]
    [InlineData("contracts#x")]
    [InlineData("%2e%2e/%2e%2e/corporations/1/wallets")]
    [InlineData("corp:../../alliances")]
    [InlineData("corp:")]
    [InlineData(@"..\..\corporations")]
    [InlineData(@"assets\..\..\x")]
    [InlineData("")]
    public async Task RawEsi_RejectsRoutesThatCouldEscape(string route)
    {
        var result = await MeTools.RawEsi(_me, route, ct: CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task RawEsi_ScopesRequestsToTheCharacter()
    {
        _handler.QueueJsonResponse(new[] { new { contract_id = 1 } });

        await MeTools.RawEsi(_me, "contracts", ct: CancellationToken.None);

        Assert.Contains("/characters/90000001/contracts", _handler.LastRequest.RequestUri!.ToString());
        Assert.Equal("access-token", _handler.LastRequest.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task RawEsi_CorpRoutesStayUnderTheCorporation()
    {
        _handler.QueueJsonResponse(new { corporation_id = 98000001 });
        _handler.QueueJsonResponse(new[] { new { project_id = 1 } });

        await MeTools.RawEsi(_me, "corp:projects", ct: CancellationToken.None);

        Assert.Contains("/corporations/98000001/projects", _handler.LastRequest.RequestUri!.ToString());
    }

    /// <summary>A second pilot that granted only read scopes.</summary>
    private sealed class ReadOnlyFixture : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "evebc-ro-" + Guid.NewGuid().ToString("N"));
        public MockHttpMessageHandler Handler { get; }
        public CharacterDataService Me { get; }
        public EveSsoService Sso { get; }
        public SearchService Search { get; }
        public SdeService Sde { get; }

        public ReadOnlyFixture()
        {
            Directory.CreateDirectory(_dir);
            var (client, handler) = TestEsiClientFactory.Create();
            Handler = handler;
            var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(_dir, "tokens.bin") };
            var store = new TokenStore(options);
            store.Upsert(new StoredCharacter(1, "Reader", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow));
            Sso = new EveSsoService(options, store, new HttpClient(), NullLogger<EveSsoService>.Instance);
            Sso.SeedAccessToken(1, "t", TimeSpan.FromMinutes(20));
            Search = new SearchService(client);
            Me = new CharacterDataService(client, Sso, new UniverseService(client), Search, new MarketService(client));
            Sde = new SdeService(new SdeOptions { Path = Path.Combine(_dir, "no-sde") }, NullLogger<SdeService>.Instance);
        }

        public void Dispose() => Directory.Delete(_dir, recursive: true);
    }
}
