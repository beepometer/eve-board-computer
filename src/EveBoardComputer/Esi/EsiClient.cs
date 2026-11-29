using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Esi;

/// <summary>
/// Central HTTP client for ESI: identifying headers on every request,
/// Expires + ETag caching (size-bounded), shared error-limit throttling,
/// and bounded 429 retries. Only 404 maps to a null result; other 4xx,
/// 5xx, and exhausted retries surface as <see cref="EsiApiException"/>.
/// </summary>
public sealed partial class EsiClient : IDisposable
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CacheSlidingExpiration = TimeSpan.FromHours(6);

    private readonly HttpClient _httpClient;
    private readonly EsiClientOptions _options;
    private readonly ILogger<EsiClient> _logger;

    // Response cache: URL → (ETag, UTF-8 body, Expires). Bounded by MaxCacheSizeBytes.
    private readonly MemoryCache _cache;

    // Bulk routes (public contract lists and contents) get their own, smaller cache so a
    // contract scan of a busy region cannot evict the small polled routes and their ETags.
    private readonly MemoryCache _bulkCache;

    // ESI error-limit state (shared across concurrent tool calls)
    private readonly object _errorLimitLock = new();
    private int _errorLimitRemaining = 100;
    private DateTimeOffset _errorLimitReset = DateTimeOffset.MinValue;

    /// <summary>The ESI compatibility date this build pins.</summary>
    public string CompatibilityDate => _options.CompatibilityDate;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    // The body stays as the UTF-8 bytes ESI sent: half the size of a string, and
    // System.Text.Json reads UTF-8 directly.
    private sealed record CachedResponse(string? ETag, byte[] Body, DateTimeOffset? Expires, int? Pages);

    public EsiClient(HttpClient httpClient, EsiClientOptions options, ILogger<EsiClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;

        _httpClient.BaseAddress = new Uri(_options.BaseUrl);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(_options.UserAgent);
        _httpClient.DefaultRequestHeaders.Add("X-Compatibility-Date", _options.CompatibilityDate);

        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = _options.MaxCacheSizeBytes });
        _bulkCache = new MemoryCache(new MemoryCacheOptions { SizeLimit = _options.MaxBulkCacheSizeBytes });
    }

    /// <summary>Routes whose responses go to the bulk cache instead of the shared one.</summary>
    internal static bool IsBulkRoute(string path)
        => path.StartsWith("/contracts/public/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Perform a GET request to the ESI API with caching and rate limit awareness.
    /// Returns null only for 404 (resource does not exist).
    /// </summary>
    public async Task<T?> GetAsync<T>(string path, CancellationToken ct = default)
        => (await GetPageAsync<T>(path, ct)).Data;

    /// <summary>
    /// GET that also reports ESI's X-Pages header (total pages for paginated
    /// routes; 1 when the route is not paginated). Data is null only for 404.
    /// </summary>
    public Task<EsiPage<T>> GetPageAsync<T>(string path, CancellationToken ct = default)
        => GetPageAsync<T>(path, null, ct);

    /// <summary>Authenticated GET (character endpoints). Returns null data only for 404.</summary>
    public async Task<T?> GetAsync<T>(string path, EsiAuth? auth, CancellationToken ct = default)
        => (await GetPageAsync<T>(path, auth, ct)).Data;

    /// <summary>
    /// GET with optional SSO bearer token. Authenticated responses are cached
    /// per character, so one character's data is never served to another.
    /// </summary>
    public async Task<EsiPage<T>> GetPageAsync<T>(string path, EsiAuth? auth, CancellationToken ct = default)
    {
        var url = AppendDatasource(path);
        var cacheKey = auth is null ? url : $"{url}#char={auth.CharacterId}";
        var cache = IsBulkRoute(path) ? _bulkCache : _cache;
        var cached = cache.Get<CachedResponse>(cacheKey);

        // Honor Expires: ESI forbids re-requesting a resource before its cache expiry.
        if (cached?.Expires is { } expires && DateTimeOffset.UtcNow < expires)
        {
            _logger.LogDebug("ESI cache hit (fresh until {Expires}) for {Url}", expires, url);
            return new EsiPage<T>(Deserialize<T>(cached.Body), cached.Pages ?? 1);
        }

        for (var attempt = 0; ; attempt++)
        {
            await GuardAsync("GET", path, ct);
            await WaitIfErrorLimitExhaustedAsync(ct);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (auth is not null)
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth.AccessToken);
            }
            if (cached?.ETag is not null)
            {
                request.Headers.IfNoneMatch.ParseAdd(cached.ETag);
            }

            using var response = await SendAsync(request, url, ct);

            TrackErrorLimits(response);
            TrackRateLimits(response, url);

            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                _logger.LogDebug("ESI cache hit (304) for {Url}", url);
                var pages304 = ReadPages(response) ?? cached.Pages;
                Cache(cache, cacheKey, cached with { Expires = response.Content.Headers.Expires, Pages = pages304 });
                return new EsiPage<T>(Deserialize<T>(cached.Body), pages304 ?? 1);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                await DelayForRetryOrThrowAsync(response, url, attempt, ct);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new EsiPage<T>(default, 0);
            }

            await EnsureSuccessAsync(response, url, ct);

            var body = await response.Content.ReadAsByteArrayAsync(ct);
            var etag = response.Headers.ETag?.Tag;
            var expiry = response.Content.Headers.Expires;
            var pages = ReadPages(response);
            if (etag is not null || expiry is not null)
            {
                Cache(cache, cacheKey, new CachedResponse(etag, body, expiry, pages));
            }

            return new EsiPage<T>(Deserialize<T>(body), pages ?? 1);
        }
    }

    /// <summary>
    /// Perform a POST request to the ESI API. Returns null only for 404.
    /// </summary>
    public async Task<T?> PostAsync<T>(string path, object? content = null, CancellationToken ct = default)
    {
        var url = AppendDatasource(path);

        for (var attempt = 0; ; attempt++)
        {
            await GuardAsync("POST", path, ct);
            await WaitIfErrorLimitExhaustedAsync(ct);

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (content is not null)
            {
                request.Content = JsonContent.Create(content);
            }

            using var response = await SendAsync(request, url, ct);

            TrackErrorLimits(response);
            TrackRateLimits(response, url);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                await DelayForRetryOrThrowAsync(response, url, attempt, ct);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return default;
            }

            await EnsureSuccessAsync(response, url, ct);

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct);
        }
    }

    /// <summary>
    /// Authenticated write (POST/PUT/DELETE) for in-game actions. Never cached.
    /// Returns the raw response body ("" for 204 No Content).
    /// </summary>
    public async Task<string> WriteAsync(HttpMethod method, string path, object? content, EsiAuth auth, CancellationToken ct = default)
    {
        var url = AppendDatasource(path);
        for (var attempt = 0; ; attempt++)
        {
            await GuardAsync(method.Method, path, ct);
            await WaitIfErrorLimitExhaustedAsync(ct);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth.AccessToken);
            if (content is not null)
                request.Content = JsonContent.Create(content);

            using var response = await SendAsync(request, url, ct);
            TrackErrorLimits(response);
            TrackRateLimits(response, url);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                await DelayForRetryOrThrowAsync(response, url, attempt, ct);
                continue;
            }
            await EnsureSuccessAsync(response, url, ct);
            return await response.Content.ReadAsStringAsync(ct);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string url, CancellationToken ct)
    {
        try
        {
            return await _httpClient.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "HTTP request failed for {Url}", url);
            throw new EsiApiException(0, $"network error while calling ESI: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("HTTP request timed out after {Timeout}s for {Url}", _httpClient.Timeout.TotalSeconds, url);
            throw new EsiApiException(0, $"ESI request timed out after {_httpClient.Timeout.TotalSeconds:0}s.");
        }
    }

    private async Task DelayForRetryOrThrowAsync(HttpResponseMessage response, string url, int attempt, CancellationToken ct)
    {
        if (attempt >= MaxRetries)
        {
            _logger.LogError("Rate limited on {Url}; giving up after {Attempts} attempts", url, attempt + 1);
            throw new EsiApiException(429, "ESI rate limit exceeded; retry later.");
        }

        var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
        if (retryAfter > MaxRetryDelay)
        {
            retryAfter = MaxRetryDelay;
        }
        _logger.LogWarning("Rate limited on {Url}. Retrying after {Seconds}s", url, retryAfter.TotalSeconds);
        await Task.Delay(retryAfter, ct);
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string url, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        if (status >= 500)
        {
            _logger.LogError("ESI server error {StatusCode} for {Url}", status, url);
            throw new EsiApiException(status, $"ESI server error {status} — the EVE API is having issues, retry later.");
        }

        var detail = await ReadErrorDetailAsync(response, ct);
        _logger.LogError("ESI client error {StatusCode} for {Url}: {Detail}", status, url, detail);
        throw new EsiApiException(status, $"ESI rejected the request ({status} {response.StatusCode}): {detail}");
    }

    private static async Task<string> ReadErrorDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            return body.Length > 200 ? body[..200] : body;
        }
        catch
        {
            return "(no error detail)";
        }
    }

    // Each hit deserializes a fresh object: callers may sort or edit what they get back,
    // so a shared memoized instance would leak one caller's changes into the next.
    private static T? Deserialize<T>(byte[] body) => JsonSerializer.Deserialize<T>(body, JsonOptions);

    private static void Cache(MemoryCache cache, string url, CachedResponse entry)
    {
        cache.Set(url, entry, new MemoryCacheEntryOptions
        {
            // In-memory footprint: UTF-8 body, UTF-16 key, plus entry overhead
            Size = entry.Body.Length + url.Length * sizeof(char) + 64,
            SlidingExpiration = CacheSlidingExpiration
        });
    }

    private async Task WaitIfErrorLimitExhaustedAsync(CancellationToken ct)
    {
        TimeSpan delay;
        lock (_errorLimitLock)
        {
            if (_errorLimitRemaining > 5 || DateTimeOffset.UtcNow >= _errorLimitReset)
            {
                return;
            }
            delay = _errorLimitReset - DateTimeOffset.UtcNow;
        }

        _logger.LogWarning("ESI error limit nearly exhausted. Waiting {Delay}s before next request.", delay.TotalSeconds);
        await Task.Delay(delay, ct);
    }

    private void TrackErrorLimits(HttpResponseMessage response)
    {
        int? remain = null;
        int? resetSeconds = null;

        if (response.Headers.TryGetValues("X-ESI-Error-Limit-Remain", out var remainValues)
            && int.TryParse(remainValues.FirstOrDefault(), out var r))
        {
            remain = r;
        }
        if (response.Headers.TryGetValues("X-ESI-Error-Limit-Reset", out var resetValues)
            && int.TryParse(resetValues.FirstOrDefault(), out var s))
        {
            resetSeconds = s;
        }

        if (remain is null && resetSeconds is null)
        {
            return;
        }

        lock (_errorLimitLock)
        {
            if (remain is not null)
                _errorLimitRemaining = remain.Value;
            if (resetSeconds is not null)
                _errorLimitReset = DateTimeOffset.UtcNow.AddSeconds(resetSeconds.Value);
        }
    }

    private void TrackRateLimits(HttpResponseMessage response, string url) => LearnBudget(response, url);

    private static int? ReadPages(HttpResponseMessage response)
        => response.Headers.TryGetValues("X-Pages", out var values)
           && int.TryParse(values.FirstOrDefault(), out var pages) ? pages : null;

    private string AppendDatasource(string path)
    {
        var separator = path.Contains('?') ? '&' : '?';
        return $"{path}{separator}datasource={_options.Datasource}";
    }

    public void Dispose()
    {
        _cache.Dispose();
        _bulkCache.Dispose();
    }
}

/// <summary>An SSO access token for one character.</summary>
public sealed record EsiAuth(long CharacterId, string AccessToken);

/// <summary>One ESI response plus the route's total page count (X-Pages).</summary>
public sealed record EsiPage<T>(T? Data, int TotalPages);
