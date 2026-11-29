using System.Text.Json;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>zKillboard API client: identifying User-Agent, gzip, a short pause between calls, small in-memory cache.</summary>
public sealed class ZkillClient
{
    private readonly HttpClient _http;
    private readonly Dictionary<string, (DateTimeOffset At, List<ZkillKill> Kills)> _cache = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    public ZkillClient(HttpClient http) => _http = http;

    private readonly Dictionary<long, (DateTimeOffset At, JsonElement Stats)> _statsCache = new();

    /// <summary>zKillboard character stats (danger/gang ratio, recent ships, 7-day activity). Cached 30 minutes.</summary>
    public async Task<JsonElement> CharacterStatsAsync(long characterId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_statsCache.TryGetValue(characterId, out var hit) && hit.At > DateTimeOffset.UtcNow.AddMinutes(-30))
                return hit.Stats;
            var wait = _last.AddMilliseconds(350) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _last = DateTimeOffset.UtcNow;
            using var response = await _http.GetAsync($"https://zkillboard.com/api/stats/characterID/{characterId}/", ct);
            response.EnsureSuccessStatusCode();
            var stats = await JsonSerializer.DeserializeAsync<JsonElement>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            _statsCache[characterId] = (DateTimeOffset.UtcNow, stats);
            Prune(_statsCache, TimeSpan.FromMinutes(30));
            return stats;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>R2Z2 live feed: the newest sequence number.</summary>
    /// <summary>Drop entries older than <paramref name="age"/>, and keep at most 200 (newest first).</summary>
    private static void Prune<TKey, TValue>(Dictionary<TKey, (DateTimeOffset At, TValue Value)> cache, TimeSpan age) where TKey : notnull
    {
        foreach (var old in cache.Where(kv => kv.Value.At < DateTimeOffset.UtcNow - age).Select(kv => kv.Key).ToList())
            cache.Remove(old);
        if (cache.Count > 200)
            foreach (var extra in cache.OrderBy(kv => kv.Value.At).Take(cache.Count - 200).Select(kv => kv.Key).ToList())
                cache.Remove(extra);
    }

    public async Task<long> LiveSequenceAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await _http.GetStringAsync("https://r2z2.zkillboard.com/ephemeral/sequence.json", ct));
        return doc.RootElement.GetProperty("sequence").GetInt64();
    }

    /// <summary>R2Z2 live feed: one killmail by sequence, or null if it does not exist yet.</summary>
    public async Task<LiveKill?> LiveKillAsync(long sequence, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"https://r2z2.zkillboard.com/ephemeral/{sequence}.json", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        ThrowIfBusy(response);
        response.EnsureSuccessStatusCode();
        return await JsonSerializer.DeserializeAsync<LiveKill>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    /// <summary>Throttled or the service is struggling: the caller must back off, not move on.</summary>
    private static void ThrowIfBusy(HttpResponseMessage response)
    {
        if ((int)response.StatusCode is 403 or 420 or 429 || (int)response.StatusCode >= 500)
            throw new ZkillBusyException((int)response.StatusCode, response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } d ? d - DateTimeOffset.UtcNow : null));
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
            var wait = _last.AddMilliseconds(1000) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _last = DateTimeOffset.UtcNow;
            using var response = await _http.GetAsync($"https://zkillboard.com/api/stats/solarSystemID/{systemId}/", ct);
            ThrowIfBusy(response);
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
    public Task<List<ZkillKill>> LossesAsync(string filter, CancellationToken ct)
        => ListAsync($"https://zkillboard.com/api/losses/{filter.Trim('/')}/", ct);

    /// <summary>Kills (newest first): "corporationID/123", "allianceID/456". Entries carry the id and hash, not the attackers.</summary>
    public Task<List<ZkillKill>> KillsAsync(string filter, CancellationToken ct)
        => ListAsync($"https://zkillboard.com/api/kills/{filter.Trim('/')}/", ct);

    private async Task<List<ZkillKill>> ListAsync(string url, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(url, out var hit) && hit.At > DateTimeOffset.UtcNow.AddMinutes(-30))
                return hit.Kills;
            var wait = _last.AddMilliseconds(500) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _last = DateTimeOffset.UtcNow;
            using var response = await _http.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            var kills = await JsonSerializer.DeserializeAsync<List<ZkillKill>>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct) ?? [];
            _cache[url] = (DateTimeOffset.UtcNow, kills);
            Prune(_cache, TimeSpan.FromMinutes(30));
            return kills;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<ZkillKill>> RecentKillsAsync(long systemId, int pastSeconds, CancellationToken ct)
    {
        // zKillboard requires pastSeconds to be a multiple of 3600
        var seconds = Math.Clamp(pastSeconds / 3600 * 3600, 3600, 604800);
        var url = $"https://zkillboard.com/api/kills/systemID/{systemId}/pastSeconds/{seconds}/";
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(url, out var hit) && hit.At > DateTimeOffset.UtcNow.AddMinutes(-5))
                return hit.Kills;
            var wait = _last.AddMilliseconds(500) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _last = DateTimeOffset.UtcNow;
            using var response = await _http.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            var kills = await JsonSerializer.DeserializeAsync<List<ZkillKill>>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct) ?? [];
            _cache[url] = (DateTimeOffset.UtcNow, kills);
            Prune(_cache, TimeSpan.FromMinutes(30));
            return kills;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>zKillboard said "slow down" (429/403/420) or is failing (5xx); RetryAfter when it said how long.</summary>
public sealed class ZkillBusyException(int status, TimeSpan? retryAfter)
    : UpstreamUnavailableException("zKillboard", $"zKillboard is busy right now ({status}); try again in a minute.", status, retryAfter)
{
    public new int Status => status;
}
