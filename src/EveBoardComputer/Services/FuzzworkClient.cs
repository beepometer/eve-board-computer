using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace EveBoardComputer.Services;

/// <summary>One type's hub prices from Fuzzwork. Percentile prices average the best 5% by volume.</summary>
public sealed record FuzzworkQuote(double BuyPrice, double BuyVolume, double SellPrice, double SellVolume)
{
    public double HighestBid { get; init; }
    public double LowestAsk { get; init; }
}

/// <summary>
/// Fuzzwork's market aggregates (market.fuzzwork.co.uk), a free community service: requests in
/// chunks of <see cref="ChunkSize"/> types, answers kept <see cref="CacheFor"/> per station and type
/// so the contract scanner, the haul planner and the contract watcher do not ask twice.
/// </summary>
public sealed class FuzzworkClient(IHttpClientFactory httpFactory, TimeProvider? time = null)
{
    public const int ChunkSize = 200;
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    private const int MaxCached = 100_000;

    private readonly ConcurrentDictionary<(long Station, long Type), (DateTimeOffset At, FuzzworkQuote Quote)> _cache = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Quotes at one station for the given types (types Fuzzwork does not list are left out).</summary>
    public async Task<Dictionary<long, FuzzworkQuote>> AggregatesAsync(long station, IEnumerable<long> types, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var result = new Dictionary<long, FuzzworkQuote>();
        var missing = new List<long>();
        foreach (var t in types.Distinct())
        {
            if (_cache.TryGetValue((station, t), out var hit) && now - hit.At < CacheFor)
                result[t] = hit.Quote;
            else
                missing.Add(t);
        }

        if (missing.Count == 0) return result;
        using var http = ThirdPartyHttp.Create(httpFactory);
        foreach (var chunk in missing.Chunk(ChunkSize))
        {
            var url = $"https://market.fuzzwork.co.uk/aggregates/?station={station}&types={string.Join(',', chunk)}";
            string body;
            try
            {
                using var response = await http.GetAsync(url, ct);
                if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                    throw new UpstreamUnavailableException("Fuzzwork", "Fuzzwork rate limited market requests.",
                        429, ThirdPartyHttp.RetryAfter(response, DateTimeOffset.UtcNow));
                response.EnsureSuccessStatusCode();
                body = await response.Content.ReadAsStringAsync(ct);
            }
            catch (HttpRequestException ex)
            {
                throw new UpstreamUnavailableException("Fuzzwork",
                    $"Fuzzwork's market prices are unavailable right now{(ex.StatusCode is { } s ? $" ({(int)s})" : "")}; try again in a few minutes.",
                    ex.StatusCode is { } code ? (int)code : null, inner: ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new UpstreamUnavailableException("Fuzzwork", "Fuzzwork's market prices took too long to answer; try again in a few minutes.", inner: ex);
            }

            foreach (var (id, quote) in Parse(body))
            {
                result[id] = quote;
                _cache[(station, id)] = (now, quote);
            }
        }

        if (_cache.Count > MaxCached)
            foreach (var old in _cache.Where(kv => now - kv.Value.At >= CacheFor).Select(kv => kv.Key).ToList())
                _cache.TryRemove(old, out _);
        return result;
    }

    /// <summary>Fuzzwork's answer: {"34": {"buy": {"percentile": "4.9", "volume": "..."}, "sell": {...}}, ...}; numbers may be strings.</summary>
    internal static IEnumerable<(long Id, FuzzworkQuote Quote)> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<(long, FuzzworkQuote)>();
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("Fuzzwork answered something other than an object.");
        foreach (var p in doc.RootElement.EnumerateObject())
            if (long.TryParse(p.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                list.Add((id, new FuzzworkQuote(D(p.Value, "buy", "percentile"), D(p.Value, "buy", "volume"),
                    D(p.Value, "sell", "percentile"), D(p.Value, "sell", "volume"))
                {
                    HighestBid = D(p.Value, "buy", "max"),
                    LowestAsk = D(p.Value, "sell", "min")
                }));
        return list;
    }

    private static double D(JsonElement e, string side, string field)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(side, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(field, out var v)
           && double.TryParse(v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
}
