using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>zKillboard API client: identifying User-Agent, gzip, a short pause between calls, small in-memory cache.</summary>
public sealed class ZkillClient : IKillHistory
{
    private const int RestPageSize = 200;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly string? _historyFolder;
    private readonly Dictionary<string, (DateTimeOffset At, List<ZkillKill> Kills)> _cache = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _recentGate = new(4);
    private readonly SemaphoreSlim _restSpacing = new(1);
    private readonly object _restState = new();
    private readonly Dictionary<string, (DateTimeOffset At, ZkillRecentKills Page)> _recent = new();
    private readonly Dictionary<string, RecentFetch> _recentFetches = new();
    private readonly Dictionary<long, (DateTimeOffset At, ConstellationSnapshot Value)> _constellationHistory = new();

    private sealed record ConstellationSnapshot(DateTime From, DateTime Through, List<ZkillKill> Kills);

    private sealed class RecentFetch
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<ZkillRecentKills> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
    }
    private DateTimeOffset _last = DateTimeOffset.MinValue;
    private DateTimeOffset _restRetryAt;
    private int _restBusyStatus;
    private readonly SemaphoreSlim _liveGate = new(1, 1);
    private DateTimeOffset _liveLast = DateTimeOffset.MinValue;
    private DateTimeOffset _liveRetryAt;
    private int _liveBusyStatus;

    public ZkillClient(HttpClient http, TimeProvider? time = null, DataPathOptions? paths = null)
    {
        _http = http;
        _time = time ?? TimeProvider.System;
        _historyFolder = paths is null ? null : Path.Combine(paths.Root, "zkill-history");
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

    /// <summary>Keep at most 200 entries (newest first), with an optional age limit.</summary>
    private void Prune<TKey, TValue>(Dictionary<TKey, (DateTimeOffset At, TValue Value)> cache, TimeSpan? age = null) where TKey : notnull
    {
        if (age is { } limit)
        {
            var cutoff = _time.GetUtcNow() - limit;
            foreach (var old in cache.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToList())
                cache.Remove(old);
        }
        if (cache.Count > 200)
            foreach (var extra in cache.OrderBy(kv => kv.Value.At).Take(cache.Count - 200).Select(kv => kv.Key).ToList())
                cache.Remove(extra);
    }

    /// <summary>R2Z2 live feed: the advertised starting file, updated in batches.</summary>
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

    /// <summary>R2Z2 live feed: one killmail by sequence or an observation of its absence.</summary>
    public async Task<KillFeedRead> LiveKillAsync(long sequence, CancellationToken ct)
    {
        using var response = await GetLiveAsync(sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            var now = _time.GetUtcNow();
            var observed = response.Headers.CacheControl?.NoStore == true && response.Headers.Age.GetValueOrDefault() == TimeSpan.Zero
                && response.Headers.Date is { } date ? (date < now ? date : now).UtcDateTime : (DateTime?)null;
            return new(null, observed);
        }
        response.EnsureSuccessStatusCode();
        var kill = await JsonSerializer.DeserializeAsync<LiveKill>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct)
            ?? throw new JsonException("Missing R2Z2 killmail.");
        return new(kill);
    }

    private async Task<HttpResponseMessage> GetLiveAsync(string file, CancellationToken ct)
    {
        await _liveGate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            if (_liveRetryAt > now) throw new ZkillBusyException(_liveBusyStatus, _liveRetryAt - now, file);

            // Leave room under the shared 15 requests/sec/IP limit during catch-up.
            var wait = _liveLast.AddMilliseconds(250) - now;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct);
            _liveLast = _time.GetUtcNow();
            var response = await _http.GetAsync($"https://r2z2.zkillboard.com/ephemeral/{file}.json", ct);
            try
            {
                ThrowIfBusy(response, file);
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
    private void ThrowIfBusy(HttpResponseMessage response, string? file = null)
    {
        if ((int)response.StatusCode is 403 or 420 or 429 || (int)response.StatusCode >= 500)
            throw new ZkillBusyException((int)response.StatusCode, response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } d ? d - _time.GetUtcNow() : null), file);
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

    /// <summary>Losses (newest first): "characterID/123" or "shipTypeID/456".</summary>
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

    public Task<ZkillRecentKills> RecentKillsAsync(long systemId, int pastSeconds, CancellationToken ct)
        => RecentKillsAsync("systemID", systemId, pastSeconds, ct);

    internal async Task<ZkillRecentKills> RecentSystemKillsAsync(SdeLite map, long system, int pastSeconds, CancellationToken ct)
    {
        if (map.Systems.GetValueOrDefault(system)?.ConstellationId is not (> 0 and var constellation))
            throw new JsonException("Missing constellation for kill lookup.");
        var page = await RecentKillsAsync("constellationID", constellation, pastSeconds, ct);
        if (page.Kills.Any(kill => kill is null || map.Systems.GetValueOrDefault(kill.SolarSystemId)?.ConstellationId != constellation))
            throw new JsonException("Invalid constellation kill list.");
        var now = _time.GetUtcNow().UtcDateTime;
        if (!page.IsPartial && CompleteRows(page.Kills, now))
            SaveConstellationHistory(constellation,
                new(now.AddSeconds(-RecentSeconds(pastSeconds)), page.CoverageThrough, page.Kills.ToList()));
        return page with { Kills = page.Kills.Where(kill => kill.SolarSystemId == system).ToList() };
    }

    internal async Task<ZkillRecentKills> RecentSystemKillWindowAsync(SdeLite map, long system, TimeSpan window, CancellationToken ct)
    {
        var seconds = (int)Math.Ceiling((window + HistoryDelay).TotalHours) * 3600;
        var page = await RecentSystemKillsAsync(map, system, seconds, ct);
        var through = page.CoverageThrough;
        var from = through - window;
        return page with
        {
            Kills = page.Kills.Where(kill => kill.KillmailTime >= from && kill.KillmailTime <= through).ToList(),
            IsPartial = page.IsPartial || page.Kills.Any(kill => kill.KillmailTime == default)
        };
    }

    private async Task<ZkillRecentKills> RecentKillsAsync(string entity, long id, int pastSeconds, CancellationToken ct)
    {
        var seconds = RecentSeconds(pastSeconds);
        var url = FormattableString.Invariant($"https://zkillboard.com/api/kills/{entity}/{id}/pastSeconds/{seconds}/");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            RecentFetch fetch;
            bool start;
            lock (_recent)
            {
                if (_recent.TryGetValue(url, out var cached) && cached.At > _time.GetUtcNow().AddMinutes(-5))
                    return cached.Page;

                start = !_recentFetches.TryGetValue(url, out var current);
                fetch = current ?? (_recentFetches[url] = new RecentFetch());
                fetch.Waiters++;
            }

            if (start) _ = FetchRecentAsync(url, fetch);
            var result = fetch.Result.Task;
            try { return await result.WaitAsync(ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && result.IsCanceled)
            {
                // This caller joined a fetch after its last waiter had already cancelled.
            }
            finally
            {
                lock (_recent)
                    if (--fetch.Waiters == 0 && !result.IsCompleted)
                        fetch.Stop.Cancel();
            }
        }
    }

    // zKillboard requires pastSeconds to be a multiple of 3600.
    private static int RecentSeconds(int pastSeconds) => Math.Clamp(pastSeconds / 3600 * 3600, 3600, 604800);

    private async Task FetchRecentAsync(string url, RecentFetch fetch)
    {
        try
        {
            var (received, page) = await LoadRecentAsync(url, fetch.Stop.Token);
            lock (_recent)
            {
                // An expired snapshot still guards against a refresh served from an older upstream cache.
                if (_recent.TryGetValue(url, out var prior) && prior.Page.Observed > page.Observed)
                    page = prior.Page;
                else
                {
                    _recent[url] = (received, page);
                    Prune(_recent);
                }
                _recentFetches.Remove(url);
                fetch.Result.SetResult(page);
                fetch.Stop.Dispose();
            }
        }
        catch (Exception ex)
        {
            lock (_recent)
            {
                _recentFetches.Remove(url);
                if (fetch.Stop.IsCancellationRequested)
                    fetch.Result.SetCanceled(fetch.Stop.Token);
                else
                {
                    fetch.Result.SetException(ex);
                    _ = fetch.Result.Task.Exception;
                }
                fetch.Stop.Dispose();
            }
        }
    }

    private async Task<(DateTimeOffset Received, ZkillRecentKills Page)> LoadRecentAsync(string url, CancellationToken ct)
    {
        await _recentGate.WaitAsync(ct);
        try
        {
            using var response = await GetRestAsync(url, 500, ct);
            response.EnsureSuccessStatusCode();
            var received = _time.GetUtcNow();
            var observed = RestObservedAt(response, received);
            var kills = await JsonSerializer.DeserializeAsync<List<ZkillKill>>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct)
                ?? throw new JsonException("Missing zKillboard kill list.");
            return (received, new(kills, IsPartial: kills.Count >= RestPageSize, Observed: observed));
        }
        finally
        {
            _recentGate.Release();
        }
    }

    private static DateTime RestObservedAt(HttpResponseMessage response, DateTimeOffset received)
    {
        var observed = received - (response.Headers.Age ?? TimeSpan.Zero);
        if (response.Headers.Date is { } date && date < observed) observed = date;
        if (response.Content.Headers.LastModified is { } modified && modified < observed) observed = modified;
        if (response.Content.Headers.Expires is { } expires && response.Headers.CacheControl?.MaxAge is { } ttl
            && expires - ttl < observed)
            observed = expires - ttl;
        return observed.UtcDateTime;
    }

    // The public killmail query withholds the newest five minutes. Its time filter is
    // hour-granular, so request a wider interval and filter the returned kill times.
    internal static readonly TimeSpan HistoryDelay = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<LiveKill>?> FetchAsync(long constellation, IReadOnlySet<long> systems, DateTime from, DateTime through, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Cached(constellation, systems, from, through) is { } cached && cached.From == from && cached.Through == through)
            return cached.Kills;

        var hours = Math.Max(1, (int)Math.Ceiling((_time.GetUtcNow().UtcDateTime - from).TotalHours) + 1);
        var kills = new List<LiveKill>();
        var ids = new HashSet<long>();
        for (var page = 1; page <= 100; page++)
        {
            var url = FormattableString.Invariant(
                $"https://zkillboard.com/api/constellationID/{constellation}/pastSeconds/{hours * 3600}/page/{page}/");
            using var response = await GetRestAsync(url, 1000, ct);
            response.EnsureSuccessStatusCode();

            var now = _time.GetUtcNow();
            if (RestObservedAt(response, now) - HistoryDelay < through) return null;

            var rows = await JsonSerializer.DeserializeAsync<List<ZkillKill>>(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct)
                ?? throw new JsonException("Missing zKillboard kill list.");
            foreach (var kill in rows)
            {
                if (kill is not { KillmailId: > 0, Attackers: not null } || !systems.Contains(kill.SolarSystemId)
                    || kill.KillmailTime == default || kill.KillmailTime > now.UtcDateTime
                    || kill.Attackers.Any(attacker => attacker is null) || !ids.Add(kill.KillmailId))
                    return null;

                if (kill.KillmailTime < from || kill.KillmailTime > through) continue;
                kills.Add(ToLiveKill(kill));
            }
            if (rows.Count < RestPageSize) return kills;
        }
        return null;
    }

    private static LiveKill ToLiveKill(ZkillKill kill) => new()
    {
        KillmailId = kill.KillmailId,
        Esi = new LiveKillEsi
        {
            KillmailId = kill.KillmailId, SolarSystemId = kill.SolarSystemId, KillmailTime = kill.KillmailTime,
            Victim = kill.Victim, Attackers = kill.Attackers
        },
        Zkb = kill.Zkb
    };

    private static bool CompleteRows(IReadOnlyList<ZkillKill> kills, DateTime now) => kills.Count < RestPageSize
        && kills.All(kill => kill is { KillmailId: > 0, Attackers: not null } && kill.KillmailTime != default
            && kill.KillmailTime <= now && kill.Attackers.All(attacker => attacker is not null))
        && kills.Select(kill => kill.KillmailId).Distinct().Count() == kills.Count;

    private string? HistoryFile(long constellation) => _historyFolder is null ? null
        : Path.Combine(_historyFolder, FormattableString.Invariant($"{constellation}.json"));

    private void SaveConstellationHistory(long constellation, ConstellationSnapshot snapshot)
    {
        lock (_recent)
        {
            if (_constellationHistory.TryGetValue(constellation, out var hit)
                && (hit.Value.Through > snapshot.Through || hit.Value.Through == snapshot.Through && hit.Value.From <= snapshot.From))
                return;
            _constellationHistory[constellation] = (_time.GetUtcNow(), snapshot);
            Prune(_constellationHistory);
        }
        if (HistoryFile(constellation) is not { } path) return;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            DataPathOptions.CreatePrivateDirectory(_historyFolder!);
            DataPathOptions.WritePrivateText(temp, JsonSerializer.Serialize(snapshot));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    public KillHistoryWindow? Cached(long constellation, IReadOnlySet<long> systems, DateTime from, DateTime through)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        ConstellationSnapshot? snapshot;
        lock (_recent) snapshot = _constellationHistory.GetValueOrDefault(constellation).Value;
        if (SpansGap(snapshot)) return Slice(snapshot!);
        if (HistoryFile(constellation) is { } path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var shared = JsonSerializer.Deserialize<ConstellationSnapshot>(file);
                if (Usable(shared) && (!Usable(snapshot) || shared!.Through > snapshot!.Through || SpansGap(shared)))
                    snapshot = shared;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return Usable(snapshot) ? Slice(snapshot!) : null;

        KillHistoryWindow Slice(ConstellationSnapshot source)
        {
            var start = source.From > from ? source.From : from;
            var end = source.Through < through ? source.Through : through;
            return new(start, end, source.Kills.Where(kill => kill.KillmailTime >= start && kill.KillmailTime <= end)
                .Select(ToLiveKill).ToList());
        }

        bool SpansGap(ConstellationSnapshot? candidate) => Usable(candidate) && candidate!.From <= from && candidate.Through >= through;

        bool Usable(ConstellationSnapshot? candidate) => candidate is { Kills: not null }
            && candidate.From < through && candidate.Through > from && candidate.From < candidate.Through
            && candidate.Through <= now - HistoryDelay
            && CompleteRows(candidate.Kills, now) && candidate.Kills.All(kill => systems.Contains(kill.SolarSystemId));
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

public sealed record ZkillRecentKills(IReadOnlyList<ZkillKill> Kills, bool IsPartial, DateTime Observed)
{
    internal DateTime CoverageThrough => Observed - ZkillClient.HistoryDelay;
}

/// <summary>zKillboard said "slow down" (429/403/420) or is failing (5xx); RetryAfter when it said how long.</summary>
public sealed class ZkillBusyException(int status, TimeSpan? retryAfter, string? file = null)
    : UpstreamUnavailableException("zKillboard", file is null ? $"zKillboard is busy right now ({status}); try again in a minute."
        : $"GET /ephemeral/{file}.json returned {status}.", status, retryAfter)
{
    public new int Status => status;
}
