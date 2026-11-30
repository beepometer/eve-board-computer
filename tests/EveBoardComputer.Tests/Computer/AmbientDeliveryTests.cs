using System.Net;
using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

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

        Assert.Equal(delivered, await ambient.PushAsync("https://ntfy.example/topic", new("Test", "Alert", "default"), CancellationToken.None));
    }

    [Fact]
    public async Task LivePushLinksToTheEvent()
    {
        using var handler = new MockHttpMessageHandler().QueueResponse(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var ambient = new Ambient(NullLogger.Instance, http);
        const string link = "http://100.64.0.10:8790/#event=16700000000000000000000000000001";

        Assert.True(await ambient.PushAsync("https://ntfy.example/topic", new("Scram attempt", "Demo Pilot · Tama", "high", link), default));
        Assert.Equal(link, Assert.Single(handler.LastRequest.Headers.GetValues("Click")));
        Assert.Equal("high", Assert.Single(handler.LastRequest.Headers.GetValues("Priority")));
        Assert.Equal("Demo Pilot · Tama", Assert.Single(handler.RequestBodies));
    }

    [Fact]
    public async Task DeadlinePushWaitsForAwayAndSurvivesRestartWithoutRepeating()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var settings = new SettingsStore(null);
            settings.Freeze(new ComputerConfig { PushUrl = "https://ntfy.example/topic", PushEvents = AwayAlerts.Deadlines });
            using var handler = new MockHttpMessageHandler().QueueResponse(HttpStatusCode.Forbidden).QueueResponse(HttpStatusCode.OK);
            using var http = new HttpClient(handler);
            var ambient = new Ambient(NullLogger.Instance, http);
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
            var now = clock.GetUtcNow().UtcDateTime;
            var due = now.AddHours(1);
            var deadline = new Alert(now, 1, "skills", "Training ends", Id: Guid.NewGuid(),
                Delivery: new("queue:123", 1, "Training ends", 123, "Demo Pilot", null, now, due, due, AwayAlerts.Deadlines, Deadline: due));
            var voice = NewService();
            const string origin = "http://100.64.0.10:8790";

            await voice.PushAlertAsync(deadline, origin, default, () => false);
            voice.MuteAlertsFor(TimeSpan.FromMinutes(30));
            await voice.PushAlertAsync(deadline, origin, default, () => true);
            Assert.Empty(handler.Requests);
            voice.ResumeAlerts();

            await voice.PushAlertAsync(deadline, origin, default, () => true);
            await voice.PushAlertAsync(deadline, origin, default, () => true);
            await NewService().PushAlertAsync(deadline with { Id = Guid.NewGuid() }, origin, default, () => true);
            Assert.Equal(2, handler.Requests.Count);
            Assert.Contains("Demo Pilot", handler.RequestBodies[1]!);
            Assert.Contains("01:00 UTC", handler.RequestBodies[1]!);
            Assert.Equal(origin + deadline.EventPath, Assert.Single(handler.LastRequest.Headers.GetValues("Click")));

            SpeechService NewService() => new(settings, new ComputerOptions { DataPath = folder.FullName },
                NullLogger<SpeechService>.Instance, clock, ambient: ambient);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task TestPushSendsThePreviewPayload()
    {
        using var handler = new MockHttpMessageHandler().QueueResponse(HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var ambient = new Ambient(NullLogger.Instance, http);
        var preview = PushPayload.Test;

        Assert.True(await ambient.PushAsync("https://ntfy.example/topic", preview, default));
        Assert.Equal(preview.Title, Assert.Single(handler.LastRequest.Headers.GetValues("Title")));
        Assert.Equal(preview.Priority, Assert.Single(handler.LastRequest.Headers.GetValues("Priority")));
        Assert.Equal(preview.Body, Assert.Single(handler.RequestBodies));
        Assert.False(handler.LastRequest.Headers.Contains("Click"));
    }
}
