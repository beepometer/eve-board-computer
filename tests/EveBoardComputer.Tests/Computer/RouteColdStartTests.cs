using System.Net;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EveBoardComputer.Tests.Computer;

public sealed class RouteColdStartTests
{
    private static readonly DateTime Start = new(2026, 12, 5, 18, 53, 20, DateTimeKind.Utc);
    private static readonly long[] Systems = [30002809, 30002811, 30002812, 30005334, 30005331, 30005203, 30002661, 30002659];
    private static readonly string[] Names = ["Sujarento", "Onatoh", "Tannolen", "Tierijev", "Chantrousse", "Ourapheh", "Botane", "Dodixie"];
    private const string Station = "Dodixie IX - Moon 20 - Federation Navy Assembly Plant";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ColdWatchCoversBothSidesOfTheCrossingAfterTheRecordedSearchPages(bool r2z2Down)
    {
        // Public EVE-KILL search, 2026-12-05. The first page intentionally requested two results.
        using var polling = new CancellationTokenSource();
        var secondPageRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<(DateTime From, DateTime To, long? After)>();
        using var handler = new ReplayHttp(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/feed/poll")
                return Json("""{"latest":4495708,"data":[]}""");
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/killmails/search", request.RequestUri.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var query = body.RootElement;
            Assert.Equal(Systems.Order(), query.GetProperty("system_ids").EnumerateArray().Select(id => id.GetInt64()).Order());
            requests.Add((query.GetProperty("from").GetDateTime(), query.GetProperty("to").GetDateTime(),
                query.TryGetProperty("after", out var after) && after.ValueKind != JsonValueKind.Null ? after.GetInt64() : null));
            if (requests.Count == 1) return Json(Fixture("eve-kill-route-first.json"), Start.AddSeconds(59));
            secondPageRequested.SetResult();
            await releaseSecondPage.Task.WaitAsync(ct);
            return Json(Fixture("eve-kill-route-last.json"), Start.AddSeconds(61));
        });

        using var replay = MakeRoute(builder =>
        {
            builder.Services.AddHttpClient(nameof(EveKillFeed)).ConfigurePrimaryHttpMessageHandler(() => handler);
            builder.Services.Replace(ServiceDescriptor.Singleton<IEveKillFeed>(sp => sp.GetRequiredService<EveKillFeed>()));
        }, Start.AddSeconds(-5));
        replay.Feed.BackingOff = r2z2Down;
        // Keep zKillboard REST unavailable. EVE-KILL's live poll begins at the present.
        replay.History.Kills = _ => null;
        var route = replay.Get<RouteFeature>();
        var feed = replay.Killfeed;
        var reading = feed.RunAsync(polling.Token);
        try
        {
            Arm(replay);
            Assert.Equal("unreported", RouteFeature.NextCrossings(route.View(replay.Pilot.Now)!)[0].State);
            replay.Time.Advance(TimeSpan.FromSeconds(5));
            await secondPageRequested.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("unreported", RouteFeature.NextCrossings(route.View(replay.Pilot.Now)!)[0].State);
            replay.Time.Advance(TimeSpan.FromSeconds(2));
            releaseSecondPage.SetResult();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            var view = route.View(replay.Pilot.Now)!;
            while (view.CoverageMissing && !reading.IsCompleted && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
                view = route.View(replay.Pilot.Now)!;
            }
            Assert.All(RouteFeature.NextCrossings(view), crossing => Assert.Equal("no_kills", crossing.State));
            Assert.Equal([(Start.AddMinutes(-45), Start, null), (Start.AddMinutes(-45), Start, (long?)140363458)], requests);
            Assert.Equal(9, feed.KillsSeen);
            Assert.Equal(r2z2Down ? "Retrying" : "Live", feed.Diagnostics().R2z2.State);
        }
        finally
        {
            await polling.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        }
    }

    [Fact]
    public void StationWatchUsesTheSystemInBothCardTitles()
    {
        using var replay = MakeRoute();
        var route = Arm(replay);
        var view = route.View(replay.Pilot.Now)!;
        Assert.Equal(Station, view.Destination);
        Assert.Equal("Dodixie · Pilot", RouteWatchCard.Build("Pilot", view, null, true, Start)!.Title);
        Assert.Equal("Dodixie", WebUiEndpoints.StatusForPage(replay.Get<BoardComputer>()).Route!.Destination);
    }

    [Fact]
    public async Task AThreeDayOldCheckpointStartsAtTheAdvertisedR2z2File()
    {
        const long resumed = 100824777, advertised = 100882463;
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 1);
        var path = Path.Combine(replay.Get<ComputerOptions>().Folder, "killfeed-checkpoint.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, $$"""
            {"R2z2":{"Cursor":{{resumed}},"From":"2026-12-01T00:40:39Z","SequenceThrough":"2026-12-01T19:32:28Z"},
             "EveKill":{"Cursor":0},"Started":"2026-12-01T00:40:39Z","Live":[],"Systems":{},"Sightings":[]}
            """);
        var files = new List<string>();
        using var http = new HttpClient(new ReplayHttp((request, _) =>
        {
            var file = request.RequestUri!.Segments[^1];
            files.Add(file);
            return Task.FromResult(file switch
            {
                "sequence.json" => Json($$"""{"sequence":{{advertised}}}"""),
                "100882463.json" => Json(Fixture("r2z2-advertised.json")),
                "100824777.json" => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        }));
        var feed = new KillfeedFeature(new ZkillKillFeed(new ZkillClient(http)), replay.Get<SettingsStore>(),
            replay.Get<AlertBus>(), replay.Pilot, Microsoft.Extensions.Logging.Abstractions.NullLogger<KillfeedFeature>.Instance,
            replay.Time, options: replay.Get<ComputerOptions>());

        Assert.Equal(TimeSpan.Zero, await feed.StepAsync(default));
        Assert.Equal(TimeSpan.FromSeconds(30), await feed.StepAsync(default));
        Assert.Equal(["sequence.json", "100882463.json", "100882464.json"], files);
        Assert.Equal(1, feed.KillsSeen);
    }

    private static ReplayEngine MakeRoute(Action<Microsoft.Extensions.Hosting.IHostApplicationBuilder>? configure = null,
        DateTime? start = null)
    {
        var replay = new ReplayEngine(start ?? Start, new ComputerConfig { EveKillSse = false }, configure: configure);
        var map = new EveBoardComputer.Sde.SdeLite();
        for (var i = 0; i < Systems.Length; i++)
        {
            map.Systems[Systems[i]] = new(Names[i], i <= 2 ? .3 : .9, 10000032, 20000412);
            map.Gates[Systems[i]] = [];
            if (i > 0) map.Gates[Systems[i]].Add(Systems[i - 1]);
            if (i < Systems.Length - 1) map.Gates[Systems[i]].Add(Systems[i + 1]);
        }
        // Actual SDE gate positions on the watched route in the systems with captured kills.
        map.GatePositions[30002809] = [new(50010155, -379173642240, -24012840960, 2726800711680)];
        map.GatePositions[30002659] = [new(50007876, -3344888094720, 195621642240, -1350143385600)];
        map.GateDestinations[50010155] = 30002811;
        map.GateDestinations[50007876] = 30002661;
        map.Index();
        replay.Pilot.SetSde(map);
        replay.Pilot.MoveTo(Systems[0], Systems.Length);
        return replay;
    }

    private static RouteFeature Arm(ReplayEngine replay)
    {
        var route = replay.Get<RouteFeature>();
        route.Apply(new RouteRequest(Systems[^1], Systems: [.. Systems], DestinationName: Station));
        return route;
    }

    private static string Fixture(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", file));

    private static HttpResponseMessage Json(string body, DateTime? date = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        Headers = { Date = date }
    };

    private sealed class ReplayHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
