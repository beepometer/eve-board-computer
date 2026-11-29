using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using EveBoardComputer.Computer;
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
    public async Task RevokingADeviceClosesItsOpenStreamAndKeepsTheOtherConnected()
    {
        using var services = CreateServices();
        var server = new WebUiServer(services.GetRequiredService<BoardComputer>(), services, NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var first = WebUiAccess.Pair(WebUiAccess.NewCode(), "First")!;
        var second = WebUiAccess.Pair(WebUiAccess.NewCode(), "Second")!;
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
        Assert.True(status.RootElement.TryGetProperty("Setup", out _));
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
    public async Task FightStreamSendsTheCurrentFightThenIdleThenTheNextFight()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var services = CreateServices(clock);
        var computer = services.GetRequiredService<BoardComputer>();
        var server = new WebUiServer(computer, services, NullLogger<WebUiServer>.Instance);
        await using var app = CreateStreamApp(server);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var session = WebUiAccess.Pair(WebUiAccess.NewCode(), "Phone")!;
        FeedFight();
        await app.StartAsync(stop.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await Connect(client, session, stop.Token);
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(stop.Token));

        Assert.True(await ReadActive());
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await ReadActive());
        FeedFight();
        Assert.True(await ReadActive());

        void FeedFight()
        {
            var now = clock.GetUtcNow().UtcDateTime;
            computer.Fight.Feed($"[ {now:yyyy.MM.dd HH:mm:ss} ] (combat) 20 from Corpii Herald - Hits", now);
        }

        async Task<bool> ReadActive()
        {
            using var doc = JsonDocument.Parse(await ReadEvent(stream, "fight", stop.Token));
            return doc.RootElement.GetProperty("active").GetBoolean();
        }
    }

    [Fact]
    public async Task ListenerRestartsWhenAnOccupiedPortChangeIsReverted()
    {
        using var services = CreateServices();
        using var server = new WebUiServer(services.GetRequiredService<BoardComputer>(), services, NullLogger<WebUiServer>.Instance);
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

    private ServiceProvider CreateServices(TimeProvider? time = null)
    {
        var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true
        });
        b.Configuration["DataPath"] = _folder;
        b.Configuration["Computer:DataPath"] = _folder;
        b.AddEveCore().AddBoardComputerEngine("tray", exitIfPassive: false);
        if (time is not null) b.Services.AddSingleton(time);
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
