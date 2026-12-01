using System.Collections.Concurrent;
using System.Net;

namespace EveBoardComputer.Services;

/// <summary>
/// The HTTP client for community and other third-party services (Fuzzwork, EVE University wiki,
/// EVE-Scout, EVE-KILL, Mokaam, EVE Tycoon, CCP's news feed and SDE change lists): its own timeout,
/// the app's User-Agent, gzip, and a polite gap between requests to the same host. Registered in
/// Program.cs under <see cref="Name"/>; zKillboard keeps its own client (<see cref="ZkillClient"/>).
/// </summary>
public static class ThirdPartyHttp
{
    public const string Name = "ThirdParty";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static HttpClient Create(IHttpClientFactory factory) => factory.CreateClient(Name);

    public static void Configure(HttpClient http, string userAgent)
    {
        http.Timeout = Timeout;
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public static HttpMessageHandler PrimaryHandler() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15)
    };

    internal static TimeSpan RetryAfter(HttpResponseMessage response, DateTimeOffset now)
        => response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is { } at ? at - now : TimeSpan.FromMinutes(1));

    /// <summary>Least time between the starts of two requests to one host. Free services first.</summary>
    internal static TimeSpan GapFor(string host) => host switch
    {
        "abyssal.space" or "www.qsna.eu" => TimeSpan.FromSeconds(1),
        "www.eveonline.com" => TimeSpan.FromMilliseconds(350),
        "market.fuzzwork.co.uk" => TimeSpan.FromMilliseconds(150),
        "eve-kill.com" => TimeSpan.FromMilliseconds(120),
        "mokaam.dk" or "evetycoon.com" => TimeSpan.FromMilliseconds(100),
        _ => TimeSpan.FromMilliseconds(50)
    };
}

/// <summary>Spaces requests per host and observes shared cooldowns across handler lifetimes.</summary>
public sealed class ThirdPartyPacing : DelegatingHandler
{
    private sealed class HostGate
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public DateTimeOffset Next;
        public DateTimeOffset RetryAt;
    }

    private static readonly ConcurrentDictionary<string, HostGate> Hosts = new(StringComparer.OrdinalIgnoreCase);

    public ThirdPartyPacing() { }

    public ThirdPartyPacing(HttpMessageHandler inner) : base(inner) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { } uri) return await base.SendAsync(request, ct);
        var gate = Hosts.GetOrAdd(uri.Host, _ => new HostGate());
        await gate.Lock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (gate.RetryAt > now)
            {
                var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request };
                throttled.Headers.RetryAfter = new(gate.RetryAt);
                return throttled;
            }
            var wait = gate.Next - now;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            gate.Next = DateTimeOffset.UtcNow + ThirdPartyHttp.GapFor(uri.Host);
            var response = await base.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                now = DateTimeOffset.UtcNow;
                var delay = ThirdPartyHttp.RetryAfter(response, now);
                gate.RetryAt = now + (delay > TimeSpan.Zero ? delay : ThirdPartyHttp.GapFor(uri.Host));
            }
            return response;
        }
        finally { gate.Lock.Release(); }
    }
}
