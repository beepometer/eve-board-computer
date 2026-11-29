using EveBoardComputer.Esi;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests;

/// <summary>
/// Factory to create EsiClient instances backed by MockHttpMessageHandler for testing.
/// </summary>
public static class TestEsiClientFactory
{
    public static (EsiClient Client, MockHttpMessageHandler Handler) Create(TimeProvider? time = null, bool checkRouteHealth = false)
    {
        var handler = new MockHttpMessageHandler();
        var httpClient = new HttpClient(handler);
        var options = new EsiClientOptions
        {
            BaseUrl = "https://esi.evetech.net",
            UserAgent = "eve-mcp-server-tests/1.0.0",
            Datasource = "tranquility",
            CheckRouteHealth = checkRouteHealth
        };
        var logger = NullLogger<EsiClient>.Instance;
        var client = new EsiClient(httpClient, options, logger, time);
        return (client, handler);
    }
}
