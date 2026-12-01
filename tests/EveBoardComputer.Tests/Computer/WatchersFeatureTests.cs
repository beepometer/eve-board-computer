using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Computer;

public sealed class WatchersFeatureTests
{
    private static readonly DateTime Start = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task DeadlineAndOrderWorkersRecoverIndependentlyAfterTokenFileUnlocks()
    {
        var clock = new FakeTimeProvider(Start);
        var logger = new PollLogger();
        var requests = new ConcurrentQueue<string>();
        using var esi = Client(clock, request =>
        {
            requests.Enqueue(request.RequestUri!.AbsolutePath.TrimEnd('/'));
            return Json(Array.Empty<object>());
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig(), esi,
            configure: b => b.Services.AddSingleton<ILogger<WatchersFeature>>(logger));
        Login(replay, 1);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var polling = replay.Get<WatchersFeature>().RunAsync(stop.Token);
        try
        {
            using (File.Open(replay.Get<TokenStore>().FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                replay.Time.Advance(TimeSpan.FromSeconds(20));
                await logger.BothFailed.Task.WaitAsync(stop.Token);
                Assert.DoesNotContain("/characters/1/skillqueue", requests);
                Assert.DoesNotContain("/characters/1/orders", requests);
            }
            while (!requests.Contains("/characters/1/skillqueue") || !requests.Contains("/characters/1/orders"))
            {
                replay.Time.Advance(Cadence.PilotPollSpacing);
                await Task.Delay(10, stop.Token);
            }
        }
        finally
        {
            await stop.CancelAsync();
            try { await polling; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task LoginWakesAnIdleDeadlineRoundWithoutSkippingEndpointIntervals()
    {
        var clock = new FakeTimeProvider(Start);
        var requests = new ConcurrentQueue<string>();
        var firstRound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var esi = Client(clock, request =>
        {
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/').Split('/')[^1];
            requests.Enqueue(path);
            if (path == "notifications") firstRound.TrySetResult();
            if (path == "skillqueue" && requests.Count(item => item == path) == 2) refreshed.TrySetResult();
            return path switch
            {
                "online" => Json(new { online = true }),
                "location" => Json(new { solar_system_id = ReplayEngine.Tama }),
                _ => Json(Array.Empty<object>())
            };
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig { SystemReports = false }, esi,
            configure: b => b.Services.AddSingleton(new EveClientProbe(() => false)));
        Login(replay, 1);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var polling = replay.Get<WatchersFeature>().RunAsync(stop.Token);
        try
        {
            Advance(TimeSpan.FromSeconds(20));
            await firstRound.Task.WaitAsync(stop.Token);
            Advance(TimeSpan.FromMinutes(6));
            Assert.Single(requests, path => path == "skillqueue");
            await replay.Get<PositionFeature>().PollPositionsAsync(false, false, stop.Token);
            await refreshed.Task.WaitAsync(stop.Token);
            Assert.Single(requests, path => path == "planets");
            Assert.Single(requests, path => path == "contracts");
            Assert.Single(requests, path => path == "notifications");
        }
        finally
        {
            await stop.CancelAsync();
            try { await polling; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        void Advance(TimeSpan duration) { clock.Advance(duration); replay.Time.Advance(duration); }
    }

    [Fact]
    public async Task ExpiredExtractorsStayGroupedByNamedPlanetUntilRestartedOrRemoved()
    {
        const long planet = 40009077;
        using var sde = new FakeSde();
        var clock = new FakeTimeProvider(Start);
        var expiry = Start.AddMinutes(1);
        var restarted = false;
        var unavailable = false;
        using var esi = Client(clock, request => request.RequestUri!.AbsolutePath.TrimEnd('/') switch
        {
            "/characters/1/planets" => Json(new[] { new { planet_id = planet, solar_system_id = ReplayEngine.Jita } }),
            "/characters/1/planets/40009077" when unavailable => new(HttpStatusCode.Forbidden),
            "/characters/1/planets/40009077" => Json(new { pins = restarted
                ? [new { pin_id = 1, expiry_time = clock.GetUtcNow().UtcDateTime.AddMinutes(10) }]
                : new[] { new { pin_id = 1, expiry_time = expiry }, new { pin_id = 2, expiry_time = expiry } } }),
            _ => Json(Array.Empty<object>())
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig(), esi,
            configure: b => b.Services.AddSingleton(new UniverseService(esi, sde.Tables, sde.Service)));
        var pilot = Login(replay, 1);
        var watchers = replay.Get<WatchersFeature>();
        await watchers.CheckDeadlinesAsync(pilot, default);
        Assert.Equal(2, Pi().Count);
        Advance(1);
        AssertIdle();
        Advance(29);
        await watchers.CheckDeadlinesAsync(pilot, default);
        AssertIdle();
        unavailable = true;
        Advance(30);
        await watchers.CheckDeadlinesAsync(pilot, default);
        AssertIdle();
        Assert.Equal("partial", Assert.Single(watchers.Deadlines()).Checks.Single(c => c.Source == "PI").State);
        unavailable = false;
        restarted = true;
        Advance(30);
        await watchers.CheckDeadlinesAsync(pilot, default);
        Assert.Equal("extractor", Assert.Single(Pi()).Kind);

        IReadOnlyList<WatchersFeature.Deadline> Pi() => Assert.Single(watchers.Deadlines()).Checks.Single(c => c.Source == "PI").Items;
        void AssertIdle()
        {
            var idle = Assert.Single(Pi());
            Assert.Equal(new WatchersFeature.Deadline("extractor_idle", expiry, 2, "Jita IV", planet), idle);
        }
        void Advance(int minutes)
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            replay.Time.Advance(TimeSpan.FromMinutes(minutes));
        }
    }

    private sealed class PollLogger : ILogger<WatchersFeature>
    {
        private int _failures;
        internal TaskCompletionSource BothFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> format)
        {
            if (level == LogLevel.Warning && exception is IOException && Interlocked.Increment(ref _failures) == 2)
                BothFailed.TrySetResult();
        }
    }

    [Fact]
    public async Task DeadlinesRetainSeparateCoverageForEachPilotAndSource()
    {
        var clock = new FakeTimeProvider(Start);
        var failQueue = false;
        var requests = new List<(string, string?)>();
        using var esi = Client(clock, request =>
        {
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/') + "/";
            requests.Add((path, request.Headers.Authorization?.Parameter));
            return path switch
            {
                "/characters/1/skillqueue/" when failQueue => new(HttpStatusCode.Forbidden),
                "/characters/1/skillqueue/" => Json(new[] { new { finish_date = Start.AddHours(2) } }),
                "/characters/2/skillqueue/" => Json(Array.Empty<int>()),
                "/characters/1/industry/jobs/" => Json(Array.Empty<int>()),
                "/characters/2/industry/jobs/" => Json(new[] { new { job_id = 5, status = "ready" } }),
                "/characters/1/planets/" => Json(new[] { new { planet_id = 44, solar_system_id = ReplayEngine.Tama } }),
                "/characters/1/planets/44/" => Json(new { pins = new[] { new { pin_id = 12, expiry_time = Start.AddHours(1) } } }),
                "/characters/2/planets/" => new(HttpStatusCode.Forbidden),
                "/characters/1/contracts/" => Json(Array.Empty<int>()),
                "/characters/2/contracts/" => Json(new[] { new { contract_id = 3, type = "courier", status = "in_progress",
                    date_accepted = Start.AddHours(-22), days_to_complete = 1 } }),
                "/characters/1/notifications/" => Json(Array.Empty<int>()),
                "/characters/2/notifications/" => Json(new[] { new { notification_id = 6, type = "WarDeclared",
                    timestamp = Start, text = "warID: 77" } }),
                "/characters/2/" => Json(new { corporation_id = 100 }),
                "/wars/77/" => Json(new { id = 77, started = Start.AddHours(1), defender = new { corporation_id = 100 } }),
                _ => throw new InvalidOperationException(path)
            };
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig(), esi);
        var first = Login(replay, 1);
        var second = Login(replay, 2);
        replay.Pilot.SetWho(first);
        var watch = replay.Get<WatchersFeature>();

        await watch.CheckDeadlinesAsync(first, CancellationToken.None);
        await watch.CheckDeadlinesAsync(second, CancellationToken.None);
        var before = watch.Deadlines();
        Assert.Equal(new[] { "training", "extractor" }, before.Single(g => g.PilotId == 1).Checks.SelectMany(c => c.Items).Select(i => i.Kind));
        var secondChecks = before.Single(g => g.PilotId == 2).Checks;
        Assert.Equal(new[] { "queue_empty", "jobs_ready", "contract_due", "war_starts" }, secondChecks.SelectMany(c => c.Items).Select(i => i.Kind));
        Assert.Equal("unavailable", secondChecks.Single(c => c.Source == "PI").State);
        Assert.All(requests.Where(r => r.Item1.StartsWith("/characters/1/")), r => Assert.Equal("token-1", r.Item2));
        Assert.All(requests.Where(r => r.Item1.StartsWith("/characters/2/") && r.Item1 != "/characters/2/"),
            r => Assert.Equal("token-2", r.Item2));

        failQueue = true;
        clock.Advance(TimeSpan.FromMinutes(21));
        replay.Time.Advance(TimeSpan.FromMinutes(21));
        await watch.CheckDeadlinesAsync(first, CancellationToken.None);
        var failed = watch.Deadlines().Single(g => g.PilotId == 1).Checks.Single(c => c.Source == "Skills");
        Assert.Equal("stale", failed.State);
        Assert.Equal(Start, failed.LastSuccess);
        Assert.Empty(failed.Items);
        Assert.Contains(watch.Deadlines().Single(g => g.PilotId == 2).Checks.SelectMany(c => c.Items), i => i.Kind == "war_starts");

        replay.Get<EveSsoService>().Logout(2);
        Assert.Equal(1, Assert.Single(watch.Deadlines()).PilotId);
    }

    [Fact]
    public async Task PositionsAndHistoryUseEachPilotsOwnTokenAndCadence()
    {
        var clock = new FakeTimeProvider(Start);
        var requests = new ConcurrentQueue<(long Pilot, string Path)>();
        using var esi = Client(clock, request =>
        {
            var parts = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var id = long.Parse(parts[1]);
            Assert.Equal($"token-{id}", request.Headers.Authorization?.Parameter);
            requests.Enqueue((id, parts[2]));
            return parts[2] switch
            {
                "online" => Json(new { online = id != 3 }),
                "location" => Json(new { solar_system_id = id == 1 ? ReplayEngine.Tama : ReplayEngine.Nourvukaiken }),
                "wallet" => Json(id * 100.0),
                "skills" => Json(new { total_sp = id * 1000, skills = Array.Empty<object>() }),
                "ship" => Json(new { ship_type_id = 587, ship_item_id = 123, ship_name = "Rifter" }),
                "assets" or "orders" => Json(Array.Empty<object>()),
                _ => new(HttpStatusCode.Forbidden)
            };
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig { SystemReports = false }, esi);
        Login(replay, 1);
        Login(replay, 2);
        Login(replay, 3);
        var position = replay.Get<PositionFeature>();
        await position.PollPositionsAsync(true, true, default);
        Assert.Equal(ReplayEngine.Tama, replay.Pilot.FixFor(1).SystemId);
        Assert.Equal(ReplayEngine.Nourvukaiken, replay.Pilot.FixFor(2).SystemId);
        Assert.False(replay.Pilot.FixFor(3).Online);

        position.MovedByLog(2, ReplayEngine.Kedama, ReplayEngine.Tama, Start, undocked: false);
        clock.Advance(TimeSpan.FromSeconds(10));
        replay.Time.Advance(TimeSpan.FromSeconds(10));
        await position.PollPositionsAsync(true, false, default);
        Assert.Equal(ReplayEngine.Tama, replay.Pilot.FixFor(1).SystemId);
        Assert.Equal(ReplayEngine.Kedama, replay.Pilot.FixFor(2).SystemId);

        await replay.Get<WatchersFeature>().CapturePilotHistoryAsync(default);
        var history = replay.Get<HistoryStore>();
        Assert.Equal(1000, Assert.Single(history.Snapshots(1)).TotalSp);
        Assert.Equal(2000, Assert.Single(history.Snapshots(2)).TotalSp);
        Assert.Empty(history.Snapshots(3));
        Assert.Equal(2, requests.Count(r => r.Path == "wallet"));
    }

    [Fact]
    public async Task TradingAltsSharePublicETagsAndResolvePerPilotIncidents()
    {
        var clock = new FakeTimeProvider(Start);
        var bookRequests = new List<string?>();
        var open = true;
        var rival = true;
        var forbidden = false;
        var ownRequests = new List<string>();
        using var esi = Client(clock, request =>
        {
            var path = request.RequestUri!.AbsolutePath.TrimEnd('/') + "/";
            if (path.EndsWith("/orders/") && path.StartsWith("/characters/"))
            {
                var token = request.Headers.Authorization!.Parameter!;
                ownRequests.Add(token);
                if (token == "token-3") return Json(new[] { Order(103, 92) });
                if (token == "token-2" && forbidden) return new(HttpStatusCode.Forbidden);
                return token == "token-2" && !open ? Json(Array.Empty<object>())
                    : Json(new[] { Order(token == "token-1" ? 101 : 102, token == "token-1" ? 100 : 95) });
            }
            if (path.StartsWith("/markets/"))
            {
                Assert.Null(request.Headers.Authorization);
                var etag = request.Headers.IfNoneMatch.SingleOrDefault()?.Tag;
                bookRequests.Add(etag);
                HttpResponseMessage response;
                if (etag == "\"same\"" && rival)
                    response = new(HttpStatusCode.NotModified);
                else
                {
                    var orders = new List<object> { Order(101, 100), Order(103, 92) };
                    if (open) orders.Add(Order(102, 95));
                    if (rival) orders.Add(Order(999, 90));
                    response = Json(orders);
                }
                response.Headers.ETag = new EntityTagHeaderValue(rival ? "\"same\"" : "\"clear\"");
                response.Content.Headers.Expires = clock.GetUtcNow().AddMinutes(5);
                return response;
            }
            return path == "/universe/names/" ? Json(new[] { new { id = 34, name = "Tritanium", category = "inventory_type" },
                new { id = 60003760, name = "Jita", category = "station" } }) : throw new InvalidOperationException(path);
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig { TradingAlts = [2] }, esi);
        var first = Login(replay, 1);
        var alt = Login(replay, 2);
        Login(replay, 3);
        var roster = replay.Get<PositionFeature>().TradingPilots();
        var watch = replay.Get<WatchersFeature>();
        Assert.Equal(new long[] { 1, 2 }, roster.Select(c => c.CharacterId).Order());

        await Poll(first);
        Assert.Empty(bookRequests);
        Assert.Equal(["token-1"], ownRequests);
        await Poll(alt);
        Assert.Contains("token-3", ownRequests);
        Assert.Single(bookRequests);
        Assert.Equal(new long[] { 1, 2 }, watch.OrderExceptions().Select(o => o.PilotId).Order());
        Assert.All(watch.OrderExceptions(), o => Assert.Equal(90m, o.RivalPrice));
        var firstDetection = watch.OrderExceptions().Single(o => o.PilotId == 1).At;

        Advance(6);
        Assert.All(watch.OrderExceptions(), o => { Assert.Equal("stale", o.Coverage); Assert.Null(o.RivalPrice); });
        await Poll(first);
        Assert.Equal(new string?[] { null, "\"same\"" }, bookRequests);
        Assert.Equal(firstDetection, watch.OrderExceptions().Single(o => o.PilotId == 1).At);
        Assert.Equal(2, replay.Alerts.All.Count(a => a.RuleId == "market.undercut"));

        forbidden = true;
        await Poll(alt);
        Assert.All(watch.OrderExceptions(), o => Assert.Null(o.RivalPrice));
        Assert.Equal("stale", watch.TradingChecks().Single(o => o.PilotId == 2).State);
        forbidden = false;
        open = false;
        await Poll(alt);
        Assert.Equal(1, Assert.Single(watch.OrderExceptions()).PilotId);

        Advance(6);
        rival = false;
        await Poll(first);
        Assert.Empty(watch.OrderExceptions());

        Advance(6);
        rival = true;
        await Poll(first);
        Assert.True(Assert.Single(watch.OrderExceptions()).At > firstDetection);
        Assert.Equal(3, replay.Alerts.All.Count(a => a.RuleId == "market.undercut"));

        Task Poll(StoredCharacter who) => watch.CheckTradingAsync(who, roster, CancellationToken.None);
        void Advance(int minutes)
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            replay.Time.Advance(TimeSpan.FromMinutes(minutes));
        }
    }

    private static StoredCharacter Login(ReplayEngine replay, long id)
    {
        var pilot = new StoredCharacter(id, $"Pilot {id}", $"refresh-{id}", [TradingOrderService.OrdersScope], Start);
        replay.Get<TokenStore>().Upsert(pilot);
        replay.Get<EveSsoService>().SeedAccessToken(id, $"token-{id}", TimeSpan.FromHours(1));
        return pilot;
    }

    private static object Order(long id, int price) => new
    {
        order_id = id, price, volume_remain = 100, type_id = 34, location_id = 60003760,
        region_id = 10000002, duration = 1, issued = Start, is_buy_order = false
    };

    private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static EsiClient Client(TimeProvider clock, Func<HttpRequestMessage, HttpResponseMessage> send)
        => new(new HttpClient(new Handler(send, clock)), new EsiClientOptions { CheckRouteHealth = false },
            NullLogger<EsiClient>.Instance, clock);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send, TimeProvider clock) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = send(request);
            response.Headers.Date = clock.GetUtcNow();
            return Task.FromResult(response);
        }
    }
}
