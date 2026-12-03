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
        Login(replay, 1, [TradingOrderService.OrdersScope, "esi-skills.read_skillqueue.v1"]);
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
        Login(replay, 1, SsoOptions.DefaultReadScopes);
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
        var pilot = Login(replay, 1, ["esi-planets.manage_planets.v1"]);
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
        var first = Login(replay, 1, SsoOptions.DefaultReadScopes);
        var second = Login(replay, 2, SsoOptions.DefaultReadScopes);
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
    public async Task ImportantNotificationsAlertForBothPilotsAfterSeeding()
    {
        var clock = new FakeTimeProvider(Start);
        var newNotice = false;
        using var esi = Client(clock, request =>
        {
            Assert.EndsWith("/notifications", request.RequestUri!.AbsolutePath.TrimEnd('/'));
            var seeded = new { notification_id = 1, type = "StructureUnderAttack", timestamp = Start };
            var fresh = new { notification_id = 2, type = "StructureUnderAttack", timestamp = Start + Cadence.NotificationsEvery };
            return Json(newNotice ? new[] { seeded, fresh } : new[] { seeded });
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig(), esi);
        string[] scopes = ["esi-characters.read_notifications.v1"];
        var followed = Login(replay, 1, scopes);
        var alt = Login(replay, 2, scopes);
        replay.Pilot.SetWho(followed);
        var watch = replay.Get<WatchersFeature>();

        await watch.CheckDeadlinesAsync(followed, default);
        await watch.CheckDeadlinesAsync(alt, default);
        Assert.Empty(replay.Alerts.All);

        newNotice = true;
        clock.Advance(Cadence.NotificationsEvery);
        replay.Time.Advance(Cadence.NotificationsEvery);
        await watch.CheckDeadlinesAsync(followed, default);
        await watch.CheckDeadlinesAsync(alt, default);

        Assert.Collection(replay.Alerts.All,
            alert => Assert.Equal((followed.CharacterId, "StructureUnderAttack · 12:10 UTC"), (alert.CharacterId, alert.Text)),
            alert => Assert.Equal((alt.CharacterId, $"{alt.Name} · StructureUnderAttack · 12:10 UTC"), (alert.CharacterId, alert.Text)));
    }

    [Fact]
    public async Task IndustryKeepsReadyCountWhenAnotherJobFinishesBetweenPolls()
    {
        var clock = new FakeTimeProvider(Start);
        using var esi = Client(clock, request =>
        {
            Assert.EndsWith("/industry/jobs", request.RequestUri!.AbsolutePath.TrimEnd('/'));
            return Json(new[]
            {
                new { job_id = 1, status = "ready", end_date = Start.AddHours(-2), blueprint_type_id = 587 },
                new { job_id = 2, status = "ready", end_date = Start.AddHours(-1), blueprint_type_id = 587 },
                new { job_id = 3, status = "active", end_date = Start.AddMinutes(2), blueprint_type_id = 587 }
            });
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig(), esi);
        var pilot = Login(replay, 1, ["esi-industry.read_character_jobs.v1"]);
        var watchers = replay.Get<WatchersFeature>();
        await watchers.CheckDeadlinesAsync(pilot, default);

        var before = GetIndustry();
        Assert.Equal(2, Assert.Single(before.Items, i => i.Kind == "jobs_ready").Count);
        Assert.Equal("Rifter", Assert.Single(before.Items, i => i.Kind == "job_due").Subject);

        replay.Time.Advance(TimeSpan.FromMinutes(2));
        var after = GetIndustry();
        Assert.Equal(before.LastSuccess, after.LastSuccess);
        Assert.Equal(2, Assert.Single(after.Items, i => i.Kind == "jobs_ready").Count);
        Assert.Equal("Rifter", Assert.Single(after.Items, i => i.Kind == "job_ready").Subject);
        Assert.DoesNotContain(after.Items, i => i.Kind == "job_due");

        WatchersFeature.DeadlineCheck GetIndustry() => Assert.Single(Assert.Single(watchers.Deadlines()).Checks, c => c.Source == "Industry");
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
            var suffix = string.Join('/', parts.Skip(2));
            requests.Enqueue((id, suffix));
            return suffix switch
            {
                "online" => Json(new { online = id != 3 }),
                "location" => Json(new { solar_system_id = id == 1 ? ReplayEngine.Tama : ReplayEngine.Nourvukaiken }),
                "wallet" => Json(id * 100.0),
                "skills" => Json(new { total_sp = id * 1000, skills = Array.Empty<object>() }),
                "ship" => Json(new { ship_type_id = 587, ship_item_id = 123, ship_name = "Rifter" }),
                "assets" or "orders" or "wallet/journal" or "wallet/transactions" => Json(Array.Empty<object>()),
                _ => new(HttpStatusCode.Forbidden)
            };
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig { SystemReports = false }, esi);
        Login(replay, 1, SsoOptions.DefaultReadScopes);
        Login(replay, 2, SsoOptions.DefaultReadScopes);
        Login(replay, 3, SsoOptions.DefaultReadScopes);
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
    public async Task OnlineAlertTracksObservedTransitionsAcrossGrantChanges()
    {
        var clock = new FakeTimeProvider(Start);
        bool online = true;
        using var esi = Client(clock, request => request.RequestUri!.AbsolutePath.TrimEnd('/').EndsWith("/online")
            ? Json(new { online })
            : Json(new { solar_system_id = ReplayEngine.Tama }));
        using var replay = new ReplayEngine(Start, new ComputerConfig { SystemReports = false }, esi);
        var original = Login(replay, 1, SsoOptions.DefaultScopes);
        var position = replay.Get<PositionFeature>();
        int transitions = 0;
        position.CameOnline += () => transitions++;

        await Poll();
        Assert.Equal(1, transitions);

        var upgraded = Login(replay, 1, SsoOptions.DefaultReadScopes);
        Assert.NotEqual(original.GrantId, upgraded.GrantId);
        await Poll();
        Assert.Equal(1, transitions);

        online = false;
        await Poll();
        Assert.False(replay.Pilot.FixFor(1).Online);

        online = true;
        await Poll();
        Assert.Equal(2, transitions);

        async Task Poll()
        {
            clock.Advance(TimeSpan.FromMinutes(2));
            replay.Time.Advance(TimeSpan.FromMinutes(2));
            await position.PollPositionsAsync(true, true, default);
        }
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

    [Fact]
    public async Task TrackingGrantDoesNotPollDeadlinesAndANewGrantOnlyPollsItsAllowedSource()
    {
        var clock = new FakeTimeProvider(Start);
        var paths = new List<string>();
        using var esi = Client(clock, request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Json(Array.Empty<object>());
        });
        using var replay = new ReplayEngine(Start, new ComputerConfig(), esi);
        var watch = replay.Get<WatchersFeature>();
        var tracking = Login(replay, 1, SsoOptions.DefaultScopes);
        await watch.CheckDeadlinesAsync(tracking, default);
        Assert.Empty(paths);
        Assert.All(Assert.Single(watch.Deadlines()).Checks, check => Assert.Equal("permission_required", check.State));

        var skills = Login(replay, 1, ["esi-skills.read_skillqueue.v1"]);
        await watch.CheckDeadlinesAsync(skills, default);
        Assert.Equal(["/characters/1/skillqueue"], paths);
        Assert.Equal("ready", Assert.Single(watch.Deadlines()).Checks.Single(c => c.Source == "Skills").State);

        Login(replay, 1, SsoOptions.DefaultScopes);
        await watch.CheckDeadlinesAsync(skills, default);
        Assert.Single(paths);
        Assert.All(Assert.Single(watch.Deadlines()).Checks, check => Assert.Equal("permission_required", check.State));
    }

    [Fact]
    public async Task ChangelogReportsBreakingAndRemovedEntriesNewerThanThePinnedDate()
    {
        var clock = new FakeTimeProvider(Start);
        using var esi = Client(clock, _ => Json(new
        {
            changelog = new Dictionary<string, object>
            {
                ["2026-11-21"] = new[]
                {
                    Entry("breaking", "/breaking", "2026-11-21"),
                    Entry("removed", "/removed", "2026-11-21"),
                    Entry("added", "/added", "2026-11-21"),
                    Entry("breaking", "/pinned", "2026-11-19")
                }
            }
        }));
        using var replay = new ReplayEngine(Start, new ComputerConfig(), esi);
        var watchers = replay.Get<WatchersFeature>();
        await watchers.CheckEsiChangelogAsync(default);
        var alert = Assert.Single(replay.Alerts.All, alert => alert.RuleId == "esi.changelog");
        Assert.Contains("GET /breaking", alert.Text);
        Assert.Contains("GET /removed", alert.Text);
        Assert.DoesNotContain("GET /added", alert.Text);
        Assert.DoesNotContain("GET /pinned", alert.Text);
        replay.Time.Advance(TimeSpan.FromDays(1));
        await watchers.CheckEsiChangelogAsync(default);
        Assert.Single(replay.Alerts.All, alert => alert.RuleId == "esi.changelog");

        static object Entry(string type, string path, string date)
            => new { type, path, method = "GET", compatibility_date = date };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateCacheCannotOutliveAReplacementLogin(bool sameGrant)
    {
        const string path = "/characters/1/wallet";
        var (esi, handler) = TestEsiClientFactory.Create();
        using (esi)
        using (var replay = new ReplayEngine(Start, new ComputerConfig(), esi))
        {
            handler.QueueResponse(HttpStatusCode.OK, 100, etag: "private", cacheControl: "max-age=3600");
            var broad = Login(replay, 1, [EsiReadScopes.Wallet, EsiReadScopes.Location]);
            var sso = replay.Get<EveSsoService>();
            var me = replay.Get<CharacterDataService>();
            var oldAuth = await sso.GetAuthAsync(1, default);
            Assert.Equal(100, (await me.GetRawAsync(broad, path, default)).Data.GetInt32());
            Assert.Equal(100, (await me.GetRawAsync(broad, path, default)).Data.GetInt32());
            Assert.Single(handler.Requests);

            var narrow = broad with
            {
                GrantId = sameGrant ? broad.GrantId : Guid.NewGuid(),
                Scopes = [EsiReadScopes.Wallet]
            };
            replay.Get<TokenStore>().Upsert(narrow);
            sso.SeedAccessToken(1, "narrow", TimeSpan.FromHours(1));
            handler.QueueResponse(HttpStatusCode.Forbidden);
            var forbidden = await Assert.ThrowsAsync<EsiApiException>(() => me.GetRawAsync(narrow, path, default));
            Assert.Equal(403, forbidden.StatusCode);
            Assert.Empty(handler.LastRequest.Headers.IfNoneMatch);
            await Assert.ThrowsAsync<SsoException>(() => esi.GetAsync<int>(path, oldAuth));
            Assert.Equal(2, handler.Requests.Count);
        }
    }

    private static StoredCharacter Login(ReplayEngine replay, long id, IEnumerable<string>? scopes = null)
    {
        var pilot = new StoredCharacter(id, $"Demo Pilot {id}", $"refresh-{id}", scopes?.ToList() ?? [TradingOrderService.OrdersScope], Start);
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
