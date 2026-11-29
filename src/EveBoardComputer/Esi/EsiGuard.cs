using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Esi;

/// <summary>
/// Keeps the app a good ESI citizen (one shared client ID: a ban would end the app for everyone):
/// tracks each rate-limit group's floating 15-minute token budget from X-Ratelimit-* headers and
/// slows down before it runs dry, and checks CCP's per-route health (/meta/status) so a route
/// reported down fails fast with a clear message instead of burning error budget.
/// </summary>
public sealed partial class EsiClient
{
    /// <summary>One rate-limit group as last reported by ESI.</summary>
    public sealed record Budget(string Group, int Remaining, int Limit, string Window, DateTimeOffset Seen, long? CharacterId);

    private readonly record struct RateRoute(string Method, string Template);
    private readonly record struct Caller(string? ApplicationId, long? CharacterId)
    {
        public static Caller For(EsiAuth? auth) => auth is null ? default : new(auth.ApplicationId, auth.CharacterId);
    }

    private readonly record struct RateKey(Caller Caller, string? Group, RateRoute? Route = null);

    private readonly ConcurrentDictionary<RateKey, Budget> _budgets = new();
    private readonly ConcurrentDictionary<RateRoute, string> _groupOf = new();
    private readonly ConcurrentDictionary<RateKey, DateTimeOffset> _retryDeadlines = new();

    private volatile Dictionary<string, string>? _health; // "GET /characters/{}/wallet" → OK | Degraded | Down
    private DateTimeOffset _healthFetched = DateTimeOffset.MinValue;
    private int _healthRefreshing;
    private static readonly TimeSpan HealthTtl = TimeSpan.FromMinutes(5);

    /// <summary>Current budgets (for status displays).</summary>
    public IReadOnlyList<Budget> Budgets => _budgets.Values.OrderBy(b => b.Group).ToList();

    /// <summary>Routes CCP currently reports as degraded or down.</summary>
    public IReadOnlyList<string> UnhealthyRoutes
        => _health?.Where(kv => kv.Value != "OK").Select(kv => $"{kv.Key}: {kv.Value}").ToList() ?? [];

    [GeneratedRegex(@"/\d+(?=/|$)")]
    private static partial Regex IdSegment();

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex TemplateSegment();

    /// <summary>"/characters/123/wallet/?datasource=…" → "/characters/{}/wallet".</summary>
    internal static string Template(string path)
    {
        var p = path.Split('?')[0].TrimEnd('/');
        p = IdSegment().Replace(p, "/{}");
        return p.Length == 0 ? "/" : p;
    }

    private async Task GuardAsync(RateRoute route, Caller caller, CancellationToken ct)
    {
        if (_options.CheckRouteHealth && !route.Template.StartsWith("/meta", StringComparison.Ordinal))
        {
            if (Now - _healthFetched > HealthTtl && Interlocked.Exchange(ref _healthRefreshing, 1) == 0)
                _ = RefreshHealthAsync(); // never blocks the request
            if (_health is { } health && health.TryGetValue($"{route.Method} {route.Template}", out var state) && state == "Down")
                throw new EsiApiException(503, $"CCP reports this ESI route as down right now ({route.Method} {route.Template}); try again later.");
        }

        var waitUntil = Now + MaxRetryDelay;
        var routeKey = new RateKey(caller, null, route);
        var slowed = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = Now;
            var groupKey = new RateKey(caller, _groupOf.GetValueOrDefault(route));
            var routeDeadline = RetryDeadline(routeKey, now);
            var groupDeadline = RetryDeadline(groupKey, now);
            var deadline = routeDeadline > groupDeadline ? routeDeadline : groupDeadline;
            if (deadline > now)
            {
                if (deadline > waitUntil) throw RateLimited(deadline);
                await Task.Delay(deadline - now, _time, ct);
                continue; // another in-flight response may have extended the cooldown
            }

            if (slowed || !_budgets.TryGetValue(groupKey, out var b)
                || b.Remaining > Math.Max(2, b.Limit / 50) || now - b.Seen >= TimeSpan.FromMinutes(15))
                return;

            _logger.LogWarning("ESI budget for group {Group} nearly spent ({Remaining}/{Limit}); slowing down", b.Group, b.Remaining, b.Limit);
            slowed = true;
            await Task.Delay(TimeSpan.FromSeconds(20), _time, ct);
        }
    }

    private DateTimeOffset RetryDeadline(RateKey key, DateTimeOffset now)
    {
        if (!_retryDeadlines.TryGetValue(key, out var deadline)) return DateTimeOffset.MinValue;
        if (deadline <= now) _retryDeadlines.TryRemove(new KeyValuePair<RateKey, DateTimeOffset>(key, deadline));
        return deadline;
    }

    private DateTimeOffset? LearnRateLimit(HttpResponseMessage response, RateRoute route, Caller caller)
    {
        var now = Now;
        if (response.Headers.TryGetValues("X-Ratelimit-Group", out var groups) && groups.FirstOrDefault() is { Length: > 0 } group)
        {
            LearnBudget(response, group, caller, now);
            _groupOf[route] = group;
        }
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return null;

        var retry = response.Headers.RetryAfter;
        var deadline = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromSeconds(10));
        var key = _groupOf.TryGetValue(route, out var knownGroup) ? new RateKey(caller, knownGroup) : new RateKey(caller, null, route);
        deadline = _retryDeadlines.AddOrUpdate(key, deadline, (_, current) => current > deadline ? current : deadline);
        _logger.LogWarning("ESI rate limited {Method} {Route} until {RetryAt}", route.Method, route.Template, deadline);
        return deadline;
    }

    private void LearnBudget(HttpResponseMessage response, string group, Caller caller, DateTimeOffset now)
    {
        var remaining = response.Headers.TryGetValues("X-Ratelimit-Remaining", out var r) && int.TryParse(r.FirstOrDefault(), out var rem) ? rem : -1;
        var limitText = response.Headers.TryGetValues("X-Ratelimit-Limit", out var l) ? l.FirstOrDefault() ?? "" : ""; // "150/15m"
        var parts = limitText.Split('/');
        var limit = parts.Length > 0 && int.TryParse(parts[0], out var lim) ? lim : 0;
        if (remaining < 0) return;
        _budgets[new RateKey(caller, group)] = new Budget(group, remaining, limit, parts.Length > 1 ? parts[1] : "", now, caller.CharacterId);
        if (limit > 0 && remaining < limit / 10)
            _logger.LogWarning("ESI rate limit low: {Remaining}/{Limit} tokens left for group {Group}", remaining, limit, group);
    }

    private async Task RefreshHealthAsync()
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/meta/status");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await _httpClient.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            var map = new Dictionary<string, string>();
            foreach (var route in doc.RootElement.GetProperty("routes").EnumerateArray())
            {
                var method = route.GetProperty("method").GetString() ?? "GET";
                var template = TemplateSegment().Replace(route.GetProperty("path").GetString() ?? "", "{}").TrimEnd('/');
                map[$"{method} {template}"] = route.GetProperty("status").GetString() ?? "OK";
            }
            _health = map;
            var bad = map.Count(kv => kv.Value != "OK");
            if (bad > 0)
                _logger.LogInformation("ESI reports {Count} routes degraded or down", bad);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Could not read ESI route health");
        }
        finally
        {
            _healthFetched = Now;
            Interlocked.Exchange(ref _healthRefreshing, 0);
        }
    }
}
