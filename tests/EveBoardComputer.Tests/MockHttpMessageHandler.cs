using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace EveBoardComputer.Tests;

/// <summary>
/// A delegating handler that returns pre-configured responses for testing.
/// </summary>
public sealed class MockHttpMessageHandler : DelegatingHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new();
    private readonly List<HttpRequestMessage> _requests = new();

    private readonly List<string?> _bodies = new();
    private readonly List<long?> _contentLengths = new();

    public IReadOnlyList<HttpRequestMessage> Requests => _requests;
    public HttpRequestMessage LastRequest => _requests[^1];
    internal Func<HttpRequestMessage, CancellationToken, Task>? BeforeResponse { get; set; }

    /// <summary>Request bodies captured at send time (the client disposes requests afterwards).</summary>
    public IReadOnlyList<string?> RequestBodies => _bodies;

    /// <summary>Content lengths before reading and buffering the request bodies.</summary>
    public IReadOnlyList<long?> RequestContentLengths => _contentLengths;

    /// <summary>Queue a response to be returned on the next SendAsync call.</summary>
    public MockHttpMessageHandler QueueResponse(HttpResponseMessage response)
    {
        _responses.Enqueue(response);
        return this;
    }

    public MockHttpMessageHandler QueueResponse(HttpStatusCode statusCode, object? body = null, string? etag = null, TimeSpan? expiresIn = null,
        int? pages = null, string? cacheControl = null, TimeSpan? age = null, DateTimeOffset? lastModified = null)
    {
        var response = new HttpResponseMessage(statusCode);
        if (pages is not null)
        {
            response.Headers.TryAddWithoutValidation("X-Pages", pages.Value.ToString());
        }
        if (body is not null)
        {
            response.Content = new StringContent(
                JsonSerializer.Serialize(body),
                Encoding.UTF8,
                "application/json");
        }
        if (expiresIn is { } expires) response.Content.Headers.Expires = DateTimeOffset.UtcNow.Add(expires);
        if (cacheControl is not null) response.Headers.CacheControl = CacheControlHeaderValue.Parse(cacheControl);
        if (lastModified is { } modified) response.Content.Headers.LastModified = modified;
        response.Headers.Age = age;
        if (etag is not null)
        {
            response.Headers.ETag = new EntityTagHeaderValue($"\"{etag}\"");
        }
        // Default ESI headers
        response.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Remain", "100");
        response.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Reset", "60");

        return QueueResponse(response);
    }

    /// <summary>Queue a 200 OK JSON response carrying ESI's rate-limit headers.</summary>
    public MockHttpMessageHandler QueueWithRateLimit<T>(T body, string group, int remaining, string limit)
    {
        QueueResponse(HttpStatusCode.OK, body);
        var response = _responses.Last();
        response.Headers.TryAddWithoutValidation("X-Ratelimit-Group", group);
        response.Headers.TryAddWithoutValidation("X-Ratelimit-Remaining", remaining.ToString());
        response.Headers.TryAddWithoutValidation("X-Ratelimit-Limit", limit);
        return this;
    }

    /// <summary>Queue a 200 OK response with a JSON body.</summary>
    public MockHttpMessageHandler QueueJsonResponse<T>(T body, string? etag = null, TimeSpan? expiresIn = null, int? pages = null)
        => QueueResponse(HttpStatusCode.OK, body, etag, expiresIn, pages);

    /// <summary>Queue a 404 Not Found response.</summary>
    public MockHttpMessageHandler Queue404()
        => QueueResponse(HttpStatusCode.NotFound);

    /// <summary>Queue a single 429 Too Many Requests response.</summary>
    public MockHttpMessageHandler Queue429(TimeSpan? retryAfter = null)
    {
        var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter ?? TimeSpan.FromMilliseconds(10));
        rateLimited.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Remain", "100");
        rateLimited.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Reset", "60");
        _responses.Enqueue(rateLimited);
        return this;
    }

    /// <summary>Queue a 304 Not Modified response.</summary>
    public MockHttpMessageHandler Queue304()
    {
        var response = new HttpResponseMessage(HttpStatusCode.NotModified);
        response.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Remain", "100");
        response.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Reset", "60");
        _responses.Enqueue(response);
        return this;
    }

    /// <summary>Queue a 429 Too Many Requests response followed by a success response.</summary>
    public MockHttpMessageHandler Queue429ThenSuccess<T>(T body)
    {
        var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
        rateLimited.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Remain", "100");
        rateLimited.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Reset", "60");
        _responses.Enqueue(rateLimited);
        QueueJsonResponse(body);
        return this;
    }

    /// <summary>Queue a 500 Internal Server Error response.</summary>
    public MockHttpMessageHandler Queue500()
    {
        var error = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        error.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Remain", "95");
        error.Headers.TryAddWithoutValidation("X-ESI-Error-Limit-Reset", "60");
        _responses.Enqueue(error);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var contentLength = request.Content?.Headers.ContentLength;
        var body = request.Content is { } content ? await content.ReadAsStringAsync(cancellationToken) : null;
        HttpResponseMessage response;
        lock (_requests)
        {
            _requests.Add(request);
            _bodies.Add(body);
            _contentLengths.Add(contentLength);
            if (_responses.Count == 0)
                throw new InvalidOperationException($"No queued response for {request.Method} {request.RequestUri}");
            response = _responses.Dequeue();
        }
        if (BeforeResponse is { } before) await before(request, cancellationToken);
        return response;
    }
}
