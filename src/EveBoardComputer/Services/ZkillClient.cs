using System.Text.Json;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>zKillboard API client: identifying User-Agent, gzip, a short pause between calls, small in-memory cache.</summary>
public sealed class ZkillClient
{
    private const int RestPageSize = 200;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, (DateTimeOffset At, List<ZkillKill> Kills)> _cache = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _recentGate = new(4);
    private readonly SemaphoreSlim _restSpacing = new(1);
    private readonly object _restState = new();
    private readonly Dictionary<string, (DateTimeOffset At, ZkillRecentKills Page)> _recent = new();
    private DateTimeOffset _last = DateTimeOffset.MinValue;
    private DateTimeOffset _restRetryAt;
    private int _restBusyStatus;
    private readonly SemaphoreSlim _liveGate = new(1, 1);
    private DateTimeOffset _liveLast = DateTimeOffset.MinValue;
    private DateTimeOffset _liveRetryAt;
    private int _liveBusyStatus;

    public ZkillClient(HttpClient http, TimeProvider? time = null)
    {
        _http = http;
        _time = time ?? TimeProvider.System;
    }

    private readonly Dictionary<long, (DateTimeOffset At, JsonElement Stats)> _statsCache = new();

    /// <summary>zKillboard character stats (danger/gang ratio, recent ships, 7-day activity). Cached 30 minutes.</summary>
    public async Task<JsonElement> CharacterStatsAsync(long characterId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_statsCache.TryGetValue(characterId, out var hit) && hit.At > _time.GetUtcNow().AddMinutes(-30))
                return hit.Stats;
            using var response = await GetRestAsync($"https://zkillboard.com/api/stats/characterID/{characterId}/", 350, ct);
            response.EnsureSuccessStatusCode();
            var stats = await JsonSerializer.DeserializeAsync<JsonElement>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            _statsCache[characterId] = (_time.GetUtcNow(), stats);
            Prune(_statsCache, TimeSpan.FromMinutes(30));
            return stats;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drop entries older than <paramref name="age"/>, and keep at most 200 (newest first).</summary>
    private void Prune<TKey, TValue>(Dictionary<TKey, (DateTimeOffset At, TValue Value)> cache, TimeSpan age) where TKey : notnull
    {
        foreach (var old in cache.Where(kv => kv.Value.At < _time.GetUtcNow() - age).Select(kv => kv.Key).ToList())
            cache.Remove(old);
        if (cache.Count > 200)
            foreach (var extra in cache.OrderBy(kv => kv.Value.At).Take(cache.Count - 200).Select(kv => kv.Key).ToList())
                cache.Remove(extra);
    }

    /// <summary>R2Z2 live feed: the newest sequence number.</summary>
    public async Task<long> LiveSequenceAsync(CancellationToken ct)
    {
        using var response = await GetLiveAsync("sequence", ct);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("sequence", out var value)
            || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var sequence) || sequence is <= 0 or long.MaxValue)
            throw new JsonException("Invalid R2Z2 sequence.");
        return sequence;
    }

    /// <summary>R2Z2 live feed: one killmail by sequence, or null if it does not exist yet.</summary>
    public async Task<LiveKill?> LiveKillAsync(long sequence, CancellationToken ct)
    {
        using var response = await GetLiveAsync(sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await JsonSerializer.DeserializeAsync<LiveKill>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct)
            ?? throw new JsonException("Missing R2Z2 killmail.");
    }

    private async Task<HttpResponseMessage> GetLiveAsync(string file, CancellationToken ct)
    {
        await _liveGate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_liveRetryAt > now) throw new ZkillBusyException(_liveBusyStatus, _liveRetryAt - now);

            // Both R2Z2 files share the 15 requests/sec/IP limit.
            var wait = _liveLast.AddMilliseconds(100) - now;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct);
            _liveLast = _time.GetUtcNow();
            var response = await _http.GetAsync($"https://r2z2.zkillboard.com/ephemeral/{file}.json", ct);
            try
            {
                ThrowIfBusy(response);
                return response;
            }
            catch (ZkillBusyException busy)
            {
                response.Dispose();
                if (busy.RetryAfter is { } retry && retry > TimeSpan.Zero)
                {
                    _liveBusyStatus = busy.Status;
                    _liveRetryAt = _time.GetUtcNow() + retry;
                }
                throw;
            }
        }
        finally
        {
            _liveGate.Release();
        }
    }

    /// <summary>Throttled or the service is struggling: the caller must back off, not move on.</summary>
    private void ThrowIfBusy(HttpResponseMessage response)
    {
        if ((int)response.StatusCode is 403 or 420 or 429 || (int)response.StatusCode >= 500)
            throw new ZkillBusyException((int)response.StatusCode, response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } d ? d - _time.GetUtcNow() : null));
    }

    /// <summary>
    /// zKillboard's activity heatmap for one system: kills per day of week (0 = Sunday) and UTC hour
    /// over roughly the last 90 days, as the stats endpoint gives it (days as arrays or as objects
    /// keyed by hour). Not cached here: <see cref="HazardPriorStore"/>
    /// keeps the result for a week. At most one call a second, through the same gate as the others.
    /// </summary>
    public async Task<JsonElement> SystemActivityAsync(long systemId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var response = await GetRestAsync($"https://zkillboard.com/api/stats/solarSystemID/{systemId}/", 1000, ct);
            response.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("activity", out var activity))
                throw new JsonException("Missing zKillboard activity heatmap.");
            return activity.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Losses (newest first): "characterID/123/shipTypeID/456" or "shipTypeID/456".</summary>
    public async Task<List<ZkillKill>> LossesAsync(string filter, CancellationToken ct)
        => (await ListAsync($"https://zkillboard.com/api/losses/{filter.Trim('/')}/", ct)).Kills;

    /// <summary>Kills (newest first): "corporationID/123", "allianceID/456". Entries carry the id and hash, not the attackers.</summary>
    public async Task<List<ZkillKill>> KillsAsync(string filter, CancellationToken ct)
        => (await ListAsync($"https://zkillboard.com/api/kills/{filter.Trim('/')}/", ct)).Kills;

    private async Task<(DateTimeOffset At, List<ZkillKill> Kills)> ListAsync(string url, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(url, out var hit) && hit.At > _time.GetUtcNow().AddMinutes(-30))
                return hit;
            using var response = await GetRestAsync(url, 500, ct);
            response.EnsureSuccessStatusCode();
            var kills = await JsonSerializer.DeserializeAsync<List<ZkillKill>>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct)
                ?? throw new JsonException("Missing zKillboard kill list.");
            var list = _cache[url] = (_time.GetUtcNow(), kills);
            Prune(_cache, TimeSpan.FromMinutes(30));
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ZkillRecentKills> RecentKillsAsync(long systemId, int pastSeconds, CancellationToken ct)
    {
        // zKillboard requires pastSeconds to be a multiple of 3600
        var seconds = Math.Clamp(pastSeconds / 3600 * 3600, 3600, 604800);
        var url = $"https://zkillboard.com/api/kills/systemID/{systemId}/pastSeconds/{seconds}/";
        lock (_recent)
            if (Cached() is { } page) return page;
        await _recentGate.WaitAsync(ct);
        try
        {
            lock (_recent)
                if (Cached() is { } pending) return pending;

            using var response = await GetRestAsync(url, 500, ct);
            response.EnsureSuccessStatusCode();
            var received = _time.GetUtcNow();
            var observed = response.Headers.Age is { } age ? received - age : received;
            if (response.Headers.Date is { } date && date < observed) observed = date;
            var kills = await JsonSerializer.DeserializeAsync<List<ZkillKill>>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct)
                ?? throw new JsonException("Missing zKillboard kill list.");
            var result = new ZkillRecentKills(kills, IsPartial: kills.Count >= RestPageSize, Observed: observed.UtcDateTime);
            lock (_recent)
            {
                _recent[url] = (received, result);
                Prune(_recent, TimeSpan.FromMinutes(5));
            }
            return result;
        }
        finally
        {
            _recentGate.Release();
        }

        ZkillRecentKills? Cached() => _recent.TryGetValue(url, out var entry)
            && entry.At > _time.GetUtcNow().AddMinutes(-5) ? entry.Page : null;
    }

    // Space request starts while allowing slow responses to overlap.
    private async Task<HttpResponseMessage> GetRestAsync(string url, int spacingMilliseconds, CancellationToken ct)
    {
        Task<HttpResponseMessage> request;
        await _restSpacing.WaitAsync(ct);
        try
        {
            var wait = _last.AddMilliseconds(spacingMilliseconds) - _time.GetUtcNow();
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct);
            lock (_restState)
            {
                var now = _time.GetUtcNow();
                if (_restRetryAt > now) throw new ZkillBusyException(_restBusyStatus, _restRetryAt - now);
                _last = now;
                request = _http.GetAsync(url, ct);
            }
        }
        finally
        {
            _restSpacing.Release();
        }

        var response = await request;
        try
        {
            ThrowIfBusy(response);
            return response;
        }
        catch (ZkillBusyException busy)
        {
            response.Dispose();
            var pause = busy.RetryAfter is { } retry && retry > TimeSpan.Zero ? retry : TimeSpan.FromMinutes(1);
            lock (_restState)
            {
                var until = _time.GetUtcNow() + pause;
                if (until > _restRetryAt)
                {
                    _restBusyStatus = busy.Status;
                    _restRetryAt = until;
                }
            }
            throw new ZkillBusyException(busy.Status, pause);
        }
    }

}

public sealed record ZkillRecentKills(IReadOnlyList<ZkillKill> Kills, bool IsPartial, DateTime Observed);

/// <summary>zKillboard said "slow down" (429/403/420) or is failing (5xx); RetryAfter when it said how long.</summary>
public sealed class ZkillBusyException(int status, TimeSpan? retryAfter)
    : UpstreamUnavailableException("zKillboard", $"zKillboard is busy right now ({status}); try again in a minute.", status, retryAfter)
{
    public new int Status => status;
}
