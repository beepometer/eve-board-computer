using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace EveBoardComputer.Services;

public interface IEveCynoCamps
{
    IReadOnlyList<CynoCamp> Current { get; }
    Task RefreshAsync(IReadOnlyCollection<string> regions, CancellationToken ct);
}

public sealed record CynoCamp(long System, long Other, DateTime LastKill, DateTime Observed,
    int Kills, int Pods, CynoAttribution Attribution);

public sealed record CynoSource(string Name, string Url, string License);

public sealed record CynoAttribution(IReadOnlyList<CynoSource> Sources)
{
    public string Notice => "© 2014 Fenris Creations hf. All rights reserved. 'EVE', 'EVE Online', 'Fenris Creations', and all related logos and images are trademarks or registered trademarks of Fenris Creations hf. This material is used with limited permission of Fenris Creations. No official affiliation or endorsement by Fenris Creations is stated or implied. Created under the EVE Developer License Agreement.";

    internal string Credit => string.Join("\n", Sources.Select(source => $"{source.Name} · {source.Url}\n{source.License}").Append(Notice));
}

internal sealed class EveCynoCamps(HttpClient http, TimeProvider time) : IEveCynoCamps
{
    private const string Endpoint = "https://data.eve-cyno.dev/v1/tool/get_gate_camps";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _nextRequest;

    private sealed record CacheEntry(DateTimeOffset Expires, CynoCamp[] Camps);

    public IReadOnlyList<CynoCamp> Current
    {
        get
        {
            var now = time.GetUtcNow();
            lock (_cache)
                return _cache.Values.Where(entry => entry.Expires > now).SelectMany(entry => entry.Camps).ToArray();
        }
    }

    public async Task RefreshAsync(IReadOnlyCollection<string> regions, CancellationToken ct)
    {
        await _refresh.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            if (now < _nextRequest) return;
            string? region;
            lock (_cache)
            {
                foreach (var pair in _cache.Where(pair => pair.Value.Expires <= now
                    && !regions.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)).ToArray())
                    _cache.Remove(pair.Key);
                // The API takes one region per request. Give the least recently fetched region priority.
                region = regions.OrderBy(name => _cache.GetValueOrDefault(name)?.Expires ?? DateTimeOffset.MinValue)
                    .FirstOrDefault();
                if (region is null || _cache.GetValueOrDefault(region)?.Expires > now) return;
            }

            _nextRequest = now.AddSeconds(1);
            using var response = await http.PostAsJsonAsync(Endpoint, new { region_name = region, states = new[] { "likely_camp", "gank" } }, ct);
            if (!response.IsSuccessStatusCode)
            {
                now = time.GetUtcNow();
                var retry = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } at ? at - now : null);
                var delay = retry > TimeSpan.Zero ? retry.Value : Lifetime;
                _nextRequest = now + (delay > TimeSpan.FromSeconds(1) ? delay : TimeSpan.FromSeconds(1));
                throw new UpstreamUnavailableException("EVE-CYNO", $"Gate camps returned {(int)response.StatusCode}.",
                    (int)response.StatusCode, delay);
            }

            var envelope = await response.Content.ReadFromJsonAsync<Envelope>(ct);
            now = time.GetUtcNow();
            var rows = envelope?.Result?.Data is { Freshness: "current" } data ? data.Rows ?? [] : [];
            var attribution = new CynoAttribution(envelope?.Attribution ?? []);
            lock (_cache)
                _cache[region] = new(now + Lifetime, rows
                    .Where(row => row is { System: > 0, Other: > 0, State: "likely_camp" or "gank" }
                        && row.LastKill != default && row.LastKill <= now.UtcDateTime && attribution.Sources.Count > 0)
                    .Select(row => new CynoCamp(row.System, row.Other, row.LastKill, now.UtcDateTime,
                        row.Kills, row.Pods, attribution)).ToArray());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not UpstreamUnavailableException)
        {
            var retry = time.GetUtcNow() + Lifetime;
            if (_nextRequest < retry) _nextRequest = retry;
            throw;
        }
        finally { _refresh.Release(); }
    }

    private sealed record Envelope(Result? Result, CynoSource[]? Attribution);
    private sealed record Result(Snapshot? Data);
    private sealed record Snapshot(string? Freshness, Row[]? Rows);
    private sealed record Row(
        string State,
        [property: JsonPropertyName("from_system_id")] long System,
        [property: JsonPropertyName("to_system_id")] long Other,
        [property: JsonPropertyName("last_kill")] DateTime LastKill,
        [property: JsonPropertyName("ship_kills_60m")] int Kills,
        [property: JsonPropertyName("pod_kills_60m")] int Pods);
}
