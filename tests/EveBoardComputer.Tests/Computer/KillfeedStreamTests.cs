using System.Net;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed class KillfeedStreamTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 15, 30, 0, DateTimeKind.Utc);

    [Fact]
    public async Task FastLongPollParsesEsiAndRestartsWithTheSameQueue()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var handler = new MockHttpMessageHandler()
            .QueueJsonResponse(new[] { Raw(101) })
            .Queue429(TimeSpan.FromSeconds(12))
            .QueueJsonResponse(new[] { Raw(101), Raw(102) });
        using var http = new HttpClient(handler);
        var client = new KillmailStream(http, replay.Time);
        var before = Feature(replay, fast: client);
        Assert.Equal(TimeSpan.Zero, await before.StepKillmailStreamAsync(default));
        Assert.Equal(TimeSpan.FromSeconds(12), await before.StepKillmailStreamAsync(default));
        var url = handler.LastRequest.RequestUri!;
        Assert.Equal("killmail.stream", url.Host);
        Assert.StartsWith("/poll/", url.AbsolutePath);
        Assert.True(Guid.TryParseExact(url.Segments[^1], "N", out _));
        Assert.Equal("?stream=fast", url.Query);
        var kill = Assert.Single(before.Threats.Recent(Start));
        Assert.Equal(ReplayEngine.TamaNourvukaikenGate, kill.GateId);
        Assert.Null(before.CoveredThrough(ReplayEngine.Tama, Start));
        await before.FlushCheckpointAsync();

        replay.Time.Advance(TimeSpan.FromSeconds(12));
        var resumed = Feature(replay, fast: client);
        Assert.Equal(TimeSpan.Zero, await resumed.StepKillmailStreamAsync(default));
        Assert.Equal(url, handler.LastRequest.RequestUri);
        Assert.Equal(1, resumed.KillsSeen);
        Assert.Equal([101L, 102L], resumed.Threats.Recent(Start).Select(k => k.KillmailId));
        Assert.Equal("Live", resumed.Diagnostics().KillmailStream!.State);
    }

    [Fact]
    public async Task SseReconnectsThenPollsAndResumesFromTheSharedCheckpoint()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        using var handler = new Responses(
            Json(new { latest = 40, data = Array.Empty<object>() }),
            Sse(41, 101),
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            Json(new { latest = 42, data = new[] { new { seq = 42, killmail_id = 102, data = Raw(102) } } }),
            Sse(43, 103),
            Sse(44, 104));
        using var http = new HttpClient(handler);
        var transport = new EveKillFeed(http, replay.Time);
        var feed = Feature(replay, transport);
        List<long> seen = [];
        feed.KillSeen += mail =>
        {
            Assert.Equal(mail.KillmailId == 102 ? null : "verified-hash", mail.Zkb?.Hash);
            seen.Add(mail.KillmailId);
        };

        Assert.Equal(TimeSpan.FromSeconds(2), await feed.StepEveKillLiveAsync(default));
        replay.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.Zero, await feed.StepEveKillLiveAsync(default));
        Assert.Equal(TimeSpan.FromSeconds(4), await feed.StepEveKillLiveAsync(default));
        replay.Time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(TimeSpan.FromSeconds(2), await feed.StepEveKillLiveAsync(default));
        Assert.Equal([101L, 102L, 103L], seen);
        Assert.Equal(2, feed.Diagnostics().EveKillSse!.Arrivals!.First);
        Assert.Equal(1, feed.Diagnostics().EveKill.Arrivals!.First);
        await feed.FlushCheckpointAsync();
        await Feature(replay, transport).StepEveKillLiveAsync(default);

        Assert.Equal([
            ("/api/feed/poll?after=0&limit=100", null),
            ("/api/feed/stream?topics=all", "40"),
            ("/api/feed/stream?topics=all", "41"),
            ("/api/feed/poll?after=41&limit=100", null),
            ("/api/feed/stream?topics=all", "42"),
            ("/api/feed/stream?topics=all", "43")
        ], handler.Requests);
    }

    [Fact]
    public async Task RecordedSseFramesCanArriveOutOfOrder()
    {
        // api.eve-kill.com, 2026-12-05, topics=all, frames preserved in wire order.
        var captured = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,
            "Services", "Fixtures", "eve-kill-out-of-order.sse"));
        using var replay = new ReplayEngine(new DateTime(2026, 12, 5, 18, 17, 0, DateTimeKind.Utc), new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var stream = new OpenStream(captured);
        using var handler = new Responses(
            Json(new { latest = 4495102, data = Array.Empty<object>() }),
            new(HttpStatusCode.OK) { Content = new StreamContent(stream) { Headers = { ContentType = new("text/event-stream") } } },
            Json(new { latestSeq = 4495106, status = "ok" }));
        using var http = new HttpClient(handler);
        var feed = Feature(replay, new EveKillFeed(http, replay.Time));
        replay.Feed.BackingOff = true;
        await feed.StepAsync(default);
        using var stop = new CancellationTokenSource();
        var reading = feed.StepEveKillLiveAsync(stop.Token);
        try
        {
            Assert.False(reading.IsCompleted);
            await stream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, feed.KillsSeen);
            await feed.StepEveKillHeadAsync(default);
            Assert.Equal("Retrying", feed.Diagnostics().R2z2.State);
            Assert.True(feed.CoversRoute([ReplayEngine.Tama], replay.Time.GetUtcNow().UtcDateTime, replay.Time.GetUtcNow().UtcDateTime));
            Assert.Equal(["/api/feed/poll?after=0&limit=100", "/api/feed/stream?topics=all", "/api/feed/status"],
                handler.Requests.Select(request => request.Path));
        }
        finally
        {
            await stop.CancelAsync();
            if (!reading.IsCompletedSuccessfully)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        }
    }

    [Fact]
    public async Task SseRepairsAMissingFrameBeforeReconnectingWhenTheRetryDeadlineAlreadyPassed()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        using var handler = new Responses(
            Json(new { latest = 40, data = Array.Empty<object>() }),
            Sse(44, 104),
            Json(new { latest = 44, data = new[] { new { seq = 41, killmail_id = 101, data = Raw(101) } } }),
            Json(new { latest = 44, data = new[]
            {
                new { seq = 42, killmail_id = 102, data = Raw(102) },
                new { seq = 43, killmail_id = 103, data = Raw(103) },
                new { seq = 44, killmail_id = 104, data = Raw(104) }
            } }),
            Sse(45, 105));
        using var http = new HttpClient(handler);
        var feed = Feature(replay, new EveKillFeed(http, replay.Time));

        await feed.StepEveKillLiveAsync(default);
        replay.Time.Advance(TimeSpan.FromSeconds(11));
        await feed.StepEveKillLiveAsync(default);
        Assert.Equal(1, feed.KillsSeen);
        replay.Time.Advance(TimeSpan.FromSeconds(1));
        await feed.StepEveKillLiveAsync(default);
        Assert.Equal(4, feed.KillsSeen);
        await feed.StepEveKillLiveAsync(default);
        Assert.Equal(5, feed.KillsSeen);
        Assert.Equal(("/api/feed/stream?topics=all", "44"), handler.Requests[^1]);
    }

    [Fact]
    public async Task SseGapUsesPollBeforeAdvancingPastTheMissingSequence()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        using var handler = new Responses(
            Json(new { latest = 40, data = Array.Empty<object>() }),
            Sse(42, 102),
            Json(new { latest = 42, data = new[]
            {
                new { seq = 41, killmail_id = 101, data = Raw(101) },
                new { seq = 42, killmail_id = 102, data = Raw(102) }
            } }));
        using var http = new HttpClient(handler);
        var feed = Feature(replay, new EveKillFeed(http, replay.Time));

        Assert.Equal(TimeSpan.Zero, await feed.StepEveKillLiveAsync(default));
        Assert.Equal(0, feed.KillsSeen);
        await feed.StepEveKillLiveAsync(default);
        Assert.Equal(2, feed.KillsSeen);
        Assert.Equal("/api/feed/poll?after=40&limit=100", handler.Requests[^1].Path);
    }

    [Fact]
    public async Task SseConfirmsRouteCoverageAtThePublishedHeadAndTimesOutWhenIdle()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        using var frame = Sse(41, 101);
        var stream = new OpenStream(await frame.Content.ReadAsByteArrayAsync());
        using var handler = new Responses(
            Json(new { latest = 40, data = Array.Empty<object>() }),
            new(HttpStatusCode.OK) { Content = new StreamContent(stream) { Headers = { ContentType = new("text/event-stream") } } },
            Json(new { latestSeq = 42, status = "ok" }),
            Json(new { latestSeq = 41, status = "ok" }));
        using var http = new HttpClient(handler);
        var feed = Feature(replay, new EveKillFeed(http, replay.Time));
        using var stop = new CancellationTokenSource();
        var reading = feed.StepEveKillLiveAsync(stop.Token);
        try
        {
            await stream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, feed.KillsSeen);
            await feed.StepEveKillHeadAsync(default);
            Assert.Null(feed.RouteCoveredThrough(ReplayEngine.Tama, Start));
            await feed.StepEveKillHeadAsync(default);
            Assert.Equal("/api/feed/status", handler.Requests[^1].Path);
            Assert.True(feed.CoversRoute([ReplayEngine.Tama], Start, Start));
            Assert.Null(feed.CoveredThrough(ReplayEngine.Tama, Start));
            replay.Time.Advance(TimeSpan.FromSeconds(40));
            Assert.Equal(TimeSpan.FromSeconds(2), await reading.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { await stop.CancelAsync(); }
    }

    [Fact]
    public async Task FirstReceiptDeduplicatesAllTransportsAndComparesEachWinOnce()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        using var handler = new Responses(Json(new[] { Raw(101), Raw(102) }),
            Json(new { latest = 40, data = Array.Empty<object>() }), Sse(41, 101),
            Sse(42, 102), Sse(44, 103),
            Json(new { latest = 43, data = new[] { new { seq = 43, killmail_id = 101, data = Raw(101) } } }));
        using var http = new HttpClient(handler);
        var feed = Feature(replay, new EveKillFeed(http, replay.Time), new KillmailStream(http, replay.Time));
        await feed.StepAsync(default);
        await feed.StepKillmailStreamAsync(default);

        replay.Time.Advance(TimeSpan.FromSeconds(5));
        await feed.StepEveKillLiveAsync(default);
        replay.Time.Advance(TimeSpan.FromSeconds(4));
        await feed.StepEveKillLiveAsync(default);

        var first = JsonSerializer.Deserialize<LiveKillEsi>(JsonSerializer.Serialize(Raw(101)))!;
        var duplicate = new LiveKill { KillmailId = first.KillmailId, Esi = first };
        replay.Feed.Publish(duplicate);
        await feed.StepAsync(default);
        replay.Time.Advance(TimeSpan.FromSeconds(2));
        await feed.StepEveKillLiveAsync(default);
        await feed.StepEveKillLiveAsync(default);

        Assert.Equal(2, feed.KillsSeen);
        Assert.Equal("/api/feed/poll?after=42&limit=100", handler.Requests[^1].Path);
        var health = feed.Diagnostics();
        Assert.Equal(new(2, 7), health.KillmailStream!.Arrivals);
        Assert.All(new[] { health.EveKillSse!, health.EveKill, health.R2z2 },
            source => Assert.Equal(new(0, null), source.Arrivals));
    }

    private static object Raw(int killId) => new
    {
        killmail_id = killId,
        killmail_time = Start,
        solar_system_id = ReplayEngine.Tama,
        attackers = new[] { new { character_id = 20 } },
        victim = new { character_id = 30, ship_type_id = 670, position = new { x = 100_000_000, y = 200_000_000, z = 300_000_000 } }
    };

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(int sequence, int id)
    {
        var data = JsonSerializer.Serialize(Raw(id));
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent($": connected to EVE-Kill feed\r\n\r\nid: {sequence}\r\nevent: killmail\r\n" +
                $"data: {{\"killmail_hash\":\"verified-hash\",\r\ndata: {data[1..]}\r\n\r\n", Encoding.UTF8, "text/event-stream")
        };
    }

    private static KillfeedFeature Feature(ReplayEngine replay, EveKillFeed? eve = null, IKillmailStream? fast = null)
        => new(replay.Feed, replay.Get<SettingsStore>(), replay.Get<AlertBus>(), replay.Pilot,
            NullLogger<KillfeedFeature>.Instance, replay.Time, options: replay.Get<ComputerOptions>(), eveKill: eve,
            eveKillStream: eve, killmailStream: fast);

    private sealed class Responses(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        internal List<(string Path, string? Cursor)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.PathAndQuery,
                request.Headers.TryGetValues("Last-Event-ID", out var values) ? values.Single() : null));
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class OpenStream(byte[] data) : MemoryStream(data)
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read > 0) return read;
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
