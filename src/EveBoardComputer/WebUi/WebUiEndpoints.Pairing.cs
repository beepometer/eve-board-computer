using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.WebUi;

/// <summary>
/// Pairing and the common request guard for the phone dashboard.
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
    internal static string? Reject(HttpContext http, IEnumerable<string> hosts, bool allowTailnetHosts = false)
    {
        if (http.Request.Headers.ContainsKey("Tailscale-Funnel-Request")) return "public request";
        var host = http.Request.Host.Host;
        if (!hosts.Contains(host, StringComparer.OrdinalIgnoreCase) && !(allowTailnetHosts && IsTailnetHost(host)))
            return "unknown host";
        var read = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method);
        if (read && !http.Request.Path.StartsWithSegments("/api/push")) return null;
        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !origin.Equals($"{http.Request.Scheme}://{http.Request.Host}", StringComparison.OrdinalIgnoreCase))
            return "foreign origin";
        var site = http.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site is not ("same-origin" or "none"))
            return "cross-site request";
        if (read) return null;
        if (!(http.Request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            return "JSON required";
        return null;
    }

    private static bool IsTailnetHost(string host) => TailscaleIp.ParseLiteral(host) is not null
        || (host.Length > ".ts.net".Length && host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
            && Uri.CheckHostName(host) == UriHostNameType.Dns);

    /// <summary>Security headers, the host/origin guard, and session checks for everything under /api except pairing.</summary>
    internal static WebApplication UseWebUiGuard(this WebApplication app, Func<IEnumerable<string>> hosts, Func<bool>? allowTailnetHosts = null,
        Func<string?>? serveOrigin = null)
    {
        app.Use(async (http, next) =>
        {
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: https://images.evetech.net; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
            var forwardedHttps = http.Request.Headers["X-Forwarded-Proto"] == "https";
            var proxiedHttps = serveOrigin?.Invoke() is { } origin && http.Connection.RemoteIpAddress is { } peer
                && System.Net.IPAddress.IsLoopback(peer) && forwardedHttps
                && string.Equals($"https://{http.Request.Host}", origin, StringComparison.OrdinalIgnoreCase);
            if (proxiedHttps) http.Request.Scheme = "https";
            if ((forwardedHttps || http.Request.Path.StartsWithSegments("/api/push")) && !proxiedHttps)
            {
                http.Response.StatusCode = 403;
                return;
            }
            if (Reject(http, hosts(), allowTailnetHosts?.Invoke() == true) is { } why)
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

    /// <summary>POST /api/pair: trade the PIN for this device's own session cookie.</summary>
    internal static WebApplication MapPairingEndpoints(this WebApplication app, ILogger logger)
    {
        app.MapPost("/api/pair", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);
            var pin = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("pin", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            if (WebUiAccess.Pair(pin, WebUiAccess.DeviceLabel(http.Request.Headers.UserAgent), http.Connection.RemoteIpAddress) is not { } session)
            {
                return Results.Unauthorized();
            }
            // The cookie holds this device's own session
            http.Response.Cookies.Append(Cookie, session, new CookieOptions { HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Strict, MaxAge = WebUiAccess.SessionLifetime, IsEssential = true });
            logger.LogInformation("Web control center: a device paired ({Device})", WebUiAccess.DeviceLabel(http.Request.Headers.UserAgent));
            return Results.Ok(new { ok = true });
        });
        return app;
    }
}
