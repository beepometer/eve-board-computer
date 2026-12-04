using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.WebUi;

/// <summary>
/// The web control center: a dashboard for phones and other screens on the pilot's own network.
/// Runs in the active board computer (desktop or --computer), never in the MCP process. Every
/// API call needs a device session, obtained by pairing with a PIN issued by the engine.
/// </summary>
public sealed class WebUiServer : BackgroundService
{
    private readonly BoardComputer _computer;
    private readonly ILogger<WebUiServer> _logger;
    private readonly CancellationToken _applicationStopping;
    private bool _enabled;
    private readonly Dictionary<Uri, WebApplication> _apps = [];
    private readonly Dictionary<Uri, (DateTimeOffset RetryAt, string Error)> _failed = [];
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    internal Func<int, List<(string Url, string Kind)>> Discover { get; init; } = Addresses;
    internal Func<IPAddress?> DiscoverUserspaceTailscale { get; init; } = TailscaleIp.Find;

    internal Func<int, CancellationToken, Task<TailscaleServe?>> DetectServe { get; init; } = TailscaleServe.DetectAsync;
    internal Func<string[], CancellationToken, Task<string?>> RunServeCommand { get; init; } = TailscaleIp.RunCommandAsync;
    private readonly SemaphoreSlim _listenerLock = new(1, 1);
    private (CancellationTokenSource Lifetime, Task<string?> Command)? _ownedServe;
    private DateTimeOffset _nextServeCheck;
    internal TailscaleServe? Serve => _binding?.Listener?.Serve;

    internal async Task<bool> EnableHttpsAsync(CancellationToken stop)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop, _applicationStopping);
        await _listenerLock.WaitAsync(startup.Token).ConfigureAwait(false);
        try
        {
            if (_binding is not { LoopbackBound: true, Tailscale: true, Listener: { } listener } binding
                || !StillEnabled() || (await DetectServe(binding.Port, startup.Token).ConfigureAwait(false))?.Status != TailscaleServe.State.Available)
                return false;

            await StopOwnedServeAsync().ConfigureAwait(false);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            startup.Token.ThrowIfCancellationRequested();
            var lifetime = new CancellationTokenSource();
            // Foreground Serve belongs to the CLI's daemon session and disappears when it disconnects.
            var command = RunServeCommand(["serve", "--https=443", $"http://127.0.0.1:{binding.Port}"], lifetime.Token);
            _ownedServe = (lifetime, command);
            var ready = false;
            try
            {
                while (!command.IsCompleted && StillEnabled())
                {
                    var serve = await DetectServe(binding.Port, startup.Token).ConfigureAwait(false);
                    startup.Token.ThrowIfCancellationRequested();
                    if (serve?.Origin is { } origin && !command.IsCompleted && StillEnabled())
                    {
                        _binding = binding with { Listener = listener with { Serve = serve, PhoneAddresses = [(origin, "Tailscale")] } };
                        _nextServeCheck = Clock.GetUtcNow().AddSeconds(30);
                        ready = true;
                        return true;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(150), startup.Token).ConfigureAwait(false);
                }
                return false;
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return false; }
            finally
            {
                if (!ready) await StopOwnedServeAsync().ConfigureAwait(false);
            }

            bool StillEnabled() => _computer.Config is { WebUi: true, WebUiTailscale: true } c && c.WebUiPort == binding.Port;
        }
        finally { _listenerLock.Release(); }
    }

    public WebUiServer(BoardComputer computer, ILogger<WebUiServer> logger, IHostApplicationLifetime? lifetime = null)
    {
        _computer = computer;
        _logger = logger;
        _applicationStopping = lifetime?.ApplicationStopping ?? default;
        computer.PhoneEventOrigin = EventOrigin;
    }

    private int _streams;

    private static (int Port, List<(string, string)> List)? _addresses;

    static WebUiServer()
    {
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => _addresses = null;
    }

    /// <summary>Interface addresses (local network first, then Tailscale), cached until the network changes.</summary>
    public static List<(string Url, string Kind)> Addresses(int port)
    {
        if (_addresses is { } a && a.Port == port) return a.List;
        var fresh = ScanAddresses(port);
        _addresses = (port, fresh);
        return fresh;
    }

    private string? EventOrigin()
    {
        var config = _computer.Config;
        return config.WebUi && _binding is { Listener.PhoneAddresses.Count: > 0 } binding
            && binding.Port == config.WebUiPort && binding.Tailscale == config.WebUiTailscale
            ? binding.Listener.PhoneAddresses[0].Url : null;
    }

    internal static bool InScope(string kind, bool tailscale) => kind == (tailscale ? "Tailscale" : "local network");

    internal static bool IsTailscaleInterface(string name, string description) => name == "tailscale0"
        || OperatingSystem.IsWindows() && (name.Equals("Tailscale", StringComparison.OrdinalIgnoreCase)
            || description.Equals("Tailscale Tunnel", StringComparison.OrdinalIgnoreCase));

    internal static string? AddressKind(IPAddress address, bool tailscaleInterface)
    {
        if (tailscaleInterface)
            return TailscaleIp.IsInRange(address) ? "Tailscale" : null;
        var b = address.GetAddressBytes();
        return b[0] == 192 && b[1] == 168 || b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32
            ? "local network" : null;
    }

    private static List<(string Url, string Kind)> ScanAddresses(int port)
    {
        var list = new List<(IPAddress Address, string Kind, string Name, string Description, bool HasGateway)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
        {
            var properties = nic.GetIPProperties();
            var hasGateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                && !g.Address.Equals(IPAddress.Any));
            foreach (var a in properties.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var kind = AddressKind(a.Address, IsTailscaleInterface(nic.Name, nic.Description));
                if (kind is not null) list.Add((a.Address, kind, nic.Name, nic.Description, hasGateway));
            }
        }
        return OrderAddresses(port, list);
    }

    internal static List<(string Url, string Kind)> OrderAddresses(int port,
        IEnumerable<(IPAddress Address, string Kind, string Name, string Description, bool HasGateway)> addresses)
        => addresses.OrderBy(a => a.Kind == "Tailscale")
            .ThenBy(a => IsVirtualAdapter(a.Name) || IsVirtualAdapter(a.Description))
            .ThenByDescending(a => a.HasGateway)
            .ThenBy(a => a.Address.ToString(), StringComparer.Ordinal)
            .Select(a => ($"http://{a.Address}:{port}", a.Kind)).ToList();

    private static bool IsVirtualAdapter(string name)
        => name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("WSL", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Docker", StringComparison.OrdinalIgnoreCase);

    public string? Problem => _binding?.Problem;

    internal sealed record Listener(int Port, IReadOnlyList<(string Url, string Kind)> PhoneAddresses, TailscaleServe? Serve = null);
    internal sealed record Pairing(string Pin, string[] Urls, bool HasPhoneAddress, string[] FailedAddresses);
    private sealed record Binding(int Port, bool Tailscale, Listener? Listener, bool LoopbackBound,
        string? Problem, string[] FailedAddresses);
    private volatile Binding? _binding;
    internal Listener? CurrentListener => _binding?.Listener;

    internal async Task<Pairing> PairPhoneAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (!_computer.Config.WebUi) _computer.Configure(c => c.WebUi = true);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var c = _computer.Config;
                if (!c.WebUi) throw new InvalidOperationException("Phone sharing is off.");
                if (_binding is { } binding && binding.Port == c.WebUiPort && binding.Tailscale == c.WebUiTailscale)
                {
                    if (binding.Listener is not { } listener)
                        throw new InvalidOperationException($"Could not open {string.Join(", ", binding.FailedAddresses)}.");
                    var urls = listener.PhoneAddresses.Select(a => a.Url);
                    if (binding.LoopbackBound) urls = urls.Append($"http://127.0.0.1:{listener.Port}");
                    return new(WebUiAccess.NewPin(Clock), urls.ToArray(), listener.PhoneAddresses.Count != 0, binding.FailedAddresses);
                }
                // The background service owns the listeners. Wait for its next bind attempt for these settings.
                await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new InvalidOperationException("Timed out opening the phone dashboard.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var c = _computer.Config;
                var port = Math.Clamp(c.WebUiPort, 1024, 65535);
                await UpdateListenerAsync(c.WebUi && _computer.Summary.Active, port, stop, c.WebUiTailscale);
                await Task.Delay(TimeSpan.FromSeconds(3), stop);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            await StopAppAsync();
        }
    }

    internal async Task UpdateListenerAsync(bool enabled, int port, CancellationToken stop, bool tailscale = false)
    {
        await _listenerLock.WaitAsync(stop);
        try { await UpdateListenerLockedAsync(enabled, port, stop, tailscale); }
        finally { _listenerLock.Release(); }
    }

    private async Task UpdateListenerLockedAsync(bool enabled, int port, CancellationToken stop, bool tailscale)
    {
        if (!enabled)
        {
            await StopAppLockedAsync();
            return;
        }

        if (_binding is { } previous && (previous.Port != port || previous.Tailscale != tailscale))
        {
            _binding = null;
            await StopOwnedServeAsync();
        }
        if (_ownedServe is { Command.IsCompleted: true })
        {
            await StopOwnedServeAsync();
            _nextServeCheck = default;
        }

        if (!_enabled) WebUiAccess.RefreshSessions();
        _enabled = true;
        var candidates = Discover(port).Where(a => InScope(a.Kind, tailscale))
            .DistinctBy(a => a.Url).ToDictionary(a => new Uri(a.Url));
        var loopback = new Uri($"http://127.0.0.1:{port}");
        var wanted = candidates.Keys.Prepend(loopback).ToHashSet();
        foreach (var retired in _apps.Keys.Where(a => !wanted.Contains(a)).ToArray())
        {
            _binding = null;
            var app = _apps[retired];
            _apps.Remove(retired);
            await StopAsync(app);
        }
        foreach (var retired in _failed.Keys.Where(a => !wanted.Contains(a)).ToArray())
            _failed.Remove(retired);

        foreach (var address in wanted)
        {
            if (_apps.ContainsKey(address) || _failed.TryGetValue(address, out var failure) && Clock.GetUtcNow() < failure.RetryAt)
                continue;
            await StartAppAsync(address, stop);
        }
        var bound = candidates.Where(a => _apps.ContainsKey(a.Key)).Select(a => a.Value).ToArray();
        var loopbackBound = _apps.ContainsKey(loopback);
        // Userspace tailscaled forwards to loopback, so its IP is advertised without a separate bind.
        if (tailscale && candidates.Count == 0 && loopbackBound && DiscoverUserspaceTailscale() is { } ip)
            bound = [($"http://{ip}:{port}", "Tailscale")];
        var problem = _failed.Count == 0 ? null : string.Join(Environment.NewLine, _failed.Values.Select(f => f.Error));
        TailscaleServe? serve = null;
        if (tailscale && loopbackBound)
        {
            serve = Serve;
            if (_binding?.LoopbackBound != true || Clock.GetUtcNow() >= _nextServeCheck)
            {
                serve = await DetectServe(port, stop);
                _nextServeCheck = Clock.GetUtcNow().AddSeconds(30);
            }
            if (serve?.Origin is { } origin) bound = [(origin, "Tailscale")];
        }
        _binding = new(port, tailscale, _apps.Count == 0 ? null : new Listener(port, bound, serve), loopbackBound,
            problem, _failed.Keys.Select(a => a.GetLeftPart(UriPartial.Authority)).ToArray());
    }

    internal async Task StopAppAsync()
    {
        await _listenerLock.WaitAsync();
        try { await StopAppLockedAsync(); }
        finally { _listenerLock.Release(); }
    }

    private async Task StopOwnedServeAsync()
    {
        if (_ownedServe is not { } owned) return;
        _ownedServe = null;
        using var lifetime = owned.Lifetime;
        await lifetime.CancelAsync().ConfigureAwait(false);
        await owned.Command.ConfigureAwait(false);
    }

    private async Task StopAppLockedAsync()
    {
        _binding = null;
        await StopOwnedServeAsync();
        foreach (var app in _apps.Values)
            await StopAsync(app);
        _apps.Clear();
        _failed.Clear();
        _enabled = false;
    }

    private async Task StopAsync(WebApplication app)
    {
        try { await app.StopAsync(TimeSpan.FromSeconds(3)); } catch (Exception ex) { _logger.LogDebug(ex, "Web UI stop"); }
        await app.DisposeAsync();
    }

    private async Task StartAppAsync(Uri address, CancellationToken stop)
    {
        WebApplication? candidate = null;
        try
        {
            var ip = IPAddress.Parse(address.Host);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(ip, address.Port);
                k.Limits.MaxRequestBodySize = 64 * 1024;
                k.Limits.MaxConcurrentConnections = 64;
            });
            candidate = builder.Build();
            Map(candidate, ip);
            await candidate.StartAsync(stop);
            _apps.Add(address, candidate);
            _failed.Remove(address);
            candidate = null;
            _logger.LogInformation("Web control center bound on port {Port}", address.Port);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
        {
            _failed[address] = (Clock.GetUtcNow().AddSeconds(15), $"Could not open {address.Authority}: {ex.Message}");
            _logger.LogWarning(ex, "Web UI failed to bind on port {Port}", address.Port);
        }
        finally
        {
            if (candidate is not null) await candidate.DisposeAsync();
        }
    }

    // ---- HTTP ----

    private static readonly JsonSerializerOptions Json = WebUiEndpoints.Json;
    /// <summary>Every endpoint: the areas live in WebUiEndpoints.*.cs; the live stream and the page itself here.</summary>
    private void Map(WebApplication app, IPAddress address)
    {
        // Security headers and device session checks
        var loopback = address.Equals(IPAddress.Loopback);
        var hosts = loopback ? new[] { "localhost", address.ToString() } : [address.ToString()];
        app.UseWebUiGuard(() => hosts, () => loopback && _computer.Config.WebUiTailscale,
            () => loopback && _computer.Config is { WebUi: true, WebUiTailscale: true } ? Serve?.Origin : null);
        app.MapPairingEndpoints(_logger);
        app.MapPhoneEndpoints(_computer);
        app.MapPushEndpoints(_computer.Settings);
        MapEvents(app);
        MapPage(app);
    }

    // Live phone snapshot (Server-Sent Events).
    internal void MapEvents(WebApplication app)
    {
        app.MapGet("/api/events", async (HttpContext http) =>
        {
            var secret = WebUiEndpoints.SessionSecret(http);
            if (WebUiAccess.StreamLifetime(secret, Clock) is not { } session)
            {
                http.Response.StatusCode = 401;
                return;
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, session.Revoked, app.Lifetime.ApplicationStopping);
            await using var expiry = Clock.CreateTimer(_ => lifetime.Cancel(), null, Deadline(session.IdleRemaining), Timeout.InfiniteTimeSpan);
            TimeSpan Deadline(TimeSpan idle)
                => TimeSpan.FromTicks(Math.Clamp((session.ExpiresAt - Clock.GetUtcNow().UtcDateTime).Ticks, 0,
                    Math.Min(idle.Ticks, WebUiAccess.IdleLifetime.Ticks)));
            var ct = lifetime.Token;
            if (Interlocked.Increment(ref _streams) > 8)
            {
                Interlocked.Decrement(ref _streams);
                http.Response.StatusCode = 429;
                return;
            }
            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            try
            {
                await http.Response.WriteAsync("retry: 3000\n\n", ct);
                using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var snapshot = JsonSerializer.Serialize(WebUiEndpoints.StatusForPage(_computer), Json);
                    await http.Response.WriteAsync("event: status\ndata: " + snapshot + "\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                    if (!WebUiAccess.Valid(secret, Clock)) break;
                    expiry.Change(Deadline(WebUiAccess.IdleLifetime), Timeout.InfiniteTimeSpan);
                } while (await tick.WaitForNextTickAsync(ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                Interlocked.Decrement(ref _streams);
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
            var file = string.IsNullOrEmpty(path) ? "index.html" : path;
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
