using System.Net;
using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed class AmbientDeliveryTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task PushReportsWhetherTheUpstreamAcceptedIt(HttpStatusCode status, bool delivered)
    {
        using var handler = new MockHttpMessageHandler().QueueResponse(status);
        using var http = new HttpClient(handler);
        var ambient = new Ambient(NullLogger.Instance, http);

        Assert.Equal(delivered, await ambient.PushAsync("https://ntfy.example/topic", "Test", "Alert", false, CancellationToken.None));
    }

    [Fact]
    public async Task HueReportsBridgeRejectionEvenWhenHttpSucceeds()
    {
        using var handler = new MockHttpMessageHandler().QueueJsonResponse(new[] { new { error = new { description = "unauthorized user" } } });
        using var http = new HttpClient(handler);
        var ambient = new Ambient(NullLogger.Instance, http);

        Assert.False(await ambient.HueFlashAsync("bridge", "key", "0", CancellationToken.None));
        Assert.Single(handler.Requests);
    }
}
