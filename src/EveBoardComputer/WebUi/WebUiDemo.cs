using System.Diagnostics;
using SkiaSharp;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.WebUi;

/// <summary>
/// <c>--render-web [folder]</c>: the README screenshots of the phone pages, made reproducibly without a
/// live session. Serves the real page on a free localhost port with sample answers (WebUi/Demo/demo.json),
/// photographs each page with headless
/// Chrome (or Edge) at a phone width, and stops. No pairing, nothing but localhost, nothing personal; the
/// browser gets a fresh throw-away profile per shot. Browser: EVEBC_BROWSER, else Chrome or Edge where installed.
/// </summary>
internal static class WebUiDemo
{
    /// <summary>
    /// The phone screen in CSS pixels. Headless Chrome will not make a window this narrow (and its viewport
    /// does not follow --window-size exactly), so the page runs in an iframe of exactly this size inside a
    /// larger window (/demo-frame) and the picture is cut to it.
    /// </summary>
    internal const int Width = 400, Height = 860;
    internal static readonly Guid DemoEventId = new("36aacdca-8a36-4867-a0a1-b76d8d5cae97");

    /// <summary>How long the page's load event is held so its data is drawn before the picture.</summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(2.5);

    internal sealed record Shot(string Name, string? Scenario = null);

    internal static readonly Shot[] Shots =
    [
        new("web-route"),
        new("web-docked", "docked"),
        new("web-undocked", "undocked"),
        new("web-route-autopilot-off", "route-autopilot-off"),
        new("web-route-waypoint-stop", "route-waypoint-stop"),
        new("web-route-approaching", "route-approaching"),
        new("web-route-off-route", "route-off-route"),
        new("web-route-unavailable", "route-unavailable"),
        new("web-route-blind", "route-blind"),
        new("web-route-station", "route-station"),
        new("web-tackled", "tackled"),
        new("web-tackled-point", "tackled-point"),
        new("web-tackled-gate-kill", "tackled-gate-kill"),
        new("web-tackled-alt", "tackled-alt"),
        new("web-under-fire", "under-fire"),
        new("web-under-fire-hull", "under-fire-hull"),
        new("web-under-fire-capacitor", "under-fire-capacitor"),
        new("web-under-fire-capacitor-empty", "under-fire-capacitor-empty"),
        new("web-camp-ahead", "camp-ahead"),
        new("web-camp-ahead-autopilot-stopped", "camp-ahead-autopilot-stopped"),
        new("web-camp-ahead-autopilot-on", "camp-ahead-autopilot-on"),
        new("web-camp-ahead-detour-coverage", "camp-ahead-detour-coverage"),
        new("web-camp-ahead-no-safer-detour", "camp-ahead-no-safer-detour"),
        new("web-camp-ahead-route-unconfirmed", "camp-ahead-route-unconfirmed"),
        new("web-camp-ahead-previous-route-kept", "camp-ahead-previous-route-kept"),
        new("web-camp-ahead-alt", "camp-ahead-alt"),
        new("web-detour-set", "detour-set"),
        new("web-detour-set-autopilot-on", "detour-set-autopilot-on"),
        new("web-detour-set-alt", "detour-set-alt"),
        new("web-detour-set-retry", "detour-set-retry"),
        new("web-no-charges", "no-charges"),
        new("web-not-watching-paused", "not-watching-paused"),
        new("web-not-watching-offline", "not-watching-offline"),
        new("web-not-watching-no-pilot", "not-watching-no-pilot"),
        new("web-not-watching-position-unknown", "not-watching-position-unknown"),
        new("web-not-watching-unreachable", "not-watching-unreachable"),
        new("web-muted", "muted"),
        new("web-event", "event"),
        new("web-event-tackled", "event-tackled"),
        new("web-push-off", "push-off"),
        new("web-push-on", "push-on"),
        new("web-push-blocked", "push-blocked"),
        new("web-push-retry", "push-retry"),
        new("web-push-unavailable", "push-unavailable"),
        new("web-push-install", "push-install"),
        new("web-pair", "pair"),
    ];

    internal static JsonNode LoadDemo()
    {
        using var stream = typeof(WebUiDemo).Assembly.GetManifestResourceStream("webui-demo.json")
                           ?? throw new InvalidOperationException("webui-demo.json is not embedded.");
        return JsonNode.Parse(stream)!;
    }

    internal static T Detail<T>(string key, DateTime now) => Detail<T>(LoadDemo(), key, now);

    internal static List<ScanMemory.ScanResult> ScanDetails(DateTime now) => ScanDetails(LoadDemo(), now);

    private static List<ScanMemory.ScanResult> ScanDetails(JsonNode demo, DateTime now)
        => ResolveTimes(demo["scans"]!.DeepClone(), now)!.Deserialize<List<ScanMemory.ScanResult>>(WebUiEndpoints.Json)!;

    private static T Detail<T>(JsonNode demo, string key, DateTime now)
        => ResolveTimes(demo[key]!.DeepClone(), now)!.Deserialize<T>(WebUiEndpoints.Json)!;

    /// <summary>The page's endpoints with sample answers (the same paths and shapes as the live ones).</summary>
    internal static void Map(WebApplication app, JsonNode demo)
    {
        IResult Demo(string? scenario, bool stopped = false)
        {
            var sample = demo["phone"]!.DeepClone();
            var states = demo["phone-states"]!.AsObject();
            if (scenario == "event-tackled") scenario = "tackled";
            if (scenario is not null && states[scenario] is JsonObject changes) Overlay(changes);
            if (stopped) Overlay(states["stopped"]!.AsObject());
            ResolveTimes(sample, sample["At"]!.GetValue<DateTime>());
            return Results.Json(sample.Deserialize<WebUiEndpoints.PhoneStatus>(WebUiEndpoints.Json), WebUiEndpoints.Json);

            void Overlay(JsonObject fields)
            {
                foreach (var (key, value) in fields)
                    sample[key] = key == "Route" && value is JsonValue name
                        ? demo["phone-routes"]![name.GetValue<string>()]!.DeepClone() : value?.DeepClone();
            }
        }

        app.MapGet("/api/status", (string? scenario) => scenario switch
        {
            "pair" => Results.Unauthorized(),
            "not-watching-unreachable" => Results.StatusCode(503),
            _ => Demo(scenario)
        });
        app.MapGet("/api/event/{id:guid}", IResult (Guid id) =>
            id == DemoEventId ? Results.Json(Detail<WebUiEndpoints.PhoneEvent>(demo, "phone-event", demo["phone"]!["At"]!.GetValue<DateTime>()),
                WebUiEndpoints.Json) : Results.NotFound());
        app.MapPost("/api/route/stop", IResult (WebUiEndpoints.RouteStop request) => request.PilotId switch
        {
            1 when request.RouteId == Guid.Parse("16700000-0000-0000-0000-000000000011") => Demo("detour-set", stopped: true),
            1 when request.RouteId == Guid.Parse("16700000-0000-0000-0000-000000000015") => Results.StatusCode(503),
            2 when request.RouteId == Guid.Parse("16700000-0000-0000-0000-000000000012") => Demo(null),
            _ => Results.Conflict()
        });

        // Hold the load event until the status and any sample interaction have drawn.
        app.MapGet("/", async (string? scenario) =>
        {
            await using var stream = typeof(WebUiDemo).Assembly.GetManifestResourceStream("webui/index.html")!;
            var html = await new StreamReader(stream).ReadToEndAsync();
            var bell = scenario switch
            {
                "push-off" => "off", "push-on" => "on", "push-blocked" => "blocked:Blocked",
                "push-retry" => "off:Retry", "push-unavailable" => "blocked:Unavailable",
                "push-install" => "install:Add to Home Screen", _ => null
            };
            if (bell is not null)
                html = html.Replace("id=\"push-bell\"", $"id=\"push-bell\" data-preview=\"{bell}\"");
            var revealSelector = scenario switch
            {
                "detour-set-retry" => ".stop",
                "tackled-gate-kill" => ".strip .kill",
                _ => null
            };
            if (revealSelector is not null)
            {
                html = html.Replace("</body>", $$"""
                    <script>
                    const reveal = new MutationObserver(() => {
                      const control = document.querySelector("{{revealSelector}}");
                      if (control) {
                        reveal.disconnect();
                        control.click();
                      }
                    });
                    reveal.observe(document.querySelector("main"), { childList: true, subtree: true });
                    </script>
                    </body>
                    """, StringComparison.Ordinal);
            }
            return Results.Content(html.Replace("</body>", "<img src=\"/demo-settle.png\" alt=\"\" hidden>\n</body>",
                StringComparison.Ordinal), "text/html; charset=utf-8");
        });
        app.MapGet("/demo-settle.png", async () =>
        {
            await Task.Delay(SettleDelay);
            return Results.StatusCode(204);
        });
        app.MapGet("/demo-frame", (string? scenario) => Results.Content(
            "<!doctype html><html><body style=\"margin:0;background:#000\">" +
            $"<iframe src=\"/?nolive&amp;scenario={WebUtility.UrlEncode(scenario)}{(scenario is "event" or "event-tackled" ? $"#event={DemoEventId:N}" : "")}\" width=\"{Width}\" height=\"{Height}\" style=\"border:0;display:block\"></iframe>" +
            "</body></html>", "text/html; charset=utf-8"));
        WebUiServer.MapPage(app);
    }

    // A fixture timestamp is an offset in seconds from the shot (prefixed with @).
    private static JsonNode? ResolveTimes(JsonNode? node, DateTime now)
    {
        if (node is JsonObject obj)
            foreach (var key in obj.Select(p => p.Key).ToList())
            {
                var original = obj[key];
                if (ResolveTimes(original, now) is { } value && !ReferenceEquals(original, value))
                    obj[key] = value;
            }
        else if (node is JsonArray array)
            for (var i = 0; i < array.Count; i++)
            {
                var original = array[i];
                if (ResolveTimes(original, now) is { } value && !ReferenceEquals(original, value))
                    array[i] = value;
            }
        else if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text)
            && text.StartsWith('@') && int.TryParse(text.AsSpan(1), out var seconds))
            return JsonValue.Create(now.AddSeconds(seconds));
        return node;
    }

    private static WebApplication Start()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0)); // a free port, this PC only
        var app = builder.Build();
        Map(app, LoadDemo());
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    /// <summary><c>--serve-web [minutes]</c>: the demo page for a browser on this PC (working on the page); prints its address.</summary>
    internal static int Serve(int minutes)
    {
        var app = Start();
        Console.WriteLine($"{app.Urls.First().TrimEnd('/')}/?nolive&scenario=tackled");
        Console.Out.Flush();
        Thread.Sleep(TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 240)));
        app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        return 0;
    }

    private const int WindowWidth = 640, WindowHeight = 1000;

    /// <summary>Render every shot into <paramref name="dir"/>; 0 when all were written.</summary>
    internal static int Render(string dir)
    {
        if (FindBrowser() is not { } browser)
        {
            Console.Error.WriteLine("Set EVEBC_BROWSER to a Chrome, Edge or Chromium executable.");
            return 2;
        }
        Directory.CreateDirectory(dir);
        var app = Start();
        try
        {
            var origin = app.Urls.First().TrimEnd('/');
            foreach (var shot in Shots)
            {
                var file = Path.GetFullPath(Path.Combine(dir, shot.Name + ".png"));
                File.Delete(file);
                Capture(browser, $"{origin}/demo-frame?scenario={Uri.EscapeDataString(shot.Scenario ?? "")}", file);
                var ok = File.Exists(file) && CropToPhone(file);
                if (!ok)
                {
                    Console.Error.WriteLine($"Could not render {shot.Name} with {browser}.");
                    return 1;
                }
                Console.WriteLine(file);
            }
        }
        finally
        {
            app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        return 0;
    }

    /// <summary>Cut the window's picture down to the phone frame in its top-left corner.</summary>
    private static bool CropToPhone(string file)
    {
        using var image = SKBitmap.Decode(file);
        using var phone = new SKBitmap();
        if (image is null || image.Width < Width || image.Height < Height ||
            !image.ExtractSubset(phone, SKRectI.Create(Width, Height))) return false;
        using var output = File.Create(file);
        return phone.Encode(output, SKEncodedImageFormat.Png, 100);
    }

    private static void Capture(string browser, string url, string file)
    {
        var profile = Path.Combine(Path.GetTempPath(), "evebc-shot-" + Guid.NewGuid().ToString("N"));
        var psi = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[]
                 {
                     "--headless=new", "--disable-gpu", "--hide-scrollbars", "--mute-audio", "--no-first-run", "--no-default-browser-check",
                     "--disable-extensions", "--disable-sync", "--force-device-scale-factor=1", $"--user-data-dir={profile}",
                     $"--window-size={WindowWidth},{WindowHeight}", $"--screenshot={file}", url
                 })
            psi.ArgumentList.Add(arg);
        try
        {
            using var p = Process.Start(psi)!;
            p.OutputDataReceived += (_, _) => { };
            string? lastError = null;
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) lastError = e.Data; };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            // chrome.exe hands over to a browser process of its own and returns at once: wait for the picture
            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until && !Complete(file) && !(p.HasExited && (p.ExitCode != 0 || !OperatingSystem.IsWindows())))
                Thread.Sleep(250);
            if (!p.WaitForExit(TimeSpan.FromSeconds(5)))
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit();
            }
            if (!File.Exists(file) && lastError is not null) Console.Error.WriteLine(lastError);
        }
        finally
        {
            // The browser lets go of its profile a moment after the picture is written
            for (var i = 0; i < 40 && Directory.Exists(profile); i++)
            {
                try { Directory.Delete(profile, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(250); }
            }
        }
    }

    /// <summary>The PNG is there, and nobody is writing it any more.</summary>
    private static bool Complete(string file)
    {
        try
        {
            if (!File.Exists(file)) return false;
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            return f.Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string? FindBrowser()
    {
        if (Environment.GetEnvironmentVariable("EVEBC_BROWSER") is { Length: > 0 } set)
            return File.Exists(set) ? set : null;
        if (!OperatingSystem.IsWindows())
        {
            string[] apps = ["/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications")];
            var bundles = apps.SelectMany(root => new[] { "Google Chrome", "Microsoft Edge", "Chromium" }
                .Select(name => Path.Combine(root, $"{name}.app", "Contents", "MacOS", name)));
            var binaries = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(Path.IsPathFullyQualified).SelectMany(dir => new[] { "google-chrome", "chromium", "chromium-browser", "microsoft-edge" }
                    .Select(name => Path.Combine(dir, name)));
            return bundles.Concat(binaries).FirstOrDefault(File.Exists);
        }
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        ];
        return roots.Where(r => r.Length > 0)
            .SelectMany(r => new[] { Path.Combine(r, "Google", "Chrome", "Application", "chrome.exe"), Path.Combine(r, "Microsoft", "Edge", "Application", "msedge.exe") })
            .FirstOrDefault(File.Exists);
    }
}
