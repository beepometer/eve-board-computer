using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Esi;

/// <summary>
/// Central HTTP client for ESI: identifying headers on every request,
/// HTTP caching (size-bounded), shared error-limit throttling,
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
    private readonly TimeProvider _time;
    private DateTimeOffset Now => _time.GetUtcNow();

    // Response cache, bounded by MaxCacheSizeBytes.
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
    private sealed record CachedResponse(string? ETag, byte[] Body, int? Pages)
    {
        public CacheControlHeaderValue? Policy { get; init; }
        public DateTimeOffset? Expires { get; init; }
        public DateTimeOffset? FreshUntil { get; init; }
        public DateTimeOffset ObservedAt { get; init; }
        public DateTimeOffset? ModifiedAt { get; init; }

        public EsiPage<T> Read<T>() => new(Deserialize<T>(Body), Pages ?? 1)
        {
            ObservedAt = ObservedAt, ModifiedAt = ModifiedAt, FreshUntil = FreshUntil, ExpiresAt = Expires
        };
    }

    private readonly record struct CacheKey(string Url, Caller Caller);

    public EsiClient(HttpClient httpClient, EsiClientOptions options, ILogger<EsiClient> logger, TimeProvider? time = null)
        : this(httpClient, options, logger, time,
            new MemoryCache(new MemoryCacheOptions { SizeLimit = options.MaxCacheSizeBytes }),
            new MemoryCache(new MemoryCacheOptions { SizeLimit = options.MaxBulkCacheSizeBytes }))
    {
    }

    internal EsiClient(HttpClient httpClient, EsiClientOptions options, ILogger<EsiClient> logger, TimeProvider? time,
        MemoryCache cache, MemoryCache bulkCache)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;

        _httpClient.BaseAddress = new Uri(_options.BaseUrl);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(_options.UserAgent);
        _httpClient.DefaultRequestHeaders.Add("X-Compatibility-Date", _options.CompatibilityDate);

        _cache = cache;
        _bulkCache = bulkCache;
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
        var route = new RateRoute("GET", Template(path));
        var caller = Caller.For(auth);
        var cacheKey = new CacheKey(url, caller);
        var cache = IsBulkRoute(path) ? _bulkCache : _cache;
        var cached = cache.Get<CachedResponse>(cacheKey);

        if (cached?.FreshUntil is { } expires && Now < expires)
        {
            _logger.LogDebug("ESI cache hit (fresh until {Expires}) for {Route}", expires, route.Template);
            return cached.Read<T>();
        }

        for (var attempt = 0; ; attempt++)
        {
            await WaitIfErrorLimitExhaustedAsync(ct);
            await GuardAsync(route, caller, ct);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (auth is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
            }
            if (cached?.ETag is not null)
            {
                request.Headers.IfNoneMatch.ParseAdd(cached.ETag);
            }

            using var response = await SendAsync(request, route.Template, ct);

            TrackErrorLimits(response);
            var retryAt = LearnRateLimit(response, route, caller);

            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                _logger.LogDebug("ESI cache hit (304) for {Route}", route.Template);
                var pages304 = ReadPages(response) ?? cached.Pages;
                return Cache(cache, cacheKey, response, cached with { Pages = pages304 }).Read<T>();
            }

            if (retryAt is { } deadline)
            {
                CheckRetry(deadline, attempt);
                continue;
            }

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
            {
                return new EsiPage<T>(default, 0);
            }

            await EnsureSuccessAsync(response, route.Template, ct);

            var body = await response.Content.ReadAsByteArrayAsync(ct);
            var pages = ReadPages(response);
            return Cache(cache, cacheKey, response, new CachedResponse(null, body, pages)).Read<T>();
        }
    }

    /// <summary>
    /// Perform a POST request to the ESI API. Returns null only for 404.
    /// </summary>
    public async Task<T?> PostAsync<T>(string path, object? content = null, CancellationToken ct = default)
    {
        var url = AppendDatasource(path);
        var route = new RateRoute("POST", Template(path));

        for (var attempt = 0; ; attempt++)
        {
            await WaitIfErrorLimitExhaustedAsync(ct);
            await GuardAsync(route, default, ct);

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            await SetJsonContentAsync(request, content, ct);

            using var response = await SendAsync(request, route.Template, ct);

            TrackErrorLimits(response);
            if (LearnRateLimit(response, route, default) is { } deadline)
            {
                CheckRetry(deadline, attempt);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return default;
            }

            await EnsureSuccessAsync(response, route.Template, ct);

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
        var route = new RateRoute(method.Method, Template(path));
        var caller = Caller.For(auth);
        for (var attempt = 0; ; attempt++)
        {
            await WaitIfErrorLimitExhaustedAsync(ct);
            await GuardAsync(route, caller, ct);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
            await SetJsonContentAsync(request, content, ct);

            using var response = await SendAsync(request, route.Template, ct);
            TrackErrorLimits(response);
            if (LearnRateLimit(response, route, caller) is { } deadline)
            {
                CheckRetry(deadline, attempt);
                continue;
            }
            await EnsureSuccessAsync(response, route.Template, ct);
            return await response.Content.ReadAsStringAsync(ct);
        }
    }

    private static async Task SetJsonContentAsync(HttpRequestMessage request, object? content, CancellationToken ct)
    {
        if (content is null)
            return;

        request.Content = JsonContent.Create(content);
        // ESI can read a chunked JSON body as empty. Buffer it so HTTP sends a Content-Length.
        await request.Content.LoadIntoBufferAsync(ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string route, CancellationToken ct)
    {
        try
        {
            return await _httpClient.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError("HTTP request failed for {Route}: {Error}", route, ex.HttpRequestError);
            throw new EsiApiException(0, $"Network error while calling ESI ({ex.HttpRequestError}).");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("HTTP request timed out after {Timeout}s for {Route}", _httpClient.Timeout.TotalSeconds, route);
            throw new EsiApiException(0, $"ESI request timed out after {_httpClient.Timeout.TotalSeconds:0}s.");
        }
    }

    private void CheckRetry(DateTimeOffset deadline, int attempt)
    {
        if (attempt >= MaxRetries || deadline - Now > MaxRetryDelay)
            throw RateLimited(deadline);
    }

    private static EsiApiException RateLimited(DateTimeOffset deadline)
        => new(429, $"ESI rate limit exceeded. Retry after {deadline:O}.", deadline);

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string route, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = (int)response.StatusCode;
        _logger.LogError("ESI error {StatusCode} for {Route}", status, route);
        var notTradable = status == 400 && route == "/markets/{}/history" && await MarketTypeNotTradable(response, ct);
        throw new EsiApiException(status, status >= 500
            ? $"ESI server error {status}."
            : $"ESI rejected the request ({status} {response.StatusCode}).")
        {
            MarketTypeNotTradable = notTradable
        };
    }

    private static async Task<bool> MarketTypeNotTradable(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String && error.ValueEquals("Type not tradable on market!");
        }
        catch (JsonException) { return false; }
    }

    // Each hit deserializes a fresh object: callers may sort or edit what they get back,
    // so a shared memoized instance would leak one caller's changes into the next.
    private static T? Deserialize<T>(byte[] body) => JsonSerializer.Deserialize<T>(body, JsonOptions);

    private CachedResponse Cache(MemoryCache cache, CacheKey key, HttpResponseMessage response, CachedResponse entry)
    {
        var policy = response.Headers.CacheControl ?? entry.Policy;
        var expires = response.Content.Headers.Expires ?? entry.Expires;
        var etag = response.Headers.ETag?.ToString() ?? entry.ETag;
        var now = Now;
        var date = response.Headers.Date ?? now;
        var age = response.Headers.Age ?? TimeSpan.Zero;
        if (now - date > age) age = now - date;
        TimeSpan? lifetime = policy?.MaxAge ?? (expires - date);
        DateTimeOffset? freshUntil = policy?.NoCache != true && lifetime is { } freshFor && freshFor > age
            ? now + (freshFor - age)
            : null;
        entry = entry with
        {
            ETag = etag, Policy = policy, Expires = expires, FreshUntil = freshUntil,
            ObservedAt = now - age, ModifiedAt = response.Content.Headers.LastModified ?? entry.ModifiedAt
        };
        if (policy?.NoStore == true || etag is null && freshUntil is null)
        {
            cache.Remove(key);
            return entry;
        }

        cache.Set(key, entry, new MemoryCacheEntryOptions
        {
            // In-memory footprint: UTF-8 body, UTF-16 key, plus entry overhead
            Size = entry.Body.Length + key.Url.Length * sizeof(char) + 64,
            SlidingExpiration = CacheSlidingExpiration
        });
        return entry;
    }

    private async Task WaitIfErrorLimitExhaustedAsync(CancellationToken ct)
    {
        TimeSpan delay;
        lock (_errorLimitLock)
        {
            var now = Now;
            if (_errorLimitRemaining > 5 || now >= _errorLimitReset)
            {
                return;
            }
            delay = _errorLimitReset - now;
        }

        _logger.LogWarning("ESI error limit nearly exhausted. Waiting {Delay}s before next request.", delay.TotalSeconds);
        await Task.Delay(delay, _time, ct);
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
                _errorLimitReset = Now.AddSeconds(resetSeconds.Value);
        }
    }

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
public sealed record EsiAuth(long CharacterId, string AccessToken, string? ApplicationId = null);

/// <summary>One ESI response plus the route's total page count (X-Pages).</summary>
public sealed record EsiPage<T>(T? Data, int TotalPages)
{
    public DateTimeOffset? ObservedAt { get; init; }
    public DateTimeOffset? ModifiedAt { get; init; }
    public DateTimeOffset? FreshUntil { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}
