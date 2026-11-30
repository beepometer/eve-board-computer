using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.WebUi;

[Collection("DataPaths")]
public sealed class WebUiServerTests : IDisposable
{
    private readonly DataPathOptions _previous = DataPaths.Current;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-web-" + Guid.NewGuid().ToString("N"));

    public WebUiServerTests()
    {
        DataPaths.Root = _folder;
        WebUiAccess.SignOutAll();
    }

    public void Dispose()
    {
        WebUiAccess.SignOutAll();
        DataPaths.Current = _previous;
        Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task RevokingADeviceClosesItsOpenStreamAndKeepsTheOtherConnected()
    {
        using var services = CreateServices();
        var server = new WebUiServer(services.GetRequiredService<BoardComputer>(), NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var first = WebUiAccess.Pair(WebUiAccess.NewPin(), "First")!;
        var second = WebUiAccess.Pair(WebUiAccess.NewPin(), "Second")!;
        using var firstResponse = await Connect(client, first, stop.Token);
        using var secondResponse = await Connect(client, second, stop.Token);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        using var firstStream = new StreamReader(await firstResponse.Content.ReadAsStreamAsync(stop.Token));
        using var secondStream = new StreamReader(await secondResponse.Content.ReadAsStreamAsync(stop.Token));
        Assert.Equal("retry: 3000", await firstStream.ReadLineAsync(stop.Token));
        Assert.Equal("retry: 3000", await secondStream.ReadLineAsync(stop.Token));
        using var status = JsonDocument.Parse(await ReadEvent(secondStream, "status", stop.Token));
        Assert.False(status.RootElement.GetProperty("Active").GetBoolean());
        Assert.True(status.RootElement.GetProperty("Enabled").GetBoolean());
        Assert.Equal("unavailable", status.RootElement.GetProperty("Combat").GetString());
        Assert.False(status.RootElement.TryGetProperty("muted", out _));

        WebUiAccess.SignOut(WebUiAccess.Sessions().Single(s => s.Device == "First").Hash);
        services.GetRequiredService<AlertBus>().Raise(0, "status", "New alert");
        var remaining = await firstStream.ReadToEndAsync(stop.Token);
        Assert.DoesNotContain("New alert", remaining);
        Assert.Contains("New alert", await ReadEvent(secondStream, "alert", stop.Token));
        using var refused = await Connect(client, first, stop.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        WebUiAccess.SignOutAll();
        await secondStream.ReadToEndAsync(stop.Token);
        using var allRefused = await Connect(client, second, stop.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, allRefused.StatusCode);
    }

    [Fact]
    public async Task ListenerRestartsWhenAnOccupiedPortChangeIsReverted()
    {
        using var services = CreateServices();
        using var server = new WebUiServer(services.GetRequiredService<BoardComputer>(), NullLogger<WebUiServer>.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        var takenPort = ((IPEndPoint)occupied.LocalEndpoint).Port;
        int port;
        using (var available = new TcpListener(IPAddress.Loopback, 0))
        {
            available.Start();
            port = ((IPEndPoint)available.LocalEndpoint).Port;
        }

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        try
        {
            await server.UpdateListenerAsync(true, port, stop.Token);
            Assert.Null(server.Problem);
            Assert.Contains("text/html", await PageType());

            await server.UpdateListenerAsync(true, takenPort, stop.Token);
            Assert.Contains(takenPort.ToString(), server.Problem);

            await server.UpdateListenerAsync(true, port, stop.Token);
            Assert.Null(server.Problem);
            Assert.Contains("text/html", await PageType());
        }
        finally { await server.StopAppAsync(); }

        async Task<string?> PageType()
        {
            using var page = await client.GetAsync("/", stop.Token);
            page.EnsureSuccessStatusCode();
            return page.Content.Headers.ContentType?.MediaType;
        }
    }

    [Fact]
    public async Task PilotSwitchRejectsStaleRequestsAndHidesThePreviousPilotsRouteAndHistory()
    {
        using var services = CreateServices();
        var computer = services.GetRequiredService<BoardComputer>();
        var pilot = services.GetRequiredService<PilotTracker>();
        var route = services.GetRequiredService<IBoardComputerView>();
        using var server = new WebUiServer(computer, NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        app.MapPhoneEndpoints(computer);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Phone")!;
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session);
        var store = services.GetRequiredService<TokenStore>();
        var first = new StoredCharacter(101, "First", "first-refresh", [], DateTimeOffset.UtcNow);
        var second = new StoredCharacter(202, "Second", "second-refresh", [], DateTimeOffset.UtcNow);
        store.Upsert(first);
        store.Upsert(second);
        pilot.SetWho(first);
        await route.RouteAsync(new RouteRequest(0, DestinationName: "First destination"), stop.Token, 101);
        var alerts = services.GetRequiredService<AlertBus>();
        alerts.Raise(1, "intel", "First report");
        var now = DateTime.UtcNow;
        var due = now.AddHours(1);
        var deadline = Assert.IsType<Alert>(alerts.Raise(1, "skills", "Training ends", delivery:
            new("first:training", 1, "Training ends", 101, "First", null, now, due, due, AwayAlerts.Deadlines, Deadline: due)));
        var eventUrl = $"/api/event/{deadline.Id:N}";
        using (var intel = JsonDocument.Parse(await client.GetStringAsync("/api/intel?characterId=101", stop.Token)))
        {
            Assert.Equal(101, intel.RootElement.GetProperty("CharacterId").GetInt64());
            Assert.Equal("unavailable", intel.RootElement.GetProperty("Route").GetProperty("State").GetString());
        }
        Assert.Contains("First report", await client.GetStringAsync("/api/history?characterId=101", stop.Token));
        using (var inbox = JsonDocument.Parse(await client.GetStringAsync("/api/inbox?characterId=101", stop.Token)))
            Assert.Equal(new long[] { 101, 202 }, inbox.RootElement.GetProperty("Deadlines").EnumerateArray()
                .Select(group => group.GetProperty("PilotId").GetInt64()).Order());

        pilot.SetWho(second);
        foreach (var page in new[] { "status", "intel", "inbox", "history" })
        {
            using var stale = await client.GetAsync($"/api/{page}?characterId=101", stop.Token);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        }
        using var current = JsonDocument.Parse(await client.GetStringAsync("/api/intel?characterId=202", stop.Token));
        Assert.Equal(202, current.RootElement.GetProperty("CharacterId").GetInt64());
        Assert.Equal(JsonValueKind.Null, current.RootElement.GetProperty("Route").ValueKind);
        Assert.Equal("[]", await client.GetStringAsync("/api/history?characterId=202", stop.Token));
        using (var inbox = JsonDocument.Parse(await client.GetStringAsync("/api/inbox?characterId=202", stop.Token)))
            Assert.Equal(new long[] { 101, 202 }, inbox.RootElement.GetProperty("Deadlines").EnumerateArray()
                .Select(group => group.GetProperty("PilotId").GetInt64()).Order());

        using var linked = JsonDocument.Parse(await client.GetStringAsync(eventUrl, stop.Token));
        Assert.Equal(101, linked.RootElement.GetProperty("CharacterId").GetInt64());
        Assert.Equal(deadline.Id, linked.RootElement.GetProperty("Id").GetGuid());
    }

    [Fact]
    public async Task PairedPhoneOpensTheExactAltOrderAndRejectsResolvedOrders()
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        using var services = CreateServices(esi);
        services.GetRequiredService<SettingsStore>().Freeze(new() { TradingAlts = [202] });
        var store = services.GetRequiredService<TokenStore>();
        var sso = services.GetRequiredService<EveSsoService>();
        var primary = new StoredCharacter(101, "First", "first-refresh", [TradingOrderService.OrdersScope], DateTimeOffset.UtcNow);
        var alt = new StoredCharacter(202, "Second", "second-refresh", [TradingOrderService.OrdersScope], DateTimeOffset.UtcNow);
        store.Upsert(primary);
        store.Upsert(alt);
        sso.SeedAccessToken(101, "first-token", TimeSpan.FromHours(1));
        sso.SeedAccessToken(202, "second-token", TimeSpan.FromHours(1));
        services.GetRequiredService<PilotTracker>().SetWho(primary);
        var computer = services.GetRequiredService<BoardComputer>();
        var now = DateTime.UtcNow;
        object Order(long id, int price) => new
        {
            order_id = id, type_id = 34, location_id = 60003760, price, volume_remain = 10,
            region_id = 10000002, duration = 1, issued = now, is_buy_order = false
        };
        handler.QueueJsonResponse(Array.Empty<object>())
            .QueueJsonResponse(new[] { Order(77, 100) })
            .QueueJsonResponse(new[] { Order(77, 100), Order(78, 90) }, expiresIn: TimeSpan.FromMinutes(5))
            .QueueJsonResponse(new[] { new { id = 34, name = "Tritanium", category = "inventory_type" },
                new { id = 60003760, name = "Jita", category = "station" } });

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var watch = services.GetRequiredService<WatchersFeature>();
        await watch.CheckTradingAsync(primary, [primary, alt], stop.Token);
        await watch.CheckTradingAsync(alt, [primary, alt], stop.Token);

        using var server = new WebUiServer(computer, NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        app.MapPhoneEndpoints(computer);
        var opened = new List<(long, long)>();
        app.MapTradingInbox(computer, (pilot, order) => { opened.Add((pilot, order)); return true; });
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var url = "/api/inbox/orders/202/77/open";
        using var unpaired = await client.PostAsJsonAsync(url, new { }, stop.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", WebUiAccess.Pair(WebUiAccess.NewPin(), "Phone"));
        using var wrongPilot = await client.PostAsJsonAsync("/api/inbox/orders/101/77/open", new { }, stop.Token);
        using var correct = await client.PostAsJsonAsync(url, new { }, stop.Token);
        Assert.Equal(HttpStatusCode.NotFound, wrongPilot.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, correct.StatusCode);
        Assert.Equal((202L, 77L), Assert.Single(opened));

        handler.QueueJsonResponse(Array.Empty<object>());
        await watch.CheckTradingAsync(alt, [primary, alt], stop.Token);
        using var gone = await client.PostAsJsonAsync(url, new { }, stop.Token);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Single(opened);
    }

    [Fact]
    public async Task ContractOpen_RequiresAPairedPhoneAndTheMatchingUnexpiredPilot()
    {
        using var services = CreateServices();
        var computer = services.GetRequiredService<BoardComputer>();
        var now = computer.UtcNow;
        var eventId = Guid.NewGuid();
        var match = new ContractWatchFeature.ContractMatch(77, 202, "Confessor", "Jita", 0.9, 2, 80_000_000,
            false, null, null, now.AddHours(1), now, [], 30000142);
        computer.Journal.Append(new Alert(now, 1, "market", "Contract match", RuleId: "contract.find", Id: eventId,
            Payload: JsonSerializer.SerializeToElement(new { match }, AlertJournal.LineJson)) { CharacterId = 202 });

        var expiredId = Guid.NewGuid();
        var expired = match with { ContractId = 78, Expires = now.AddMinutes(-1) };
        computer.Journal.Append(new Alert(now, 1, "market", "Expired contract match", RuleId: "contract.find", Id: expiredId,
            Payload: JsonSerializer.SerializeToElement(new { match = expired }, AlertJournal.LineJson)) { CharacterId = 202 });

        using var server = new WebUiServer(computer, NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        var opened = new List<ContractWatchFeature.ContractMatch>();
        app.MapTradingContracts(computer, request => { opened.Add(request); return true; });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var url = $"/api/inbox/contracts/202/77/open?eventId={eventId}";
        using var unpaired = await client.PostAsJsonAsync(url, new { }, stop.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", WebUiAccess.Pair(WebUiAccess.NewPin(), "Phone"));
        using var wrongPilot = await client.PostAsJsonAsync($"/api/inbox/contracts/101/77/open?eventId={eventId}", new { }, stop.Token);
        using var correct = await client.PostAsJsonAsync(url, new { }, stop.Token);
        Assert.Equal(HttpStatusCode.NotFound, wrongPilot.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, correct.StatusCode);
        using var gone = await client.PostAsJsonAsync($"/api/inbox/contracts/202/78/open?eventId={expiredId}", new { }, stop.Token);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        var row = Assert.Single(opened);
        Assert.Equal((match.PilotId, match.ContractId, match.SystemId), (row.PilotId, row.ContractId, row.SystemId));
    }

    [Fact]
    public async Task BoardWritesNotifyPairedDevicesAndCanBeReadByObject()
    {
        using var services = CreateServices();
        var computer = services.GetRequiredService<BoardComputer>();
        var pilot = new StoredCharacter(42, "Pilot", "refresh", [], DateTimeOffset.UtcNow);
        services.GetRequiredService<PilotTracker>().SetWho(pilot);
        using var server = new WebUiServer(computer, NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        app.MapAssistantEndpoints(computer);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string url = "/api/assistant/board?characterId=42&kind=fight_debrief&objectRef=encounter";
        using var unpaired = await client.GetAsync(url, stop.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);
        var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Phone")!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session);
        using var response = await Connect(client, session, stop.Token);
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(stop.Token));
        Assert.Equal("{}", await ReadEvent(stream, "assistant-board", stop.Token));

        var id = services.GetRequiredService<AssistantBoard>().Save(new("fight_debrief", pilot.CharacterId,
            "encounter", "Align earlier.", ["combat:1"], DateTimeOffset.UtcNow, "fight:1"), "Claude");
        Assert.Equal("{}", await ReadEvent(stream, "assistant-board", stop.Token));
        using var body = JsonDocument.Parse(await client.GetStringAsync(url, stop.Token));
        var result = Assert.Single(body.RootElement.EnumerateArray()).GetProperty("Result");
        Assert.Equal(id, result.GetProperty("Id").GetGuid());
        Assert.Equal("Claude", result.GetProperty("Actor").GetString());
        await stop.CancelAsync();
    }

    private ServiceProvider CreateServices(EsiClient? esi = null)
    {
        var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true
        });
        b.Configuration["DataPath"] = _folder;
        b.Configuration["EveSso:TokenFile"] = Path.Combine(_folder, "tokens.bin");
        b.Configuration["Computer:DataPath"] = _folder;
        b.AddEveCore().AddBoardComputerEngine("tray", exitIfPassive: false);
        if (esi is not null)
        {
            b.Services.Replace(ServiceDescriptor.Singleton(esi));
            b.Services.Replace(ServiceDescriptor.Singleton(new UniverseService(esi)));
        }
        return b.Services.BuildServiceProvider();
    }

    private static WebApplication CreateStreamApp(WebUiServer server)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.UseWebUiGuard(() => ["127.0.0.1"]);
        server.MapEvents(app);
        return app;
    }

    private static async Task<HttpResponseMessage> Connect(HttpClient client, string session, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task<string> ReadEvent(StreamReader stream, string name, CancellationToken ct)
    {
        while (await stream.ReadLineAsync(ct) is { } line)
        {
            if (line == $"event: {name}" && await stream.ReadLineAsync(ct) is { } data && data.StartsWith("data: ", StringComparison.Ordinal))
                return data[6..];
        }
        throw new EndOfStreamException($"Stream closed before the {name} event.");
    }
}
