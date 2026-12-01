using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Esi;

/// <summary>
/// Keeps the app a good ESI citizen (one shared client ID: a ban would end the app for everyone):
/// tracks each rate-limit group's floating 15-minute token budget from X-Ratelimit-* headers and
/// slows down before it runs dry, and reports CCP's advisory route health (/meta/status).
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

    private sealed record RateBucket(Budget? Budget, DateTimeOffset RetryAt, DateTimeOffset Next);
    private sealed class RateState
    {
        public Dictionary<string, string> Groups { get; init; } = [];
        public Dictionary<string, RateBucket> Buckets { get; init; } = [];
        public DateTimeOffset ErrorRetryAt { get; set; }
        public DateTimeOffset ErrorNext { get; set; }
    }

    private readonly object _rateLock = new();
    private RateState _rateState = new();
    private readonly string? _rateFile;
    private readonly string? _rateMutex;
    private static readonly TimeSpan RecoverySpacing = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(10);

    private static string RouteKey(RateRoute route) => $"{route.Method} {route.Template}";
    private static string BucketKey(Caller caller, string name)
        => $"{caller.ApplicationId}:{caller.CharacterId}/{name}";

    private T WithRateState<T>(Func<RateState, (T Result, bool Changed)> action)
    {
        lock (_rateLock)
        {
            if (_rateFile is not { } path || _rateMutex is not { } mutexName) return action(_rateState).Result;
            try
            {
                using var mutex = ProcessMutex.Open(mutexName);
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("Rate limit state is busy.");
                }
                catch (AbandonedMutexException) { }
                try
                {
                    try { _rateState = JsonSerializer.Deserialize<RateState>(File.ReadAllBytes(path)) ?? new(); }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException) { }
                    var (result, changed) = action(_rateState);
                    if (changed)
                    {
                        PruneRateState(_rateState);
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(_rateState));
                            File.Move(path + ".tmp", path, overwrite: true);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _logger.LogDebug(ex, "Could not save ESI rate limit state");
                        }
                    }
                    return result;
                }
                finally { mutex.ReleaseMutex(); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not share ESI rate limit state");
                return action(_rateState).Result;
            }
        }
    }

    private void PruneRateState(RateState state)
    {
        var now = Now;
        foreach (var (key, bucket) in state.Buckets.ToArray())
            if (bucket.RetryAt + RecoveryWindow < now && bucket.Next < now
                && (bucket.Budget is null || now - bucket.Budget.Seen >= TimeSpan.FromMinutes(15)))
                state.Buckets.Remove(key);
    }

    private static string RateStateId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];

    private sealed record HealthReport(DateTimeOffset Fetched, IReadOnlyList<string> UnhealthyRoutes);

    private volatile HealthReport? _health;
    private long _healthAttemptTicks = DateTimeOffset.MinValue.UtcTicks;
    private int _healthRefreshing;
    private static readonly TimeSpan HealthTtl = TimeSpan.FromMinutes(5);

    /// <summary>Current budgets (for status displays).</summary>
    public IReadOnlyList<Budget> Budgets => WithRateState(state =>
        ((IReadOnlyList<Budget>)state.Buckets.Values.Select(bucket => bucket.Budget).OfType<Budget>().OrderBy(b => b.Group).ToList(), false));

    /// <summary>Routes CCP currently reports as degraded or down.</summary>
    public IReadOnlyList<string> UnhealthyRoutes
        => _health is { } health && Now - health.Fetched < HealthTtl ? health.UnhealthyRoutes : [];

    [GeneratedRegex(@"^(/killmails/[^/]+/)[^/]+", RegexOptions.IgnoreCase)]
    private static partial Regex KillmailHash();

    [GeneratedRegex(@"/\d+(?=/|$)")]
    private static partial Regex IdSegment();

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex TemplateSegment();

    /// <summary>"/characters/123/wallet/?datasource=…" → "/characters/{}/wallet".</summary>
    internal static string Template(string path)
    {
        var p = path.Split('?')[0].TrimEnd('/');
        p = IdSegment().Replace(KillmailHash().Replace(p, "$1{}"), "/{}");
        return p.Length == 0 ? "/" : p;
    }

    private async Task GuardAsync(RateRoute route, Caller caller, CancellationToken ct)
    {
        var waitUntil = Now + MaxRetryDelay;
        var routeName = RouteKey(route);
        var routeKey = BucketKey(caller, routeName);
        var slowed = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = Now;
            var (deadline, eligible, cooldown) = WithRateState(state =>
            {
                var key = state.Groups.TryGetValue(routeName, out var group)
                    ? BucketKey(caller, group) : routeKey;
                var bucket = state.Buckets.GetValueOrDefault(key) ?? new(null, default, default);
                var routeRetry = state.Buckets.GetValueOrDefault(routeKey)?.RetryAt ?? default;
                var budgetRetry = Latest(routeRetry, bucket.RetryAt);
                var retry = Latest(budgetRetry, state.ErrorRetryAt);
                if (retry > now) return ((retry, false, true), false);
                var next = Latest(bucket.Next, state.ErrorNext);
                if (next > now) return ((next, false, false), false);

                var low = bucket.Budget is { } budget && now - budget.Seen < TimeSpan.FromMinutes(15)
                    && budget.Remaining <= Math.Max(2, budget.Limit / 50);
                if (low && !slowed) return ((now.AddSeconds(20), false, false), false);

                var recovering = now - budgetRetry < RecoveryWindow;
                var errorRecovery = now - state.ErrorRetryAt < RecoveryWindow;
                if (low || recovering)
                    state.Buckets[key] = bucket with { Next = now + (low ? TimeSpan.FromSeconds(20) : RecoverySpacing) };
                if (errorRecovery) state.ErrorNext = now + RecoverySpacing;
                return ((now, true, false), low || recovering || errorRecovery);
            });
            if (eligible)
            {
                MaybeRefreshHealth(route);
                return;
            }
            if (deadline > (cooldown ? waitUntil : waitUntil + RecoverySpacing)) throw RateLimited(deadline);
            var wait = deadline - Now;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct);
            slowed = true;
        }
    }

    private void MaybeRefreshHealth(RateRoute route)
    {
        if (_options.CheckRouteHealth && !route.Template.StartsWith("/meta", StringComparison.Ordinal))
        {
            if (Now.UtcTicks - Interlocked.Read(ref _healthAttemptTicks) >= HealthTtl.Ticks
                && Interlocked.Exchange(ref _healthRefreshing, 1) == 0)
                _ = RefreshHealthAsync(); // never blocks the request
        }
    }

    private static DateTimeOffset Latest(DateTimeOffset first, DateTimeOffset second) => first > second ? first : second;

    private DateTimeOffset? LearnRateLimit(HttpResponseMessage response, RateRoute route, Caller caller)
    {
        var now = Now;
        var group = response.Headers.TryGetValues("X-Ratelimit-Group", out var groups) ? groups.FirstOrDefault() : null;
        var throttled = response.StatusCode == HttpStatusCode.TooManyRequests;
        if (string.IsNullOrEmpty(group) && !throttled) return null;

        var routeName = RouteKey(route);
        var retry = response.Headers.RetryAfter;
        var deadline = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromSeconds(10));
        var retryAt = WithRateState<DateTimeOffset?>(state =>
        {
            if (!string.IsNullOrEmpty(group)) state.Groups[routeName] = group;
            var key = BucketKey(caller, state.Groups.GetValueOrDefault(routeName) ?? routeName);
            var bucket = state.Buckets.GetValueOrDefault(key) ?? new(null, default, default);
            if (!string.IsNullOrEmpty(group) && ReadBudget(response, group, caller, now) is { } budget)
                bucket = bucket with { Budget = budget };
            if (throttled) bucket = bucket with { RetryAt = Latest(bucket.RetryAt, deadline) };
            state.Buckets[key] = bucket;
            return (throttled ? bucket.RetryAt : null, true);
        });
        if (retryAt is not null)
            _logger.LogWarning("ESI rate limited {Method} {Route} until {RetryAt}", route.Method, route.Template, retryAt);
        return retryAt;
    }

    private static Budget? ReadBudget(HttpResponseMessage response, string group, Caller caller, DateTimeOffset now)
    {
        if (!response.Headers.TryGetValues("X-Ratelimit-Remaining", out var r) || !int.TryParse(r.FirstOrDefault(), out var remaining))
            return null;
        var limitText = response.Headers.TryGetValues("X-Ratelimit-Limit", out var l) ? l.FirstOrDefault() ?? "" : "";
        var parts = limitText.Split('/');
        var limit = int.TryParse(parts[0], out var lim) ? lim : 0;
        return new(group, remaining, limit, parts.Length > 1 ? parts[1] : "", now, caller.CharacterId);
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
            var unhealthy = new List<string>();
            foreach (var route in doc.RootElement.GetProperty("routes").EnumerateArray())
            {
                var method = route.GetProperty("method").GetString() ?? "GET";
                var template = TemplateSegment().Replace(route.GetProperty("path").GetString() ?? "", "{}").TrimEnd('/');
                if (route.GetProperty("status").GetString() is { } status && status != "OK")
                    unhealthy.Add($"{method} {template}: {status}");
            }
            _health = new(Now, unhealthy.AsReadOnly());
            if (unhealthy.Count > 0)
                _logger.LogInformation("ESI reports {Count} routes degraded or down", unhealthy.Count);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Could not read ESI route health");
        }
        finally
        {
            Interlocked.Exchange(ref _healthAttemptTicks, Now.UtcTicks);
            Interlocked.Exchange(ref _healthRefreshing, 0);
        }
    }
}
