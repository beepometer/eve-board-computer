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

    /// <summary>Least time between the starts of two requests to one host. Free services first.</summary>
    internal static TimeSpan GapFor(string host) => host switch
    {
        "abyssal.space" or "www.qsna.eu" => TimeSpan.FromSeconds(1),
        "market.fuzzwork.co.uk" => TimeSpan.FromMilliseconds(150),
        "eve-kill.com" => TimeSpan.FromMilliseconds(120),
        "mokaam.dk" or "evetycoon.com" => TimeSpan.FromMilliseconds(100),
        _ => TimeSpan.FromMilliseconds(50)
    };
}

/// <summary>
/// Spaces requests to the same host (<see cref="ThirdPartyHttp.GapFor"/>). State is static because
/// IHttpClientFactory recycles handler instances; requests still run in parallel, only their starts are spaced.
/// </summary>
public sealed class ThirdPartyPacing : DelegatingHandler
{
    private sealed class HostGate
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public DateTime Next = DateTime.MinValue;
    }

    private static readonly ConcurrentDictionary<string, HostGate> Hosts = new(StringComparer.OrdinalIgnoreCase);

    public ThirdPartyPacing() { }

    public ThirdPartyPacing(HttpMessageHandler inner) : base(inner) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is { } uri)
        {
            var gate = Hosts.GetOrAdd(uri.Host, _ => new HostGate());
            await gate.Lock.WaitAsync(ct);
            try
            {
                var wait = gate.Next - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, ct);
                gate.Next = DateTime.UtcNow + ThirdPartyHttp.GapFor(uri.Host);
            }
            finally
            {
                gate.Lock.Release();
            }
        }
        return await base.SendAsync(request, ct);
    }
}
