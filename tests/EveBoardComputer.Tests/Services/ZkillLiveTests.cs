using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Services;

public sealed class ZkillLiveTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 22, 0, 0, DateTimeKind.Utc);

    private sealed class Handler(FakeTimeProvider time, Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Path, DateTimeOffset At)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var file = Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath);
            Requests.Add((file, time.GetUtcNow()));
            return Task.FromResult(respond(file));
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static HttpResponseMessage Throttle(RetryConditionHeaderValue retry)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = retry;
        return response;
    }

    [Fact]
    public async Task FreshR2z2FrontierKeepsPublicationCoverageDuringAQuietFeed()
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetOnline(true);
        var time = replay.Time;
        var advertised = 100;
        var fresh = true;
        var handler = new Handler(time, file =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            if (file == "sequence") return Json($$"""{"sequence":{{advertised}}}""");
            if (file == "100") return Json(JsonSerializer.Serialize(new LiveKill
            {
                KillmailId = 100,
                Esi = new() { KillmailTime = Now, SolarSystemId = ReplayEngine.Tama }
            }));
            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Headers = { CacheControl = new() { NoStore = fresh }, Date = fresh ? time.GetUtcNow() : Now }
            };
        });
        using var http = new HttpClient(handler);
        var feed = new KillfeedFeature(new ZkillKillFeed(new ZkillClient(http, time)), replay.Get<SettingsStore>(),
            replay.Get<AlertBus>(), replay.Pilot, NullLogger<KillfeedFeature>.Instance, time);
        var start = Now.AddSeconds(1);
        Assert.Equal(TimeSpan.Zero, await feed.StepAsync(default));
        for (var i = 0; i < 12; i++)
        {
            time.Advance(TimeSpan.FromSeconds(6));
            await feed.StepAsync(default);
        }

        var through = time.GetUtcNow().UtcDateTime;
        Assert.Equal("Live", feed.Diagnostics().R2z2.State);
        Assert.Equal(through, feed.RouteCoveredThrough(ReplayEngine.Tama, start));
        Assert.Null(feed.CoveredThrough(ReplayEngine.Tama, start));
        Assert.Equal(1, feed.KillsSeen);

        fresh = false;
        time.Advance(TimeSpan.FromSeconds(6));
        await feed.StepAsync(default);
        Assert.Equal(through, feed.RouteCoveredThrough(ReplayEngine.Tama, start));

        // Once the pointer advertises the absent file, the 404 no longer confirms the frontier.
        advertised = 101;
        fresh = true;
        for (var i = 0; i < 10 && feed.Diagnostics().R2z2.State == "Live"; i++)
        {
            through = feed.RouteCoveredThrough(ReplayEngine.Tama, start)!.Value;
            time.Advance(TimeSpan.FromSeconds(6));
            await feed.StepAsync(default);
        }
        Assert.Equal("Catching up", feed.Diagnostics().R2z2.State);
        Assert.Equal(through, feed.RouteCoveredThrough(ReplayEngine.Tama, start));
        time.Advance(KillfeedFeature.Freshness);
        await feed.StepAsync(default);
        Assert.False(feed.CoversRoute([ReplayEngine.Tama], start, time.GetUtcNow().UtcDateTime - KillfeedFeature.Freshness,
            requireLiveSource: false));
    }

    [Fact]
    public async Task SameRecentUrlSharesTheFetchWhenOneCallerCancels()
    {
        var time = new FakeTimeProvider(Now);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecentHandler(ct => response.Task.WaitAsync(ct));
        using var http = new HttpClient(handler);
        using var cancel = new CancellationTokenSource();
        var zkill = new ZkillClient(http, time);

        var first = zkill.RecentKillsAsync(ReplayEngine.Tama, 3600, cancel.Token);
        var second = zkill.RecentKillsAsync(ReplayEngine.Tama, 3601, default);
        time.Advance(TimeSpan.FromSeconds(1));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        response.SetResult(RecentPage(Now, 1));

        var page = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Assert.Single(page.Kills).KillmailId);
        Assert.Equal(Now, page.Observed);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task OlderRecentResponseCannotReplaceTheExpiredSnapshotOrRenewItsLifetime()
    {
        var time = new FakeTimeProvider(Now);
        var responses = new Queue<HttpResponseMessage>(
            [RecentPage(Now, 1), RecentPage(Now.AddMinutes(6), 2), RecentPage(Now.AddMinutes(-1), 3), RecentPage(Now.AddMinutes(6), 4)]);
        var handler = new RecentHandler(_ => Task.FromResult(responses.Dequeue()));
        using var http = new HttpClient(handler);
        var zkill = new ZkillClient(http, time);

        var original = await zkill.RecentKillsAsync(ReplayEngine.Tama, 3600, default);
        time.Advance(TimeSpan.FromMinutes(6));
        await zkill.RecentKillsAsync(ReplayEngine.Kedama, 3600, default);
        time.Advance(TimeSpan.FromSeconds(1));
        var staleRefresh = await zkill.RecentKillsAsync(ReplayEngine.Tama, 3600, default);
        Assert.Same(original, staleRefresh);

        time.Advance(TimeSpan.FromSeconds(1));
        var newer = await zkill.RecentKillsAsync(ReplayEngine.Tama, 3600, default);
        Assert.Equal(Now.AddMinutes(6), newer.Observed);
        Assert.Equal(4, Assert.Single(newer.Kills).KillmailId);
        Assert.Equal(4, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecentKillsAndBackfillUseTheSameCacheCutoff(bool lastModified)
    {
        var time = new FakeTimeProvider(Now);
        var handler = new RecentHandler(_ =>
        {
            var response = Json("[]");
            response.Headers.Date = Now;
            response.Headers.Age = TimeSpan.Zero;
            if (lastModified) response.Content.Headers.LastModified = Now.AddMinutes(-10);
            else
            {
                response.Headers.CacheControl = new() { MaxAge = TimeSpan.FromMinutes(15) };
                response.Content.Headers.Expires = Now.AddMinutes(5);
            }
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var zkill = new ZkillClient(http, time);
        var cutoff = Now.AddMinutes(-15);
        var systems = new HashSet<long> { ReplayEngine.Tama };

        var page = await zkill.RecentKillsAsync(ReplayEngine.Tama, 3600, default);
        Assert.Empty(page.Kills);
        Assert.Equal(cutoff, page.CoverageThrough);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty((await zkill.FetchAsync(20000180, systems, Now.AddHours(-1), cutoff, default))!);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await zkill.FetchAsync(20000180, systems, Now.AddHours(-1), cutoff.AddSeconds(1), default));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task WatchReusesOnlyCompleteRouteDangerSnapshotsThatSpanTheGap(bool partial, bool tooNew, bool reused)
    {
        var time = new FakeTimeProvider(Now);
        var map = ReplayEngine.Sde();
        var system = ReplayEngine.Tama;
        var area = map.Systems[system].ConstellationId;
        var rows = Enumerable.Range(1, partial ? 200 : 1).Select(id => new ZkillKill
        {
            KillmailId = id, SolarSystemId = system, KillmailTime = Now.AddMinutes(-10)
        }).ToArray();
        var handler = new RecentHandler(_ =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            var response = Json(JsonSerializer.Serialize(rows));
            response.Headers.Date = Now;
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var zkill = new ZkillClient(http, time);
        await zkill.RecentSystemKillWindowAsync(map, system, TimeSpan.FromHours(3), default);
        time.Advance(TimeSpan.FromSeconds(1));
        var through = Now.AddMinutes(tooNew ? -4 : -5);
        if (!partial)
        {
            var result = await zkill.FetchAsync(area, new HashSet<long> { system }, Now.AddMinutes(-45), through, default);
            if (reused) Assert.Equal(1, Assert.Single(result!).KillmailId);
            else Assert.Null(result);
            Assert.Equal(reused ? 1 : 2, handler.Calls);
        }
        else
        {
            var result = await zkill.FetchAsync(area, new HashSet<long> { system }, Now.AddMinutes(-45), through, default);
            Assert.Null(result);
            Assert.Equal(3, handler.Calls);
        }
    }

    private static HttpResponseMessage RecentPage(DateTime at, long id)
    {
        var response = Json(JsonSerializer.Serialize(new[] { new ZkillKill { KillmailId = id } }));
        response.Headers.Date = at;
        return response;
    }

    private sealed class RecentHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return respond(ct);
        }
    }

    [Fact]
    public async Task FastBacklogAndSequenceRequestsShareTheFeedPacing()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var handler = new Handler(time, file =>
        {
            time.Advance(TimeSpan.FromMilliseconds(40));
            return Json(file == "sequence" ? """{"sequence":100}""" : """{"killmail_id":1}""");
        });
        using var http = new HttpClient(handler);
        var zkill = new ZkillClient(http, time);

        Assert.Equal(100, await zkill.LiveSequenceAsync(default));
        for (var sequence = 101; sequence <= 117; sequence++)
        {
            var requestCount = handler.Requests.Count;
            var pending = zkill.LiveKillAsync(sequence, default);
            time.Advance(TimeSpan.FromMilliseconds(209));
            Assert.Equal(requestCount, handler.Requests.Count);
            time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.NotNull((await pending.WaitAsync(TimeSpan.FromSeconds(5))).Kill);
        }
        Assert.All(handler.Requests.Zip(handler.Requests.Skip(1)),
            pair => Assert.True(pair.Second.At - pair.First.At >= TimeSpan.FromMilliseconds(250)));
    }

    [Fact]
    public async Task CatchUpRetriesThrottledHeadAndEntryWithoutSkippingKills()
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetOnline(true);
        var time = replay.Time;
        var heads = 0;
        var firstEntry = true;
        var handler = new Handler(time, file =>
        {
            if (file == "sequence")
            {
                heads++;
                time.Advance(TimeSpan.FromSeconds(1));
                return heads switch
                {
                    1 => Throttle(new RetryConditionHeaderValue(TimeSpan.FromSeconds(60))),
                    2 => Json("""{"sequence":100}"""),
                    _ => Json("""{"sequence":107}""")
                };
            }
            if (file == "100" && firstEntry)
            {
                firstEntry = false;
                return Throttle(new RetryConditionHeaderValue(time.GetUtcNow().AddSeconds(30)));
            }
            return Json(JsonSerializer.Serialize(new LiveKill
            {
                KillmailId = long.Parse(file),
                Esi = new() { KillmailTime = Now, SolarSystemId = ReplayEngine.Tama }
            }));
        });
        using var http = new HttpClient(handler);
        var feed = new ZkillKillFeed(new ZkillClient(http, time));
        var feature = new KillfeedFeature(feed, replay.Get<SettingsStore>(), replay.Get<AlertBus>(), replay.Pilot,
            NullLogger<KillfeedFeature>.Instance, time);
        var seen = new List<long>();
        feature.KillSeen += kill => seen.Add(kill.KillmailId);

        Assert.Equal(TimeSpan.FromSeconds(60), await feature.StepAsync(default));
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(TimeSpan.FromSeconds(1), await feature.StepAsync(default));
        Assert.Single(handler.Requests);
        time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(TimeSpan.FromSeconds(30), await feature.StepAsync(default));
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(TimeSpan.FromSeconds(1), await feature.StepAsync(default));
        Assert.Equal(3, handler.Requests.Count);
        time.Advance(TimeSpan.FromSeconds(1));

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(TimeSpan.Zero, await feature.StepAsync(default));
            time.Advance(TimeSpan.FromMilliseconds(250));
        }
        Assert.Equal([100L, 101, 102], seen);
        Assert.Equal(["sequence", "sequence", "100", "100", "101", "102"], handler.Requests.Select(r => r.Path));
    }

    [Theory]
    [InlineData("network")]
    [InlineData("retry-after")]
    [InlineData("no-header")]
    public async Task AFeedPauseRetainsTheCursorUntilTheSameSequenceIsRead(string failure)
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetOnline(true);
        var time = replay.Time;
        var published = 100;
        var pause = false;
        var handler = new Handler(time, file =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            if (file == "sequence") return Json("""{"sequence":100}""");
            if (pause)
            {
                if (failure == "retry-after") return Throttle(new RetryConditionHeaderValue(TimeSpan.FromMinutes(1)));
                if (failure == "no-header") return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                throw new HttpRequestException("Network unavailable");
            }
            var sequence = int.Parse(file);
            return sequence > published ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(JsonSerializer.Serialize(new LiveKill
                {
                    KillmailId = sequence,
                    Esi = new() { KillmailTime = Now, SolarSystemId = ReplayEngine.Tama }
                }));
        });
        using var http = new HttpClient(handler);
        var feature = new KillfeedFeature(new ZkillKillFeed(new ZkillClient(http, time)), replay.Get<SettingsStore>(),
            replay.Get<AlertBus>(), replay.Pilot, NullLogger<KillfeedFeature>.Instance, time, eveKill: replay.EveKill)
        {
            WatchedRouteLegs = () => [new(0, null, ReplayEngine.Tama, null)]
        };
        var seen = new List<long>();
        feature.KillSeen += kill => seen.Add(kill.KillmailId);
        Assert.Equal(TimeSpan.Zero, await feature.StepAsync(default));
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(TimeSpan.FromSeconds(6), await feature.StepAsync(default));
        var before = feature.Diagnostics().R2z2;
        Assert.Equal("Live", before.State);
        Assert.True(feature.CoversWatchedRoute([ReplayEngine.Tama], Now.AddSeconds(1), Now.AddSeconds(2)));
        Assert.Equal(["sequence", "100", "101"], handler.Requests.Select(r => r.Path));

        pause = true;
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(TimeSpan.FromMinutes(1), await feature.StepAsync(default));
        Assert.Equal(before with { State = "Retrying" }, feature.Diagnostics().R2z2);
        Assert.True(feature.FeedsDown());
        Assert.False(feature.CoversWatchedRoute([ReplayEngine.Tama], Now.AddSeconds(1), Now.AddSeconds(2)));
        await feature.StepRouteHistoryAsync(default);
        Assert.True(feature.CoversWatchedRoute([ReplayEngine.Tama], Now.AddSeconds(1), Now.AddSeconds(2)));
        time.Advance(TimeSpan.FromMinutes(1));
        pause = false;
        published = 102;

        Assert.Equal(TimeSpan.Zero, await feature.StepAsync(default));
        Assert.Equal(TimeSpan.Zero, await feature.StepAsync(default));
        Assert.Equal(before with { State = "Catching up", Arrivals = new(3, null) }, feature.Diagnostics().R2z2);
        Assert.Equal(TimeSpan.FromSeconds(6), await feature.StepAsync(default));
        Assert.Equal([100L, 101L, 102L], seen);
        Assert.Equal(["sequence", "100", "101", "101", "101", "102", "103", "sequence"], handler.Requests.Select(r => r.Path));
        Assert.Equal("Live", feature.Diagnostics().R2z2.State);
        Assert.Null(feature.Diagnostics().R2z2.Through);
        Assert.Null(feature.CoveredThrough(ReplayEngine.Tama, Now));
    }
}
