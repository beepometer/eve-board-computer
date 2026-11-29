using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.WebUi;

/// <summary>
/// The web control center: a dashboard for phones and other screens on the pilot's own network.
/// Runs in the active board computer (tray or --computer), never in Claude's MCP instance. Every
/// API call needs a device session, obtained by pairing with the PIN from the tray.
/// </summary>
public sealed class WebUiServer : BackgroundService
{
    private readonly BoardComputer _computer;
    private readonly IServiceProvider _services;
    private readonly ILogger<WebUiServer> _logger;
    private WebApplication? _app;
    private (int Port, string Addresses)? _running;
    private ToolInvoker? _tools;

    public WebUiServer(BoardComputer computer, IServiceProvider services, ILogger<WebUiServer> logger)
    {
        _computer = computer;
        _services = services;
        _logger = logger;
    }

    private readonly SemaphoreSlim _toolGate = new(3);
    private int _streams;

    private static (int Port, List<(string, string)> List)? _addresses;

    static WebUiServer()
    {
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => _addresses = null;
    }

    /// <summary>Addresses the page is reachable at (local network first, then Tailscale); cached until the network changes.</summary>
    public static List<(string Url, string Kind)> Addresses(int port)
    {
        if (_addresses is { } a && a.Port == port) return a.List;
        var fresh = ScanAddresses(port);
        _addresses = (port, fresh);
        return fresh;
    }

    private static List<(string Url, string Kind)> ScanAddresses(int port)
    {
        var list = new List<(string, string)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            foreach (var a in nic.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var b = a.Address.GetAddressBytes();
                var kind = b[0] == 100 && b[1] is >= 64 and < 128 ? "Tailscale"
                    : b[0] == 192 && b[1] == 168 || b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32 ? "local network" : null;
                if (kind is not null) list.Add(($"http://{a.Address}:{port}", kind));
            }
        return list.OrderBy(x => x.Item2 == "Tailscale").ToList();
    }

    public string? Problem { get; private set; }

    internal sealed record Listener(int Port, IReadOnlyList<(string Url, string Kind)> PhoneAddresses);
    private volatile Listener? _listener;
    internal Listener? CurrentListener => _listener;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var c = _computer.Config;
                var port = Math.Clamp(c.WebUiPort, 1024, 65535);
                await UpdateListenerAsync(c.WebUi && _computer.Summary.Active, port, stop);
                await Task.Delay(TimeSpan.FromSeconds(3), stop);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            await StopAppAsync();
        }
    }

    internal async Task UpdateListenerAsync(bool enabled, int port, CancellationToken stop)
    {
        if (!enabled)
        {
            await StopAppAsync();
            Problem = null;
            return;
        }

        var wanted = (port, string.Join(",", Addresses(port).Select(a => a.Url)));
        if (_running is { } running && wanted == running) return;
        await StopAppAsync();
        if (await StartAppAsync(port, stop))
            _running = wanted;
    }

    internal async Task StopAppAsync()
    {
        _listener = null;
        _running = null;
        var app = _app;
        _app = null;
        if (app is null) return;
        try { await app.StopAsync(TimeSpan.FromSeconds(3)); } catch (Exception ex) { _logger.LogDebug(ex, "Web UI stop"); }
        await app.DisposeAsync();
    }

    /// <summary>Can this address and port be bound right now? (An address can be listed before it is usable.)</summary>
    private static bool Bindable(IPAddress address, int port)
    {
        try
        {
            var probe = new TcpListener(address, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private async Task<bool> StartAppAsync(int port, CancellationToken stop)
    {
        WebApplication? candidate = null;
        try
        {
            var bindable = Addresses(port).Where(a => Bindable(IPAddress.Parse(new Uri(a.Url).Host), port)).ToArray();
            _tools ??= new ToolInvoker(_services);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                // Only this PC and the home-network / Tailscale addresses: never every interface
                k.Listen(IPAddress.Loopback, port);
                foreach (var address in bindable.Select(a => new Uri(a.Url).Host).Distinct())
                    k.Listen(IPAddress.Parse(address), port);
                k.Limits.MaxRequestBodySize = 64 * 1024;
                k.Limits.MaxConcurrentConnections = 64;
            });
            candidate = builder.Build();
            Map(candidate, port);
            await candidate.StartAsync(stop);
            _app = candidate;
            candidate = null;
            Problem = null;
            _listener = new Listener(port, bindable);
            _logger.LogInformation("Web control center on port {Port}", port);
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
        {
            Problem = $"Could not open port {port}: {ex.Message}";
            _logger.LogWarning(ex, "Web UI failed to start");
            return false;
        }
        finally
        {
            if (candidate is not null) await candidate.DisposeAsync();
        }
    }

    // ---- HTTP ----

    private static readonly JsonSerializerOptions Json = WebUiEndpoints.Json;

    /// <summary>Every endpoint: the areas live in WebUiEndpoints.*.cs; the live stream and the page itself here.</summary>
    private void Map(WebApplication app, int port)
    {
        // Security headers and device session checks
        app.UseWebUiGuard(() => new[] { "localhost", "127.0.0.1" }.Concat(Addresses(port).Select(a => new Uri(a.Url).Host)));
        app.MapPairingEndpoints(_logger);
        app.MapConfigEndpoints(_computer, () => Problem);
        app.MapIntelEndpoints(_computer, _services.GetRequiredService<Services.MissionService>());
        app.MapFightEndpoints(_computer);
        app.MapToolEndpoints(_tools!, _toolGate);

        MapEvents(app);
        MapPage(app);
    }

    // Live alerts and status (Server-Sent Events).
    internal void MapEvents(WebApplication app)
    {
        app.MapGet("/api/events", async (HttpContext http) =>
        {
            if (WebUiAccess.StreamLifetime(WebUiEndpoints.SessionSecret(http)) is not { } session)
            {
                http.Response.StatusCode = 401;
                return;
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, session, app.Lifetime.ApplicationStopping);
            var ct = lifetime.Token;
            if (Interlocked.Increment(ref _streams) > 8)
            {
                Interlocked.Decrement(ref _streams);
                http.Response.StatusCode = 429;
                return;
            }
            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            var queue = Channel.CreateBounded<string>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest });
            void OnAlert(Alert a) => queue.Writer.TryWrite("event: alert\ndata: " + JsonSerializer.Serialize(a, Json) + "\n\n");
            void OnConfig() => queue.Writer.TryWrite("event: config\ndata: {}\n\n");
            _computer.AlertRaised += OnAlert;
            _computer.ConfigChanged += OnConfig;
            var ticking = TickAsync();
            try
            {
                await http.Response.WriteAsync("retry: 3000\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
                await foreach (var msg in queue.Reader.ReadAllAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    await http.Response.WriteAsync(msg, ct);
                    await http.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                _computer.AlertRaised -= OnAlert;
                _computer.ConfigChanged -= OnConfig;
                Interlocked.Decrement(ref _streams);
                await lifetime.CancelAsync();
                await ticking;
            }

            async Task TickAsync()
            {
                try
                {
                    using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
                    var n = 0;
                    var wasFighting = SendFight(includeIdle: true);
                    while (await tick.WaitForNextTickAsync(ct))
                    {
                        wasFighting = SendFight(includeIdle: wasFighting);
                        if (n++ % 10 == 0)
                            queue.Writer.TryWrite("event: status\ndata: " + JsonSerializer.Serialize(WebUiEndpoints.StatusForPage(_computer), Json) + "\n\n");
                    }

                    bool SendFight(bool includeIdle)
                    {
                        var (active, snapshot) = _computer.SharedFightSnapshot(includeIdle);
                        if (snapshot is not null) queue.Writer.TryWrite("event: fight\ndata: " + snapshot + "\n\n");
                        return active;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                finally { queue.Writer.TryComplete(); }
            }
        });
    }

    /// <summary>The page itself (embedded files); also served by the screenshot demo (<see cref="WebUiDemo"/>).</summary>
    internal static void MapPage(WebApplication app)
    {
        app.MapGet("/{**path}", (string? path) =>
        {
            if (path is "api" || path?.StartsWith("api/", StringComparison.OrdinalIgnoreCase) == true)
                return Results.NotFound();
            var file = string.IsNullOrEmpty(path) || !path.Contains('.') ? "index.html" : path;
            var stream = typeof(WebUiServer).Assembly.GetManifestResourceStream("webui/" + file)
                         ?? typeof(WebUiServer).Assembly.GetManifestResourceStream("webui/" + file.Replace('/', '\\'));
            if (stream is null) return Results.NotFound();
            var type = Path.GetExtension(file) switch
            {
                ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8",
                ".svg" => "image/svg+xml", ".png" => "image/png", ".webmanifest" => "application/manifest+json", _ => "application/octet-stream"
            };
            return Results.Stream(stream, type);
        });
    }
}
