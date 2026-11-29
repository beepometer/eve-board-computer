using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.WebUi;

/// <summary>
/// The web control center's endpoints, one file per area: pairing and the request guard (here),
/// fight, intel (alerts, threats, mission), config (status, settings, voice) and tools.
/// </summary>
internal static partial class WebUiEndpoints
{
    internal const string Cookie = "evebc";
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    /// <summary>A live device session, from the cookie or an "Authorization: Bearer" header.</summary>
    internal static bool Authorized(HttpContext http, Func<string?, bool> valid) => valid(SessionSecret(http));

    internal static string? SessionSecret(HttpContext http)
        => http.Request.Cookies.TryGetValue(Cookie, out var c) ? c
            : http.Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer ") ? h[7..] : null;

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

    /// <summary>Security headers, the host/origin guard, and the pairing token for everything under /api (except pairing itself).</summary>
    internal static WebApplication UseWebUiGuard(this WebApplication app, Func<IEnumerable<string>> hosts)
    {
        app.Use(async (http, next) =>
        {
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: https://images.evetech.net; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
            if (Reject(http, hosts()) is { } why)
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
        return app;
    }

    /// <summary>POST /api/pair: trade the pairing code for this device's own session cookie.</summary>
    internal static WebApplication MapPairingEndpoints(this WebApplication app, ILogger logger)
    {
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
            logger.LogInformation("Web control center: a device paired ({Device})", WebUiAccess.DeviceLabel(http.Request.Headers.UserAgent));
            return Results.Ok(new { ok = true });
        });
        return app;
    }
}
