using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// API call needs the pairing token (a cookie after opening the pairing link once); the token is
/// random, kept in the data folder, and can be renewed from the tray.
/// </summary>
public sealed class WebUiServer : BackgroundService
{
    private readonly BoardComputer _computer;
    private readonly IServiceProvider _services;
    private readonly ILogger<WebUiServer> _logger;
    private WebApplication? _app;
    private (bool On, int Port, string Addresses) _running;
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

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var c = _computer.Config;
                var port = Math.Clamp(c.WebUiPort, 1024, 65535);
                var want = (c.WebUi && _computer.Summary.Active, port, string.Join(",", Addresses(port).Select(a => a.Url)));
                if (want != _running)
                {
                    await StopAppAsync();
                    // Only remember the state once it worked: a failed bind is retried next round
                    if (!want.Item1 || await StartAppAsync(want.Item2, stop))
                        _running = want;
                }
                await Task.Delay(TimeSpan.FromSeconds(3), stop);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            await StopAppAsync();
        }
    }

    private async Task StopAppAsync()
    {
        if (_app is null) return;
        try { await _app.StopAsync(TimeSpan.FromSeconds(3)); } catch (Exception ex) { _logger.LogDebug(ex, "Web UI stop"); }
        await _app.DisposeAsync();
        _app = null;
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
        try
        {
            _tools ??= new ToolInvoker(_services);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                // Only this PC and the home-network / Tailscale addresses: never every interface
                k.Listen(IPAddress.Loopback, port);
                foreach (var (url, _) in Addresses(port))
                    if (IPAddress.Parse(new Uri(url).Host) is var ip && Bindable(ip, port))
                        k.Listen(ip, port);
                k.Limits.MaxRequestBodySize = 64 * 1024;
                k.Limits.MaxConcurrentConnections = 64;
            });
            var app = builder.Build();
            Map(app);
            await app.StartAsync(stop);
            _app = app;
            Problem = null;
            _logger.LogInformation("Web control center on port {Port}", port);
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
        {
            Problem = $"Could not open port {port}: {ex.Message}";
            _logger.LogWarning(ex, "Web UI failed to start");
            return false;
        }
    }

    // ---- HTTP ----

    private const string Cookie = "evebc";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    /// <summary>A live device session, from the cookie or an "Authorization: Bearer" header.</summary>
    internal static bool Authorized(HttpContext http, Func<string?, bool> valid)
    {
        var given = http.Request.Cookies.TryGetValue(Cookie, out var c) ? c
            : http.Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer ") ? h[7..] : null;
        return valid(given);
    }

    /// <summary>
    /// Requests must be addressed to this server by a name it serves (no DNS rebinding), and
    /// changes must come from its own page: JSON bodies (a cross-site form or no-cors fetch cannot
    /// send that without a CORS preflight, which is never granted) and no foreign Origin.
    /// </summary>
    internal static string? Reject(HttpContext http, IEnumerable<string> hosts)
    {
        var host = http.Request.Host.Host;
        if (!hosts.Contains(host, StringComparer.OrdinalIgnoreCase) && !host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase))
            return "unknown host";
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)) return null;
        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !origin.Equals($"{http.Request.Scheme}://{http.Request.Host}", StringComparison.OrdinalIgnoreCase))
            return "foreign origin";
        var site = http.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site is not ("same-origin" or "none"))
            return "cross-site request";
        if (!(http.Request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            return "JSON required";
        return null;
    }

    private void Map(WebApplication app)
    {
        // Security headers; everything under /api needs the token
        app.Use(async (http, next) =>
        {
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: https://images.evetech.net; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
            var hosts = new[] { "localhost", "127.0.0.1" }.Concat(Addresses(_computer.Config.WebUiPort).Select(a => new Uri(a.Url).Host));
            if (Reject(http, hosts) is { } why)
            {
                http.Response.StatusCode = 403;
                await http.Response.WriteAsync(why);
                return;
            }
            if (http.Request.Path.StartsWithSegments("/api") && !http.Request.Path.StartsWithSegments("/api/pair") && !Authorized(http, WebUiAccess.Valid))
            {
                http.Response.StatusCode = 401;
                return;
            }
            try
            {
                await next();
            }
            catch (JsonException) when (!http.Response.HasStarted)
            {
                http.Response.StatusCode = 400; // a malformed body is the caller's mistake, not a server error
                await http.Response.WriteAsync("malformed JSON");
            }
        });

        app.MapPost("/api/pair", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var code = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
            if (WebUiAccess.Pair(code, WebUiAccess.DeviceLabel(http.Request.Headers.UserAgent)) is not { } session)
            {
                await Task.Delay(1500); // slow guessing down
                return Results.Unauthorized();
            }
            // The cookie holds this device's own session, never the pairing code
            http.Response.Cookies.Append(Cookie, session, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, MaxAge = TimeSpan.FromDays(180), IsEssential = true });
            _logger.LogInformation("Web control center: a device paired ({Device})", WebUiAccess.DeviceLabel(http.Request.Headers.UserAgent));
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/status", () => Results.Json(new
        {
            summary = new { _computer.Summary.Active, _computer.Summary.Character, _computer.Summary.Online, _computer.Summary.System, _computer.Summary.KillsSeen, _computer.Summary.Setup },
            muted = !_computer.Config.Voice,
            status = _computer.Status()
        }, Json));

        app.MapGet("/api/alerts", (int? count) => Results.Json(_computer.Recent(Math.Clamp(count ?? 100, 1, 500)), Json));

        app.MapGet("/api/config", () => Results.Json(ConfigForPage(), Json));
        app.MapPost("/api/config", async (HttpContext http) =>
        {
            var patch = await JsonSerializer.DeserializeAsync<JsonObject>(http.Request.Body) ?? [];
            ApplyConfig(patch);
            return Results.Json(ConfigForPage(), Json);
        });

        app.MapPost("/api/say", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            if (body.TryGetProperty("text", out var t) && t.GetString() is { Length: > 0 } text)
                _computer.Say(text.Length > 300 ? text[..300] : text);
            return Results.Ok();
        });
        app.MapPost("/api/mute", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var on = body.TryGetProperty("muted", out var m) && m.GetBoolean();
            _computer.Configure(c => c.Voice = !on);
            return Results.Ok(new { muted = on });
        });

        // The fight (flight assistant): live state, and the pilot pinning HP or the repairer
        app.MapGet("/api/fight", () => Results.Json(_computer.FightSnapshot(), Json));
        app.MapPost("/api/fight/anchor", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var layer = body.TryGetProperty("layer", out var l) ? l.GetString() : null;
            if (!body.TryGetProperty("pct", out var p) || p.ValueKind != JsonValueKind.Number || layer is not ("shield" or "armor" or "hull"))
                return Results.BadRequest(new { error = "layer (shield/armor/hull) and pct (0-100) are required" });
            var f = Math.Clamp(p.GetDouble(), 0, 100) / 100;
            _computer.FightAnchor(layer == "shield" ? f : null, layer == "armor" ? f : null, layer == "hull" ? f : null, $"pilot set {layer} {p.GetDouble():0} (phone)");
            return Results.Json(_computer.FightSnapshot(), Json);
        });
        app.MapPost("/api/fight/repairer", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            _computer.FightRepairer(body.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True);
            return Results.Json(_computer.FightSnapshot(), Json);
        });

        app.MapPost("/api/mission", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            string? S(string k) => body.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (S("name") is not { Length: > 0 } name)
            {
                _computer.FightMission("", null);
                return Results.Json(new { cleared = true }, Json);
            }
            var level = body.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.Number ? lv.GetInt32() : 0;
            try
            {
                var sp = _services;
                var plan = await Tools.MissionTools.FetchAsync(sp.GetRequiredService<IHttpClientFactory>(), name, level, S("faction"), http.RequestAborted);
                var analysis = await Tools.MissionTools.AnalyzeAsync(plan, sp.GetRequiredService<Dogma.DogmaService>(), sp.GetRequiredService<Sde.SdeService>(),
                    sp.GetRequiredService<Services.CharacterDataService>(), null, http.RequestAborted);
                _computer.FightMission(plan.Title, plan.Waves.Select(w => new FightState.MissionWave(w.Title,
                    w.Rows.FirstOrDefault(r => r.Trigger is not null) is { } trig ? string.Join("|", Tools.MissionTools.Variants(trig.Name)) : null,
                    string.Join(", ", w.Rows.Select(r => $"{r.Count} {r.Name}")))).ToList());
                return Results.Text(JsonSerializer.Serialize(analysis, Tools.ToolRunner.OutputOptions), "application/json");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapGet("/api/threats", () => Results.Json(_computer.ThreatSnapshot(), Json));

        app.MapGet("/api/tools", () => Results.Json(_tools!.Tools.Values.Select(t => new { t.Name, t.Description, t.Action, t.Params }), Json));
        app.MapPost("/api/tool/{name}", async (string name, HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var args = body.TryGetProperty("args", out var a) ? a : default;
            var confirmed = body.TryGetProperty("confirm", out var cf) && cf.ValueKind == JsonValueKind.True;
            if (!await _toolGate.WaitAsync(TimeSpan.FromSeconds(30), http.RequestAborted))
                return Results.Json(new { error = "busy: other tool calls are still running" }, statusCode: 429);
            try
            {
                var text = await _tools!.InvokeAsync(name, args, confirmed, http.RequestAborted);
                return Results.Text(text, text.StartsWith('{') || text.StartsWith('[') ? "application/json" : "text/plain");
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            finally
            {
                _toolGate.Release();
            }
        });

        // Live: alerts as they happen, status every 10 s (Server-Sent Events)
        app.MapGet("/api/events", async (HttpContext http) =>
        {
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
            try
            {
                var ct = http.RequestAborted;
                using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
                var ticking = Task.Run(async () =>
                {
                    var n = 0;
                    while (await tick.WaitForNextTickAsync(ct))
                    {
                        // Fight state every second while fighting; status every 10 seconds
                        if (_computer.Fight.Active(DateTime.UtcNow))
                            queue.Writer.TryWrite("event: fight\ndata: " + JsonSerializer.Serialize(_computer.FightSnapshot(), Json) + "\n\n");
                        if (n++ % 10 == 0)
                            queue.Writer.TryWrite("event: status\ndata: " + JsonSerializer.Serialize(new { _computer.Summary.Character, _computer.Summary.Online, _computer.Summary.System, muted = !_computer.Config.Voice }, Json) + "\n\n");
                    }
                }, ct);
                await http.Response.WriteAsync("retry: 3000\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
                await foreach (var msg in queue.Reader.ReadAllAsync(ct))
                {
                    await http.Response.WriteAsync(msg, ct);
                    await http.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                _computer.AlertRaised -= OnAlert;
                _computer.ConfigChanged -= OnConfig;
                Interlocked.Decrement(ref _streams);
            }
        });

        // The page itself (embedded files)
        app.MapGet("/{**path}", (string? path) =>
        {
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

    // ---- settings ----

    private JsonObject ConfigForPage()
    {
        var all = JsonSerializer.SerializeToNode(_computer.Config, Json)!.AsObject();
        var node = new JsonObject();
        foreach (var key in WebEditable)
            node[key] = all[key]?.DeepClone();
        node["_web"] = new JsonObject
        {
            ["push"] = string.IsNullOrEmpty(_computer.Config.PushUrl) ? "not set" : "set (change it in the board computer window)",
            ["hue"] = string.IsNullOrEmpty(_computer.Config.HueKey) ? "not paired" : "paired",
            ["addresses"] = new JsonArray(Addresses(_computer.Config.WebUiPort).Select(a => (JsonNode)new JsonObject { ["url"] = a.Url, ["kind"] = a.Kind }).ToArray()),
            ["voices"] = JsonSerializer.SerializeToNode(BoardComputer.WindowsVoiceNames()),
            ["modes"] = JsonSerializer.SerializeToNode(EventRule.Modes),
            ["events"] = new JsonArray(EventRule.Kinds.Select(k => (JsonNode)new JsonObject
            {
                ["kind"] = k.Kind, ["label"] = k.Label, ["mode"] = EventRule.ModeOf(_computer.Config.Events.GetValueOrDefault(k.Kind))
            }).ToArray()),
            ["problem"] = Problem
        };
        return node;
    }

    /// <summary>Apply the page's changes (property names as in computer.json); unknown keys are ignored.</summary>
    internal void ApplyConfig(JsonObject patch)
    {
        _computer.Configure(c => ApplyTo(c, patch));
    }

    /// <summary>
    /// What the web page may change. Anything that runs programs, loads code, sends data
    /// elsewhere or changes access (Piper path, optional modules, push URL, Hue bridge, the web
    /// server itself, voice-command hotkey, followed character) stays in the tray window.
    /// </summary>
    internal static readonly string[] WebEditable =
    [
        "Enabled", "Killfeed", "ChatIntel", "CombatAlerts", "SystemReports", "Watchers", "DangerBaseline", "ClipboardIntel",
        "Radius", "IntelChannels", "Voice", "Chimes", "DuckEve", "SpeakPriority", "VoiceEngine", "VoiceName", "VoiceRate",
        "Volume", "DuckLevel", "Notifications", "PushIdleMinutes", "ContractWatch", "ContractMinDiscount", "ContractMaxPrice", "ContractJumps"
    ];

    internal static void ApplyTo(ComputerConfig c, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (key == "_events" && value is JsonObject modes)
            {
                // Alert types by mode name, as in the tray window
                foreach (var (kind, mode) in modes)
                    if (EventRule.Kinds.Any(k => k.Kind == kind) && mode?.GetValue<string>() is { } m && EventRule.Modes.Contains(m))
                    {
                        if (EventRule.FromMode(m) is { } rule) c.Events[kind] = rule;
                        else c.Events.Remove(kind);
                    }
                continue;
            }
            if (!WebEditable.Contains(key) || typeof(ComputerConfig).GetProperty(key) is not { CanWrite: true } prop) continue;
            try
            {
                prop.SetValue(c, value.Deserialize(prop.PropertyType, Json));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NotSupportedException)
            {
                // a value of the wrong type: ignore that field
            }
        }
        // Keep every number in its range, and the voice engine to the known ones
        c.Radius = Math.Clamp(c.Radius, 0, 30);
        c.SpeakPriority = Math.Clamp(c.SpeakPriority, 0, 2);
        c.VoiceRate = Math.Clamp(c.VoiceRate, -10, 10);
        c.Volume = Math.Clamp(c.Volume, 0.05, 1);
        c.DuckLevel = Math.Clamp(c.DuckLevel, 0, 1);
        c.PushIdleMinutes = Math.Clamp(c.PushIdleMinutes, 0, 120);
        c.ContractMinDiscount = Math.Clamp(c.ContractMinDiscount, 0, 95);
        c.ContractJumps = Math.Clamp(c.ContractJumps, 0, 30);
        if (c.VoiceEngine is not ("windows" or "piper")) c.VoiceEngine = "windows";
        if (c.IntelChannels.Count > 20) c.IntelChannels = c.IntelChannels.Take(20).ToList();
    }
}
