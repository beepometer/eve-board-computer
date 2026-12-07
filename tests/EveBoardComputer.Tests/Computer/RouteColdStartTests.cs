using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using LiveKill = EveBoardComputer.Models.LiveKill;
using LiveKillEsi = EveBoardComputer.Models.LiveKillEsi;
using ZkillMeta = EveBoardComputer.Models.ZkillMeta;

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
            Assert.Equal(Systems[..4], query.GetProperty("system_ids").EnumerateArray().Select(id => id.GetInt64()));
            requests.Add((query.GetProperty("from").GetDateTime(), query.GetProperty("to").GetDateTime(),
                query.TryGetProperty("after", out var after) && after.ValueKind != JsonValueKind.Null ? after.GetInt64() : null));
            if (requests.Count == 1) return Json(Fixture("eve-kill-route-first.json"), Start.AddSeconds(59));
            secondPageRequested.SetResult();
            await releaseSecondPage.Task.WaitAsync(ct);
            var page = JsonNode.Parse(Fixture("eve-kill-route-last.json"))!;
            var rows = page["data"]!.AsArray();
            foreach (var row in rows.Where(row => row!["solar_system_id"]!.GetValue<long>() == Systems[^1]).ToArray())
                rows.Remove(row);
            return Json(page.ToJsonString(), Start.AddSeconds(61));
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
            Assert.Equal(8, feed.KillsSeen);
            Assert.Equal(r2z2Down ? "Retrying" : "Live", feed.Diagnostics().R2z2.State);
        }
        finally
        {
            await polling.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        }
    }

    [Fact]
    public async Task InFlightPhoneShowsCoverageAndKillEvidenceBeyondTheNextThree()
    {
        using var replay = MakeRoute();
        replay.Pilot.SetWho(new(1234, "Test Pilot", "", [], Start));
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(Systems[0], () => Systems.Length, docked: false);
        Arm(replay);
        await replay.Killfeed.StepRouteHistoryAsync(default);
        await replay.Killfeed.StepFarRouteHistoryAsync(default);

        var board = replay.Get<BoardComputer>();
        board.UseDemoData();
        var quiet = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("space", quiet.Position);
        var gates = quiet.Route!.Gates;
        Assert.Equal(Names.Skip(1), gates.Select(gate => gate.System));
        Assert.All(gates, gate =>
        {
            Assert.Equal("no_kills", gate.State);
            Assert.True(gate.Checked);
        });

        replay.Killfeed.ProcessKill(new LiveKill
        {
            KillmailId = 123,
            Esi = new LiveKillEsi
            {
                SolarSystemId = Systems[^1], KillmailTime = Start, Victim = new(),
                Attackers = [new() { CharacterId = 456 }]
            },
            Zkb = new ZkillMeta { LocationId = 50007876 }
        }, notify: false);

        var reported = WebUiEndpoints.StatusForPage(board).Route!.Gates[^1];
        Assert.Equal("kill", reported.State);
        Assert.Equal("arrival", reported.Evidence?.Side);
    }

    [Fact]
    public async Task RouteStripKeepsBackfilledCoverageWhileR2z2CatchesUp()
    {
        const long farConstellation = 20000413;
        using var replay = MakeRoute(start: Start.AddMinutes(-6), farConstellation: farConstellation);
        var feed = replay.Killfeed;
        replay.Feed.HasWatermark = false;
        replay.EveKill.RouteResults = (_, _) => throw new UpstreamUnavailableException("EVE-KILL", "Feed returned 530.", 530);
        replay.History.Kills = area => area == farConstellation ? [] : null;
        for (var i = 0; i < 12; i++)
        {
            await feed.StepAsync(default);
            replay.Time.Advance(TimeSpan.FromSeconds(30));
        }
        Publish(1);
        await feed.StepAsync(default);
        await feed.StepAsync(default);

        replay.Pilot.SetWho(new(1234, "Test Pilot", "", [], Start));
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(Systems[0], () => Systems.Length, docked: false);
        Arm(replay);
        var board = replay.Get<BoardComputer>();
        board.UseDemoData();

        Assert.Equal(TimeSpan.FromMinutes(1), await feed.StepRouteHistoryAsync(default));
        await feed.StepFarRouteHistoryAsync(default);
        Assert.Equal(Systems[..4], Assert.Single(replay.EveKill.RouteSearches).Systems);
        await feed.StepBackfillAsync(default);
        await feed.StepBackfillAsync(default);
        Assert.Equal([20000412, farConstellation], replay.History.Requests.Select(request => request.Constellation));
        AssertPartialCoverage();

        // The head advertises a new file before the next numbered read can see it.
        replay.Time.Advance(TimeSpan.FromSeconds(6));
        Publish(2);
        replay.Feed.ExpiredEntries = 2;
        await feed.StepAsync(default);
        Assert.Equal("Catching up", feed.Diagnostics().R2z2.State);
        AssertPartialCoverage();

        replay.Time.Advance(TimeSpan.FromSeconds(6));
        replay.Feed.ExpiredEntries = 0;
        await feed.StepAsync(default);
        await feed.StepAsync(default);
        Assert.Equal("Live", feed.Diagnostics().R2z2.State);
        replay.Time.Advance(KillfeedFeature.Freshness - TimeSpan.FromSeconds(12));
        replay.Pilot.MoveTo(Systems[0], () => Systems.Length, docked: false);
        AssertPartialCoverage();
        replay.Time.Advance(TimeSpan.FromSeconds(1));
        var expired = WebUiEndpoints.StatusForPage(board).Route!.Gates;
        Assert.Equal(Names.Skip(1), expired.Select(gate => gate.System));
        Assert.All(expired, gate =>
        {
            Assert.Equal("unreported", gate.State);
            Assert.False(gate.Checked);
        });

        void AssertPartialCoverage()
        {
            var gates = WebUiEndpoints.StatusForPage(board).Route!.Gates;
            Assert.Equal(Names.Skip(1), gates.Select(gate => gate.System));
            Assert.Equal([false, false, false, false, true, true, true], gates.Select(gate => gate.Checked));
            Assert.Equal(gates.Select(gate => gate.Checked ? "no_kills" : "unreported"), gates.Select(gate => gate.State));
        }

        void Publish(long id) => replay.Feed.Publish(new LiveKill
        {
            KillmailId = id,
            Esi = new LiveKillEsi { SolarSystemId = ReplayEngine.Jita, KillmailTime = replay.Time.GetUtcNow().UtcDateTime }
        });
    }

    [Fact]
    public async Task RouteHistoryKeepsTheNextThreeCrossingsAheadOfSlowFarHistory()
    {
        using var replay = MakeRoute();
        var systems = Enumerable.Range(1, 20).Select(id => 30_000_000L + id).ToArray();
        var index = 0;
        var feed = replay.Killfeed;
        feed.WatchedRouteLegs = () => RouteWatch.TravelLegs(systems, index, systems.Length - index - 1);
        var farResult = new TaskCompletionSource<IReadOnlyList<LiveKill>>(TaskCreationOptions.RunContinuationsAsynchronously);
        replay.EveKill.RouteResults = (batch, _) => batch.Length == 15 ? farResult.Task : Task.FromResult<IReadOnlyList<LiveKill>>([]);

        await feed.StepFarRouteHistoryAsync(default);
        Assert.Empty(replay.EveKill.RouteSearches);
        await feed.StepRouteHistoryAsync(default);
        Assert.Equal(systems[..4], Assert.Single(replay.EveKill.RouteSearches).Systems);
        var far = feed.StepFarRouteHistoryAsync(default);
        try
        {
            Assert.Equal(systems[4..19], replay.EveKill.RouteSearches.Last().Systems);
            Assert.False(far.IsCompleted);

            index = 1;
            replay.Time.Advance(TimeSpan.FromSeconds(31));
            await feed.StepRouteHistoryAsync(default);
            Assert.Equal(systems[1..5], replay.EveKill.RouteSearches.Last().Systems);
            Assert.False(far.IsCompleted);
        }
        finally
        {
            farResult.SetResult([]);
            await far;
        }
        await feed.StepFarRouteHistoryAsync(default);
        Assert.Equal(systems[^1], replay.EveKill.RouteSearches.Last().Systems[0]);
        Assert.True(feed.CoversWatchedRoute(systems[1..], Start.AddSeconds(31).AddMinutes(-45), Start.AddSeconds(-14)));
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
        DateTime? start = null, long farConstellation = 20000412)
    {
        var replay = new ReplayEngine(start ?? Start, new ComputerConfig { EveKillSse = false }, configure: configure);
        var map = new EveBoardComputer.Sde.SdeLite();
        for (var i = 0; i < Systems.Length; i++)
        {
            map.Systems[Systems[i]] = new(Names[i], i <= 2 ? .3 : .9, 10000032, i < 4 ? 20000412 : farConstellation);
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
