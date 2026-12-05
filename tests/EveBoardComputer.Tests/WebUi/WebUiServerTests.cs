using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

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
    public async Task ServeGuardRejectsFunnelBeforePairingAndSessionChecks()
    {
        const string host = "board.demo.ts.net";
        const string origin = "https://" + host;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebUiGuard(() => [host], serveOrigin: () => origin);
        app.MapPairingEndpoints(NullLogger.Instance);
        app.MapGet("/api/example", () => "session data");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Host = host;
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        using var paired = await client.PostAsJsonAsync("/api/pair", new { pin = WebUiAccess.NewPin() }, stop.Token);
        client.DefaultRequestHeaders.Add("Cookie", paired.EnsureSuccessStatusCode().Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        client.DefaultRequestHeaders.Add("Tailscale-Funnel-Request", "?1");

        var pin = WebUiAccess.NewPin();
        using var publicPairing = await client.PostAsJsonAsync("/api/pair", new { pin }, stop.Token);
        using var publicApi = await client.GetAsync("/api/example", stop.Token);
        Assert.Equal(new[] { HttpStatusCode.Forbidden, HttpStatusCode.Forbidden }, [publicPairing.StatusCode, publicApi.StatusCode]);
        Assert.True(WebUiAccess.IsCurrentPin(pin));
    }

    [Fact]
    public async Task BoardServeEndsBeforeItsListenerIsReleased()
    {
        using var services = CreateServices();
        var board = services.GetRequiredService<BoardComputer>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var proxyPort = 0;
        var removedWhileListening = false;
        using var server = new WebUiServer(board, NullLogger<WebUiServer>.Instance)
        {
            Discover = _ => [], DiscoverUserspaceTailscale = () => null,
            DetectServe = (port, _) => Task.FromResult<TailscaleServe?>(new("board.demo.ts.net", proxyPort == port
                ? TailscaleServe.State.Serving : proxyPort == 0 ? TailscaleServe.State.Available : TailscaleServe.State.PortInUse)),
            RunServeCommand = async (args, lifetime) =>
            {
                proxyPort = new Uri(args[^1]).Port;
                if (args.Contains("--bg")) return "Serving";
                try { await Task.Delay(Timeout.InfiniteTimeSpan, lifetime); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    using var response = await client.GetAsync(args[^1], stop.Token);
                    removedWhileListening = response.IsSuccessStatusCode;
                    proxyPort = 0;
                }
                return null;
            }
        };
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        var oldPort = ((IPEndPoint)first.LocalEndpoint).Port;
        var newPort = ((IPEndPoint)second.LocalEndpoint).Port;
        first.Stop();
        second.Stop();
        try
        {
            await Enable(oldPort);
            board.Configure(c => c.WebUiPort = newPort);
            await server.UpdateListenerAsync(true, newPort, stop.Token, tailscale: true);
            Assert.Equal(0, proxyPort);
            Assert.True(removedWhileListening);

            await Enable(newPort);
            board.Configure(c => c.WebUi = false);
            await server.UpdateListenerAsync(false, newPort, stop.Token, tailscale: true);
            Assert.Equal(0, proxyPort);
            Assert.True(removedWhileListening);

            await Enable(newPort);
            board.Configure(c => c.WebUiTailscale = false);
            await server.UpdateListenerAsync(true, newPort, stop.Token);
            Assert.Equal(0, proxyPort);
            Assert.True(removedWhileListening);

            await Enable(newPort);
            await server.StopAppAsync();
            Assert.Equal(0, proxyPort);
            Assert.True(removedWhileListening);
        }
        finally { await server.StopAppAsync(); }

        async Task Enable(int port)
        {
            board.Settings.Freeze(new ComputerConfig { WebUi = true, WebUiPort = port, WebUiTailscale = true });
            await server.UpdateListenerAsync(true, port, stop.Token, tailscale: true);
            removedWhileListening = false;
            Assert.True(await server.EnableHttpsAsync(stop.Token));
            Assert.Equal(port, proxyPort);
        }
    }

    [Fact]
    public async Task NtfyClickUsesThePairedHttpsOrigin()
    {
        const string host = "board.demo.ts.net";
        using var services = CreateServices();
        var board = services.GetRequiredService<BoardComputer>();
        using var server = new WebUiServer(board, NullLogger<WebUiServer>.Instance)
        {
            Discover = _ => [], DiscoverUserspaceTailscale = () => IPAddress.Parse("100.64.0.10"),
            DetectServe = (_, _) => Task.FromResult<TailscaleServe?>(new(host, TailscaleServe.State.Serving))
        };
        using var available = new TcpListener(IPAddress.Loopback, 0);
        available.Start();
        var port = ((IPEndPoint)available.LocalEndpoint).Port;
        available.Stop();
        board.Settings.Freeze(new ComputerConfig
        {
            WebUi = true, WebUiPort = port, WebUiTailscale = true, PushUrl = "https://ntfy.example/topic"
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var handler = new MockHttpMessageHandler().QueueResponse(HttpStatusCode.OK).QueueResponse(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var ambient = new Ambient(NullLogger.Instance, client);
        var voice = new SpeechService(board.Settings, new ComputerOptions { DataPath = _folder },
            NullLogger<SpeechService>.Instance, ambient: ambient);
        var now = DateTime.UtcNow;
        var due = now.AddHours(1);
        var alert = new Alert(now, 1, "skills", "Training", Id: Guid.NewGuid(),
            Delivery: new("queue:123", 1, "Training ends", 123, "Demo Pilot", null, now, due, due, AwayAlerts.Deadlines, Deadline: due));
        try
        {
            await server.UpdateListenerAsync(true, port, stop.Token, tailscale: true);
            var pairing = await server.PairPhoneAsync(stop.Token);
            Assert.Equal($"https://{host}", pairing.Urls[0]);
            await voice.PushAlertAsync(alert, board.PhoneEventOrigin?.Invoke(), stop.Token, () => true);
            Assert.Equal($"{pairing.Urls[0]}/#event={alert.Id:N}", Assert.Single(handler.LastRequest.Headers.GetValues("Click")));

            await server.StopAppAsync();
            await voice.PushAlertAsync(alert with { Id = Guid.NewGuid(), Delivery = alert.Delivery! with { Incident = "queue:456" } },
                board.PhoneEventOrigin?.Invoke(), stop.Token, () => true);
            Assert.Equal(2, handler.Requests.Count);
            Assert.False(handler.LastRequest.Headers.Contains("Click"));
        }
        finally { await server.StopAppAsync(); }
    }

    [Fact]
    public async Task ServeHttpsPairsStreamsAndManagesOnlyThePairedSubscription()
    {
        const string host = "board.demo.ts.net";
        const string origin = "https://" + host;
        using var services = CreateServices();
        var computer = services.GetRequiredService<BoardComputer>();
        using var server = new WebUiServer(computer, NullLogger<WebUiServer>.Instance)
        {
            Discover = _ => [], DiscoverUserspaceTailscale = () => null,
            DetectServe = (_, _) => Task.FromResult<TailscaleServe?>(new(host, TailscaleServe.State.Serving))
        };
        using var available = new TcpListener(IPAddress.Loopback, 0);
        available.Start();
        var port = ((IPEndPoint)available.LocalEndpoint).Port;
        available.Stop();
        computer.Settings.Freeze(new ComputerConfig { WebUi = true, WebUiPort = port, WebUiTailscale = true });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false })
            { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        try
        {
            await server.UpdateListenerAsync(true, port, stop.Token, tailscale: true);
            var pair = await server.PairPhoneAsync(stop.Token);
            Assert.Equal(origin, pair.Urls.First());
            client.DefaultRequestHeaders.Host = host;
            client.DefaultRequestHeaders.Add("Origin", origin);
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/push/key", stop.Token)).StatusCode);
            using var paired = await client.PostAsJsonAsync("/api/pair", new { pin = pair.Pin }, stop.Token);
            var cookie = paired.EnsureSuccessStatusCode().Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("; secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("; httponly", cookie, StringComparison.OrdinalIgnoreCase);
            client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
            using var events = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, stop.Token);
            using var stream = new StreamReader(await events.Content.ReadAsStreamAsync(stop.Token));
            Assert.NotEmpty(await ReadEvent(stream, "status", stop.Token));
            var other = WebUiAccess.Pair(WebUiAccess.NewPin(), "Other")!;
            using var key = await client.GetFromJsonAsync<JsonDocument>("/api/push/key", stop.Token);
            Assert.Equal(87, key!.RootElement.GetProperty("key").GetString()!.Length);
            client.DefaultRequestHeaders.Remove("Origin");
            client.DefaultRequestHeaders.Add("Origin", "https://other.ts.net");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/push/key", stop.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, await Post("subscribe", WebPushTests.Phone));
            client.DefaultRequestHeaders.Remove("Origin");
            client.DefaultRequestHeaders.Add("Origin", origin);
            Assert.Equal(HttpStatusCode.BadRequest, await Post("subscribe", WebPushTests.Phone with { Endpoint = "https://localhost/private" }));
            Assert.Equal(HttpStatusCode.OK, await Post("subscribe", WebPushTests.Phone));
            WebUiAccess.RefreshSessions();
            Assert.Equal(WebPushTests.Phone, WebUiAccess.Sessions().Single(s => s.Push is not null).Push);
            Assert.Null(WebUiAccess.PushEndpoint(other));
            Assert.Equal(HttpStatusCode.OK, await Post("unsubscribe", new { }));
            Assert.All(WebUiAccess.Sessions(), s => Assert.Null(s.Push));
            Assert.Equal(HttpStatusCode.OK, await Post("subscribe", WebPushTests.Phone));
            WebUiAccess.SignOut(WebUiAccess.Sessions().Single(s => s.Push is not null).Hash);
            Assert.Null(WebUiAccess.Sessions().Single().Push);
            Assert.Equal(HttpStatusCode.Unauthorized, await Post("subscribe", WebPushTests.Phone));
            client.DefaultRequestHeaders.Remove("X-Forwarded-Proto");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/push/key", stop.Token)).StatusCode);
        }
        finally { await server.StopAppAsync(); }

        async Task<HttpStatusCode> Post(string path, object body)
        {
            using var response = await client.PostAsJsonAsync("/api/push/" + path, body, stop.Token);
            return response.StatusCode;
        }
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
        Assert.Equal("no_pilot", status.RootElement.GetProperty("Position").GetString());
        Assert.False(status.RootElement.TryGetProperty("Combat", out _));

        WebUiAccess.SignOut(WebUiAccess.Sessions().Single(s => s.Device == "First").Hash);
        await firstStream.ReadToEndAsync(stop.Token);
        using var next = JsonDocument.Parse(await ReadEvent(secondStream, "status", stop.Token));
        Assert.Equal("no_pilot", next.RootElement.GetProperty("Position").GetString());
        using var refused = await Connect(client, first, stop.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        WebUiAccess.SignOutAll();
        await secondStream.ReadToEndAsync(stop.Token);
        using var allRefused = await Connect(client, second, stop.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, allRefused.StatusCode);
    }

    [Fact]
    public async Task StreamLimitAllowsAnotherPairedTabAfterCapacityReturns()
    {
        using var services = CreateServices();
        using var server = new WebUiServer(services.GetRequiredService<BoardComputer>(), NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var first = WebUiAccess.Pair(WebUiAccess.NewPin(), "Closing")!;
        var other = WebUiAccess.Pair(WebUiAccess.NewPin(), "Other tabs")!;
        using var firstResponse = await Connect(client, first, stop.Token);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        using var firstStream = new StreamReader(await firstResponse.Content.ReadAsStreamAsync(stop.Token));
        var tabs = new List<HttpResponseMessage>();
        try
        {
            for (var i = 0; i < 7; i++)
            {
                var tab = await Connect(client, other, stop.Token);
                tabs.Add(tab);
                Assert.Equal(HttpStatusCode.OK, tab.StatusCode);
            }
            using var full = await Connect(client, other, stop.Token);
            Assert.Equal(HttpStatusCode.TooManyRequests, full.StatusCode);

            WebUiAccess.SignOut(WebUiAccess.Sessions().Single(session => session.Device == "Closing").Hash);
            await firstStream.ReadToEndAsync(stop.Token);
            using var recovered = await Connect(client, other, stop.Token);
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
            using var live = new StreamReader(await recovered.Content.ReadAsStreamAsync(stop.Token));
            using var snapshot = JsonDocument.Parse(await ReadEvent(live, "status", stop.Token));
            Assert.True(snapshot.RootElement.GetProperty("Enabled").GetBoolean());
        }
        finally
        {
            WebUiAccess.SignOutAll();
            foreach (var tab in tabs) tab.Dispose();
        }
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
    public async Task PilotSwitchRejectsStaleRequestsAndHidesThePreviousPilotsRoute()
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
        using (var before = JsonDocument.Parse(await client.GetStringAsync("/api/status?characterId=101", stop.Token)))
        {
            Assert.Equal(101, before.RootElement.GetProperty("CharacterId").GetInt64());
            Assert.Equal("unavailable", before.RootElement.GetProperty("Route").GetProperty("State").GetString());
        }

        pilot.SetWho(second);
        using var stale = await client.GetAsync("/api/status?characterId=101", stop.Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var current = JsonDocument.Parse(await client.GetStringAsync("/api/status?characterId=202", stop.Token));
        Assert.Equal(202, current.RootElement.GetProperty("CharacterId").GetInt64());
        Assert.Equal(JsonValueKind.Null, current.RootElement.GetProperty("Route").ValueKind);
    }

    [Fact]
    public async Task PairedPhoneShowsTheHaulersPhoneOnlyWatchWhileFollowingTheScout()
    {
        var now = new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc);
        var config = new ComputerConfig { Killfeed = false, ChatIntel = true, IntelChannels = ["Demo Intel"] };
        using var replay = new ReplayEngine(now, config);
        var board = replay.Get<BoardComputer>();
        board.UseDemoData();
        board.Settings.Freeze(config);
        var hauler = new StoredCharacter(101, "Demo Hauler", "hauler", [], now);
        var scout = new StoredCharacter(202, "Demo Scout", "scout", [], now);
        replay.Pilot.SetRoster([hauler, scout], hauler);
        replay.Pilot.SetOnline(true, hauler.CharacterId);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(ReplayEngine.Sujarento, WatchOnly: true));
        var watches = replay.Get<AssistantWatches>();
        var rule = watches.Propose(new(hauler.CharacterId, route.Watch.Current!.TripId, AssistantWatches.FreshCamp, 2, "phone", null), "Codex");
        watches.SetState(hauler.CharacterId, rule.Id, "proposed", "armed");
        replay.Chat.HandleIntel("Demo Intel", "[ 2026.11.30 16:00:00 ] Demo Pilot > Okkamon gate in Kedama +3 reds");
        replay.Pilot.SetRoster([hauler, scout], scout);
        replay.Pilot.SetOnline(true, scout.CharacterId);
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        watches.Step();
        Assert.Null(watches.CurrentAlert(hauler.CharacterId, phone: false));
        Assert.True(route.View(replay.Pilot.FixFor(hauler.CharacterId))?.WatchOnly);

        using var server = new WebUiServer(board, NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        app.MapPhoneEndpoints(board);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Phone")!;
        using var connection = await Connect(client, session, stop.Token);
        using var stream = new StreamReader(await connection.Content.ReadAsStreamAsync(stop.Token));
        var phone = JsonSerializer.Deserialize<WebUiEndpoints.PhoneStatus>(await ReadEvent(stream, "status", stop.Token))!;
        Assert.Equal(scout.CharacterId, phone.CharacterId);
        Assert.Null(phone.Route);
        Assert.Equal(new("Camp ahead", "Okkamon, 2 jumps", "Hold before jumping.",
            Pilot: hauler.Name, PilotId: hauler.CharacterId), phone.Cue);

        replay.Pilot.MoveTo(ReplayEngine.Kedama, () => 5, characterId: hauler.CharacterId);
        route.Step();
        Assert.Equal("Okkamon, next gate", WebUiEndpoints.StatusForPage(board).Cue?.Text);
        replay.Time.Advance(TimeSpan.FromMinutes(5));
        replay.Pilot.SetOnline(true, scout.CharacterId);
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        Assert.Null(WebUiEndpoints.StatusForPage(board).Cue);
    }

    [Fact]
    public async Task PairedPushLinkCanReadTheOriginalEventAfterItsCueExpires()
    {
        using var services = CreateServices();
        var computer = services.GetRequiredService<BoardComputer>();
        using var server = new WebUiServer(computer, NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        app.MapPhoneEndpoints(computer);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var id = Guid.NewGuid();
        var seen = DateTime.UtcNow.AddHours(-1);
        computer.Journal.Append(new(seen, 2, "intel", "Smartbombs reported on the Kari gate.", Id: id,
            Delivery: new("gate", 1, "Smartbomb camp ahead", 7, "Demo Pilot", "Kari", seen,
                seen.AddMinutes(2), seen.AddMinutes(5), AwayAlerts.Gate, Source: "zKill")));
        using var unpaired = await client.GetAsync($"/api/event/{id:N}", stop.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);
        var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Phone")!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session);

        using var historical = JsonDocument.Parse(await client.GetStringAsync($"/api/event/{id:N}", stop.Token));
        Assert.Equal("Smartbomb camp ahead", historical.RootElement.GetProperty("Title").GetString());
        Assert.Equal("Kari", historical.RootElement.GetProperty("Place").GetString());
        Assert.Equal(seen, historical.RootElement.GetProperty("At").GetDateTime());
        using var missing = await client.GetAsync($"/api/event/{Guid.NewGuid():D}", stop.Token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task PairedDeviceCannotReadAssistantEndpoints()
    {
        using var services = CreateServices();
        using var server = new WebUiServer(services.GetRequiredService<BoardComputer>(), NullLogger<WebUiServer>.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var available = new TcpListener(IPAddress.Loopback, 0);
        available.Start();
        var port = ((IPEndPoint)available.LocalEndpoint).Port;
        available.Stop();
        try
        {
            await server.UpdateListenerAsync(true, port, stop.Token);
            var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Demo phone")!;
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session);
            foreach (var path in new[] { "board", "receipts", "ask/relist/42/1", "ask/haul" })
            {
                using var response = await client.GetAsync($"/api/assistant/{path}", stop.Token);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }
            using var events = await Connect(client, session, stop.Token);
            using var stream = new StreamReader(await events.Content.ReadAsStreamAsync(stop.Token));
            Assert.Equal("retry: 3000", await stream.ReadLineAsync(stop.Token));
            Assert.Equal("", await stream.ReadLineAsync(stop.Token));
            Assert.Equal("event: status", await stream.ReadLineAsync(stop.Token));
        }
        finally { await server.StopAppAsync(); }
    }

    [Fact]
    public void OnlyTheTailscaleInterfaceCanSupplyTailnetAddresses()
    {
        Assert.Null(WebUiServer.AddressKind(IPAddress.Parse("100.64.0.10"), false));
        Assert.Equal("Tailscale", WebUiServer.AddressKind(IPAddress.Parse("100.64.0.10"), true));
        Assert.Null(WebUiServer.AddressKind(IPAddress.Parse("192.168.1.10"), true));
        Assert.Equal("local network", WebUiServer.AddressKind(IPAddress.Parse("192.168.1.10"), false));
    }

    [Fact]
    public void LinuxTailscaleInterfaceSuppliesTheAddressForBinding()
    {
        var ip = IPAddress.Parse("100.64.0.10");
        Assert.Equal("Tailscale", WebUiServer.AddressKind(ip, WebUiServer.IsTailscaleInterface("tailscale0", "tailscale0")));
        Assert.Null(WebUiServer.AddressKind(ip, WebUiServer.IsTailscaleInterface("eth0", "eth0")));
    }

    [Fact]
    public void PairingPrefersLanAdaptersOverVirtualAdaptersInAnyDiscoveryOrder()
    {
        const string lan = "local network";
        var adapters = new (IPAddress Address, string Kind, string Name, string Description, bool HasGateway)[]
        {
            (IPAddress.Parse("172.16.0.3"), lan, "vEthernet (Default Switch)", "", true),
            (IPAddress.Parse("10.0.0.2"), lan, "Ethernet 2", "Hyper-V Virtual Ethernet Adapter", true),
            (IPAddress.Parse("10.0.0.3"), lan, "DockerNAT", "", true),
            (IPAddress.Parse("10.0.0.4"), lan, "WSL", "", true),
            (IPAddress.Parse("10.1.0.1"), lan, "Ethernet", "", false),
            (IPAddress.Parse("192.168.1.5"), lan, "Wi-Fi", "", true),
            (IPAddress.Parse("172.22.1.5"), lan, "Ethernet 3", "", true),
            (IPAddress.Parse("100.64.0.10"), "Tailscale", "Tailscale", "Tailscale Tunnel", false),
        };

        var ordered = WebUiServer.OrderAddresses(8790, adapters);
        Assert.Equal(ordered.ToArray(), WebUiServer.OrderAddresses(8790, adapters.Reverse()).ToArray());
        Assert.Equal(("http://172.22.1.5:8790", lan), ordered.First(a => a.Kind == lan));
        Assert.Equal(("http://100.64.0.10:8790", "Tailscale"), Assert.Single(ordered, a => a.Kind == "Tailscale"));
        Assert.Equal(("http://10.1.0.1:8790", lan), WebUiServer.OrderAddresses(8790, adapters.Take(5))[0]);
    }

    [Fact]
    public async Task UserspaceTailscaleAddressPairsThroughLoopbackOnlyWhileEnabled()
    {
        using var services = CreateServices();
        var board = services.GetRequiredService<BoardComputer>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var available = new TcpListener(IPAddress.Loopback, 0);
        available.Start();
        var port = ((IPEndPoint)available.LocalEndpoint).Port;
        available.Stop();
        var tailnetIp = IPAddress.Parse("100.90.247.76");
        var loopbackUrl = $"http://127.0.0.1:{port}";
        var tailnetUrl = $"http://{tailnetIp}:{port}";
        var probes = 0;
        board.Settings.Freeze(new ComputerConfig { WebUi = true, WebUiPort = port });
        using var server = new WebUiServer(board, NullLogger<WebUiServer>.Instance)
        {
            Discover = _ => [],
            DetectServe = (_, _) => Task.FromResult<TailscaleServe?>(null),
            DiscoverUserspaceTailscale = () => { probes++; return tailnetIp; }
        };
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(loopbackUrl) };
        try
        {
            await server.UpdateListenerAsync(true, port, stop.Token);
            Assert.Equal(0, probes);
            Assert.Equal(HttpStatusCode.Forbidden, await RequestTailnetPage());

            board.Configure(c => c.WebUiTailscale = true);
            await server.UpdateListenerAsync(true, port, stop.Token, tailscale: true);
            Assert.Equal(1, probes);
            Assert.Equal((tailnetUrl, "Tailscale"), Assert.Single(server.CurrentListener!.PhoneAddresses));
            var pairing = await server.PairPhoneAsync(stop.Token);
            Assert.True(pairing.HasPhoneAddress);
            Assert.Equal([tailnetUrl, loopbackUrl], pairing.Urls);
            Assert.Empty(pairing.FailedAddresses);
            Assert.Equal(HttpStatusCode.OK, await RequestTailnetPage());

            board.Configure(c => c.WebUiTailscale = false);
            Assert.Equal(HttpStatusCode.Forbidden, await RequestTailnetPage());
            await server.UpdateListenerAsync(true, port, stop.Token);
            Assert.Equal(1, probes);
            Assert.Empty(server.CurrentListener!.PhoneAddresses);
        }
        finally { await server.StopAppAsync(); }

        async Task<HttpStatusCode> RequestTailnetPage()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Host = $"{tailnetIp}:{port}";
            using var response = await client.SendAsync(request, stop.Token);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task FailedPhoneAddressIsRetriedWithoutClosingLoopbackAndScopeControlsBinds()
    {
        using var services = CreateServices();
        var board = services.GetRequiredService<BoardComputer>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        using var loopback = new TcpListener(IPAddress.Loopback, 0);
        using var tailnet = new TcpListener(IPAddress.Loopback, 0);
        loopback.Start();
        tailnet.Start();
        var port = ((IPEndPoint)loopback.LocalEndpoint).Port;
        var lanUrl = $"http://{occupied.LocalEndpoint}";
        var tailnetUrl = $"http://{tailnet.LocalEndpoint}";
        loopback.Stop();
        tailnet.Stop();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        board.Settings.Freeze(new ComputerConfig { WebUiPort = port });
        using var server = new WebUiServer(board, NullLogger<WebUiServer>.Instance)
        {
            Clock = clock,
            Discover = _ => [(lanUrl, "local network"), (tailnetUrl, "Tailscale")],
            DetectServe = (_, _) => Task.FromResult<TailscaleServe?>(null),
            DiscoverUserspaceTailscale = () => throw new InvalidOperationException("The Tailscale interface supplies an address.")
        };
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        try
        {
            var pairing = server.PairPhoneAsync(stop.Token);
            Assert.True(board.Config.WebUi);
            Assert.False(pairing.IsCompleted);
            await server.UpdateListenerAsync(true, port, stop.Token);
            Assert.Empty(server.CurrentListener!.PhoneAddresses);
            Assert.Contains(new Uri(lanUrl).Authority, server.Problem);
            var local = await pairing;
            Assert.False(local.HasPhoneAddress);
            Assert.Equal([$"http://127.0.0.1:{port}"], local.Urls);
            Assert.Equal([lanUrl], local.FailedAddresses);
            var session = WebUiAccess.Pair(local.Pin, "Demo phone", time: clock)!;
            Assert.NotNull(session);
            Assert.Null(WebUiAccess.Pair(local.Pin, "Second phone", time: clock));
            using var events = await Connect(client, session, stop.Token);
            using var stream = new StreamReader(await events.Content.ReadAsStreamAsync(stop.Token));
            await ReadEvent(stream, "status", stop.Token);

            occupied.Stop();
            clock.Advance(TimeSpan.FromSeconds(16));
            await server.UpdateListenerAsync(true, port, stop.Token);
            Assert.Equal("local network", Assert.Single(server.CurrentListener!.PhoneAddresses).Kind);
            Assert.Null(server.Problem);
            var first = await server.PairPhoneAsync(stop.Token);
            var second = await server.PairPhoneAsync(stop.Token);
            Assert.True(second.HasPhoneAddress);
            Assert.Equal([lanUrl, $"http://127.0.0.1:{port}"], second.Urls);
            Assert.Empty(second.FailedAddresses);
            Assert.NotEqual(first.Pin, second.Pin);
            Assert.False(WebUiAccess.IsCurrentPin(first.Pin));
            Assert.True(WebUiAccess.IsCurrentPin(second.Pin));
            await ReadEvent(stream, "status", stop.Token);

            await server.UpdateListenerAsync(true, port, stop.Token, tailscale: true);
            Assert.Equal("Tailscale", Assert.Single(server.CurrentListener!.PhoneAddresses).Kind);
            using var actual = await client.GetAsync(tailnetUrl, stop.Token);
            Assert.Equal(HttpStatusCode.OK, actual.StatusCode);
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(lanUrl, stop.Token));
        }
        finally { await server.StopAppAsync(); }
    }

    [Fact]
    public async Task PairPhoneDoesNotIssueAPinWithoutABoundAddress()
    {
        using var services = CreateServices();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var board = services.GetRequiredService<BoardComputer>();
        board.Settings.Freeze(new ComputerConfig { WebUiPort = port });
        using var server = new WebUiServer(board, NullLogger<WebUiServer>.Instance) { Discover = _ => [] };
        var oldPin = WebUiAccess.NewPin();
        try
        {
            var pairing = server.PairPhoneAsync(stop.Token);
            await server.UpdateListenerAsync(true, port, stop.Token);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pairing);
            Assert.Contains($"127.0.0.1:{port}", error.Message);
            Assert.True(WebUiAccess.IsCurrentPin(oldPin));
        }
        finally { await server.StopAppAsync(); }
    }

    [Fact]
    public async Task OpenStreamEndsAtTheAbsoluteDeadline()
    {
        using var services = CreateServices();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var server = new WebUiServer(services.GetRequiredService<BoardComputer>(), NullLogger<WebUiServer>.Instance) { Clock = clock };
        await using var app = CreateStreamApp(server);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Demo phone", time: clock)!;
        // Keep the session active so the absolute limit arrives before the idle deadline.
        for (var i = 0; i < 9; i++)
        {
            clock.Advance(TimeSpan.FromDays(19));
            Assert.True(WebUiAccess.Valid(session, clock));
        }
        using var response = await Connect(client, session, stop.Token);
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(stop.Token));
        await ReadEvent(stream, "status", stop.Token);

        clock.Advance(TimeSpan.FromDays(9));
        await stream.ReadToEndAsync(stop.Token);
    }

    private ServiceProvider CreateServices()
    {
        var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true
        });
        b.Configuration["DataPath"] = _folder;
        b.Configuration["EveSso:TokenFile"] = Path.Combine(_folder, "tokens.bin");
        b.Configuration["Computer:DataPath"] = _folder;
        b.AddEveCore().AddBoardComputerEngine("desktop", exitIfPassive: false);
        b.Services.AddSingleton(sp => new TokenStore(sp.GetRequiredService<SsoOptions>(), null));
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
