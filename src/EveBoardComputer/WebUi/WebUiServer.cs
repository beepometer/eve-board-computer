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
    private (bool On, int Port) _running;
    private ToolInvoker? _tools;

    public WebUiServer(BoardComputer computer, IServiceProvider services, ILogger<WebUiServer> logger)
    {
        _computer = computer;
        _services = services;
        _logger = logger;
    }

    public static string TokenPath => Path.Combine(DataPaths.Root, "webui-token.txt");

    /// <summary>The pairing token (created on first use).</summary>
    public static string Token
    {
        get
        {
            try
            {
                if (File.Exists(TokenPath) && File.ReadAllText(TokenPath).Trim() is { Length: >= 20 } t) return t;
            }
            catch (IOException) { }
            return RenewToken();
        }
    }

    /// <summary>New token: every paired device has to pair again.</summary>
    public static string RenewToken()
    {
        var t = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');
        Directory.CreateDirectory(DataPaths.Root);
        File.WriteAllText(TokenPath, t);
        return t;
    }

    /// <summary>Addresses the page is reachable at (local network first, then Tailscale).</summary>
    public static List<(string Url, string Kind)> Addresses(int port)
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
                var want = (c.WebUi && _computer.Summary.Active, Math.Clamp(c.WebUiPort, 1024, 65535));
                if (want != _running)
                {
                    await StopAppAsync();
                    if (want.Item1) await StartAppAsync(want.Item2, stop);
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

    private async Task StartAppAsync(int port, CancellationToken stop)
    {
        try
        {
            _tools ??= new ToolInvoker(_services);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(port));
            var app = builder.Build();
            Map(app);
            await app.StartAsync(stop);
            _app = app;
            Problem = null;
            _logger.LogInformation("Web control center on port {Port}", port);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
        {
            Problem = $"Could not open port {port}: {ex.Message}";
            _logger.LogWarning(ex, "Web UI failed to start");
        }
    }

    // ---- HTTP ----

    private const string Cookie = "evebc";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    internal static bool Authorized(HttpContext http, string token)
    {
        var given = http.Request.Cookies.TryGetValue(Cookie, out var c) ? c
            : http.Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer ") ? h[7..] : null;
        return given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token));
    }

    private void Map(WebApplication app)
    {
        // Security headers; everything under /api needs the token
        app.Use(async (http, next) =>
        {
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: https://images.evetech.net; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'";
            if (http.Request.Path.StartsWithSegments("/api") && !http.Request.Path.StartsWithSegments("/api/pair") && !Authorized(http, Token))
            {
                http.Response.StatusCode = 401;
                return;
            }
            await next();
        });

        app.MapPost("/api/pair", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var code = body.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code.Trim()), Encoding.UTF8.GetBytes(Token)))
            {
                await Task.Delay(1500); // slow guessing down
                return Results.Unauthorized();
            }
            http.Response.Cookies.Append(Cookie, Token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, MaxAge = TimeSpan.FromDays(365), IsEssential = true });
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

        app.MapGet("/api/threats", () => Results.Json(_computer.ThreatSnapshot(), Json));

        app.MapGet("/api/tools", () => Results.Json(_tools!.Tools.Values.Select(t => new { t.Name, t.Description, t.Action, t.Params }), Json));
        app.MapPost("/api/tool/{name}", async (string name, HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var args = body.TryGetProperty("args", out var a) ? a : default;
            var confirmed = body.TryGetProperty("confirm", out var cf) && cf.ValueKind == JsonValueKind.True;
            try
            {
                var text = await _tools!.InvokeAsync(name, args, confirmed, http.RequestAborted);
                return Results.Text(text, text.StartsWith('{') || text.StartsWith('[') ? "application/json" : "text/plain");
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Live: alerts as they happen, status every 10 s (Server-Sent Events)
        app.MapGet("/api/events", async (HttpContext http) =>
        {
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

    private const string Hidden = "••••••";

    private JsonObject ConfigForPage()
    {
        var node = JsonSerializer.SerializeToNode(_computer.Config, Json)!.AsObject();
        if (node["HueKey"] is not null) node["HueKey"] = Hidden;
        node["_web"] = new JsonObject
        {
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
            if (key.StartsWith('_') || (key == "HueKey" && value?.ToString() == Hidden)) continue;
            var prop = typeof(ComputerConfig).GetProperty(key);
            if (prop is null || !prop.CanWrite) continue;
            if (key == nameof(ComputerConfig.Events))
            {
                var events = value.Deserialize<Dictionary<string, EventRule>>(Json) ?? [];
                c.Events = new Dictionary<string, EventRule>(events, StringComparer.OrdinalIgnoreCase);
                continue;
            }
            prop.SetValue(c, value.Deserialize(prop.PropertyType, Json));
        }
    }
}
