using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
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

    private const int WindowWidth = 640, WindowHeight = 1000;

    /// <summary>How long the page's load event is held so its data is drawn before the picture.</summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(2.5);

    /// <param name="Hash">The phone tab.</param>
    internal sealed record Shot(string Name, string Hash, bool Pairing = false, string? Route = null, string? Scenario = null);

    internal static readonly Shot[] Shots =
    [
        new("web-now", "now", Scenario: "tackle"),
        new("web-now-mission", "now", Scenario: "mission"),
        new("web-reroute-auto", "now", Scenario: "reroute-auto"),
        new("web-reroute-stopped", "now", Scenario: "reroute-stopped"),
        new("web-reroute-security", "now", Scenario: "reroute-security"),
        new("web-intel", "intel"),
        new("web-intel-evidence", "intel", Scenario: "gate-evidence"),
        new("web-intel-off-route", "intel", Route: "route-off"),
        new("web-intel-partial", "intel", Route: "route-partial"),
        new("web-scan-share", "intel", Scenario: "scan-share"),
        new("web-scan-prompt", "intel", Scenario: "scan-prompt"),
        new("web-inbox", "inbox"),
        new("web-inbox-orders", "inbox", Scenario: "inbox-orders"),
        new("web-inbox-matches", "inbox", Scenario: "inbox-matches"),
        new("web-contract", "contract=1/710001"),
        new("web-contract-partial", "contract=2/710002"),
        new("web-contract-expired", "contract=1/710003"),
        new("web-fight", "fight=1-30002544-20261129190000"),
        new("web-fight-timeline", "fight=1-30002544-20261129190000", Scenario: "review-timeline"),
        new("web-fight-partial", "fight=fight-partial"),
        new("web-fight-killmail", "event=16700000000000000000000000000004"),
        new("web-gate-alert", "intel", Scenario: "gate"),
        new("web-muted", "now", Scenario: "muted"),
        new("web-notification-event", "event=16700000000000000000000000000003"),
        new("web-pair", "now", Pairing: true),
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
        => ResolveTimes(demo["intel"]!["Scans"]!.DeepClone(), now)!.Deserialize<List<ScanMemory.ScanResult>>(WebUiEndpoints.Json)!;

    private static T Detail<T>(JsonNode demo, string key, DateTime now)
        => ResolveTimes(demo[key]!.DeepClone(), now)!.Deserialize<T>(WebUiEndpoints.Json)!;

    /// <summary>The page's endpoints with sample answers (the same paths and shapes as the live ones).</summary>
    internal static void Map(WebApplication app, BoardComputer computer, JsonNode demo, bool pairing = false, string? route = null)
    {
        IResult Demo(string key, Action<JsonNode>? customize = null)
        {
            var sample = demo[key]!.DeepClone();
            if (route is not null && key == "intel") sample["Route"] = demo[route]!.DeepClone();
            if (route is not null && key == "status") sample["Gate"] = null;
            customize?.Invoke(sample);
            ResolveTimes(sample, computer.UtcNow);
            return Results.Json(sample, WebUiEndpoints.Json);
        }

        app.MapGet("/api/status", (string? scenario) => pairing ? Results.Unauthorized() : Demo("status", snapshot =>
        {
            if (scenario is "tackle" or "gate") snapshot["Cue"] = demo[scenario]!.DeepClone();
            if (scenario == "mission") snapshot["Mission"] = demo["mission"]!.DeepClone();
            if (scenario == "muted") snapshot["MutedUntil"] = "@1500";
            if (scenario is "reroute-auto" or "reroute-stopped" or "reroute-security")
            {
                snapshot["Reroute"] = demo[scenario]!.DeepClone();
                snapshot["System"] = "Vard";
                snapshot["Gate"] = "Amamake";
            }
        }));
        app.MapGet("/api/intel", () => Demo("intel", snapshot => snapshot["Scans"] =
            JsonSerializer.SerializeToNode(WebUiEndpoints.ScansForPage(ScanDetails(demo, computer.UtcNow)), WebUiEndpoints.Json)));
        app.MapGet("/api/inbox", () => Demo("inbox"));
        app.MapGet("/api/inbox/contracts/{pilotId:long}/{contractId:long}", IResult (long pilotId, long contractId) => (pilotId, contractId) switch
        {
            (1, 710001) => Demo("contract"),
            (2, 710002) => Demo("contract-partial"),
            (1, 710003) => Demo("contract", snapshot =>
            {
                snapshot["ContractId"] = 710003;
                snapshot["Expires"] = "@-180";
            }),
            _ => Results.NotFound()
        });
        app.MapGet("/api/inbox/fights/{id}", IResult (string id) =>
        {
            var key = id switch
            {
                "1-30002544-20261129190000" => "fight",
                "fight-partial" => "fight-partial",
                "loss-131000999" => "loss",
                _ => null
            };
            if (key is null) return Results.NotFound();
            var review = Detail<FightReview>(demo, key, computer.UtcNow);
            return Results.Json(WebUiEndpoints.ReviewForPage(review), WebUiEndpoints.Json);
        });
        app.MapGet("/api/history", () => Demo("history"));
        app.MapGet("/api/event/{id:guid}", (Guid id) =>
            new[] { "tackle", "gate", "deadline", "loss-event", "contract-event" }.FirstOrDefault(key => id.ToString("D") == (string?)demo[key]!["Id"]) is { } match
                ? Demo(match) : Results.NotFound());
        app.MapGet("/api/events", () => Results.StatusCode(204)); // the demo uses snapshots

        // Headless Chrome takes its picture at the load event, before the page's own fetches have drawn
        // anything: a hidden image that answers a moment late holds the load event until they have
        app.MapGet("/", async (string? scenario) =>
        {
            await using var stream = typeof(WebUiDemo).Assembly.GetManifestResourceStream("webui/index.html")!;
            var html = await new StreamReader(stream).ReadToEndAsync();
            if (scenario is "inbox-orders" or "inbox-matches")
                html = html.Replace("</body>", $$"""
                    <script>
                    const demoScroll = new MutationObserver(() => {
                      const section = document.getElementById("{{scenario}}");
                      if (section) {
                        demoScroll.disconnect();
                        requestAnimationFrame(() => window.scrollTo(0, section.getBoundingClientRect().top + window.scrollY - 66));
                      }
                    });
                    demoScroll.observe(document.getElementById("main"), { childList: true, subtree: true });
                    </script>
                    </body>
                    """, StringComparison.Ordinal);
            if (scenario is "scan-share" or "scan-prompt")
                html = html.Replace("</body>", $$"""
                    <script>
                    const demoScan = new MutationObserver(() => {
                      const share = document.querySelector('[data-key="scan-D-scan"]');
                      if (share) {
                        demoScan.disconnect();
                        share.open = true;
                        if ("{{scenario}}" === "scan-prompt") share.querySelector('[aria-expanded="false"]')?.click();
                        const card = share.closest('.card');
                        const panel = document.getElementById('main');
                        panel.style.paddingBottom = Math.max(86, window.innerHeight - card.offsetHeight - 66) + 'px';
                        requestAnimationFrame(() => window.scrollTo(0, card.offsetTop - 66));
                      }
                    });
                    demoScan.observe(document.getElementById("main"), { childList: true, subtree: true });
                    </script>
                    </body>
                    """, StringComparison.Ordinal);
            if (scenario == "gate-evidence")
                html = html.Replace("</body>", """
                    <script>
                    const demoGate = new MutationObserver(() => {
                      const gate = document.querySelector('details[data-key^="route-"]');
                      if (gate) {
                        demoGate.disconnect();
                        gate.open = true;
                      }
                    });
                    demoGate.observe(document.getElementById("main"), { childList: true, subtree: true });
                    </script>
                    </body>
                    """, StringComparison.Ordinal);
            if (scenario == "review-timeline")
                html = html.Replace("</body>", """
                    <script>
                    const demoTimeline = new MutationObserver(() => {
                      const timeline = document.querySelector('.fight-timeline');
                      if (timeline) {
                        demoTimeline.disconnect();
                        requestAnimationFrame(() => window.scrollTo(0, document.documentElement.scrollHeight));
                      }
                    });
                    demoTimeline.observe(document.getElementById('main'), { childList: true, subtree: true });
                    </script>
                    </body>
                    """, StringComparison.Ordinal);
            html = html.Replace("</body>", "<img src=\"/demo-settle.png\" alt=\"\" hidden>\n</body>", StringComparison.Ordinal);
            return Results.Content(html, "text/html; charset=utf-8");
        });
        app.MapGet("/demo-settle.png", async () =>
        {
            await Task.Delay(SettleDelay);
            return Results.StatusCode(204);
        });
        // The page at exactly phone size, for the pictures (see Width)
        app.MapGet("/demo-frame", (string? page, string? scenario) => Results.Content(
            "<!doctype html><html><body style=\"margin:0;background:#000\">" +
            $"<iframe src=\"/?nolive&amp;scenario={WebUtility.UrlEncode(scenario)}#{WebUtility.HtmlEncode(page ?? "now")}\" width=\"{Width}\" height=\"{Height}\" style=\"border:0;display:block\"></iframe>" +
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

    private static WebApplication Start(IServiceProvider services, bool pairing = false, string? route = null)
    {
        var computer = services.GetRequiredService<BoardComputer>();
        computer.UseDemoData();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0)); // a free port, this PC only
        var app = builder.Build();
        Map(app, computer, LoadDemo(), pairing, route);
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    /// <summary><c>--serve-web [minutes]</c>: the demo page for a browser on this PC (working on the page); prints its address.</summary>
    internal static int Serve(IServiceProvider services, int minutes)
    {
        var app = Start(services);
        Console.WriteLine($"{app.Urls.First().TrimEnd('/')}/?nolive&scenario=tackle#now");
        Console.Out.Flush();
        Thread.Sleep(TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 240)));
        app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        return 0;
    }

    /// <summary>Render every shot into <paramref name="dir"/>; 0 when all were written.</summary>
    internal static int Render(IServiceProvider services, string dir)
    {
        if (FindBrowser() is not { } browser)
        {
            Console.Error.WriteLine("No Chrome or Edge found: set EVEBC_BROWSER to chrome.exe or msedge.exe.");
            return 2;
        }
        Directory.CreateDirectory(dir);
        var failed = 0;
        foreach (var group in Shots.GroupBy(shot => (shot.Pairing, shot.Route)))
        {
            var app = Start(services, group.Key.Pairing, group.Key.Route);
            try
            {
                var origin = app.Urls.First().TrimEnd('/');
                foreach (var shot in group)
                {
                    var file = Path.GetFullPath(Path.Combine(dir, shot.Name + ".png"));
                    File.Delete(file);
                    Capture(browser, $"{origin}/demo-frame?page={Uri.EscapeDataString(shot.Hash)}&scenario={Uri.EscapeDataString(shot.Scenario ?? "")}", file);
                    var ok = File.Exists(file) && CropToPhone(file);
                    if (!ok) failed++;
                    Console.WriteLine(ok ? file : $"FAILED {shot.Name}");
                }
            }
            finally
            {
                app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        return failed == 0 ? 0 : 1;
    }

    /// <summary>Cut the window's picture down to the phone frame in its top-left corner.</summary>
    private static bool CropToPhone(string file)
    {
        using var image = new System.Drawing.Bitmap(file);
        if (image.Width < Width || image.Height < Height) return false;
        using var phone = image.Clone(new System.Drawing.Rectangle(0, 0, Width, Height), image.PixelFormat);
        image.Dispose();
        phone.Save(file, System.Drawing.Imaging.ImageFormat.Png);
        return true;
    }

    private static void Capture(string browser, string url, string file)
    {
        var profile = Path.Combine(Path.GetTempPath(), "evebc-shot-" + Guid.NewGuid().ToString("N"));
        var psi = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[]
                 {
                     "--headless=new", "--disable-gpu", "--hide-scrollbars", "--mute-audio", "--no-first-run", "--no-default-browser-check",
                     "--disable-extensions", "--disable-sync", "--force-device-scale-factor=1", $"--user-data-dir={profile}",
                     $"--window-size={WindowWidth},{WindowHeight}", "--virtual-time-budget=6000", $"--screenshot={file}", url
                 })
            psi.ArgumentList.Add(arg);
        try
        {
            using var p = Process.Start(psi)!;
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            // chrome.exe hands over to a browser process of its own and returns at once: wait for the picture
            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until && !Complete(file))
                Thread.Sleep(250);
            if (!p.WaitForExit(TimeSpan.FromSeconds(5)))
                p.Kill(entireProcessTree: true);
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
