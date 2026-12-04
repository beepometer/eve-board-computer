using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

[CollectionDefinition("Engine channel", DisableParallelization = true)]
public sealed class EngineChannelCollection { }

/// <summary>The engine channel: the MCP process (client) against an engine host (server) over a real named pipe.</summary>
[Collection("Engine channel")]
public class EngineChannelTests : IDisposable
{
#if !WINDOWS
    private DirectoryInfo? _socketFolder;
#endif

    public void Dispose()
    {
#if !WINDOWS
        _socketFolder?.Delete(recursive: true);
#endif
    }

    /// <summary>An engine host stand-in: records calls, keeps real settings (a store without a file).</summary>
    internal sealed class FakeEngine : IBoardComputerView
    {
        public readonly SettingsStore Settings = new(null);
        public readonly List<(string Text, int Priority, DateTime At)> Said = [];
        public Func<JsonObject, ComputerConfig>? Configure { get; init; }
        public Func<RouteRequest?, CancellationToken, long?, Task<object>>? OnRoute { get; set; }
        public Func<BoardResultDraft, string, CancellationToken, Task<Guid>>? OnBoardSave { get; init; }
        public Func<WatchRuleDraft, string, CancellationToken, Task<WatchRuleView>>? OnWatchPropose { get; init; }
        public PilotNow? Pilot { get; init; }
        public Func<Task<List<string>>>? OnBriefing { get; init; }

        public Task<object> StatusAsync(CancellationToken ct) => Task.FromResult<object>(new { running = true, system = "Amamake", kills = 12 });
        public Task<List<Alert>> RecentAsync(int count, CancellationToken ct)
            => Task.FromResult(Enumerable.Range(0, count).Select(i => new Alert(new DateTime(2026, 11, 29, 12, 0, i, DateTimeKind.Utc), i % 3, "kill", $"alert {i}")).ToList());
        public Task<PilotNow> PilotAsync(CancellationToken ct, long? characterId = null) => Task.FromResult(Pilot ?? new PilotNow("Demo Pilot", "InSpace", "Hek", null, false, true,
            new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc),
            new PilotSession.Report(new DateTime(2026, 11, 29, 11, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc), "Hek", 12_000_000, 4, 500, 900, "Guristas", 3, 0, 40)));
        public Task<List<string>> BriefingAsync(long? characterId, CancellationToken ct)
            => OnBriefing?.Invoke() ?? Task.FromResult(new List<string> { $"briefing for {characterId}" });
        public Task<object> FightAsync(CancellationToken ct) => Task.FromResult<object>(new { active = false });
        public Task<object> ThreatsAsync(CancellationToken ct) => Task.FromResult<object>(new { camps = Array.Empty<object>() });
        public Task<object> VoicesAsync(CancellationToken ct) => Task.FromResult<object>(new { engine = "windows" });
        public Task SayAsync(string text, int priority, DateTime raisedAt, CancellationToken ct)
        {
            lock (Said) Said.Add((text, priority, raisedAt));
            return Task.CompletedTask;
        }
        public Task<ComputerConfig> ConfigAsync(CancellationToken ct) => Task.FromResult(SettingsStore.Redacted(Settings.Current));
        public Task<object> AssistantReadAsync(string action, long pilotId, string? kind, string? objectRef, string? id,
            Guid? tripId, int count, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid> BoardSaveAsync(BoardResultDraft draft, string actor, CancellationToken ct)
            => OnBoardSave?.Invoke(draft, actor, ct) ?? throw new NotSupportedException();
        public Task<WatchRuleView> WatchProposeAsync(WatchRuleDraft draft, string actor, CancellationToken ct)
            => OnWatchPropose?.Invoke(draft, actor, ct) ?? throw new NotSupportedException();

        public Task<ComputerConfig> ConfigureAsync(JsonObject patch, CancellationToken ct, string actor = "Assistant")
            => Task.FromResult(SettingsStore.Redacted(Configure?.Invoke(patch) ?? Settings.Apply(patch)));
        public Task FightAnchorAsync(double? shield, double? armor, double? hull, string source, CancellationToken ct) => Task.CompletedTask;
        public Task FightMissionAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct, long? characterId = null) => Task.CompletedTask;
        public readonly List<RouteRequest?> Routes = [];
        public Task<object> RouteAsync(RouteRequest? request, CancellationToken ct, long? characterId = null)
        {
            lock (Routes) Routes.Add(request);
            return OnRoute?.Invoke(request, ct, characterId)
                ?? Task.FromResult<object>(new { route = new { destination = "Amamake", jumps_left = 4 } });
        }
        public Task<object> IntelAsync(CancellationToken ct) => Task.FromResult<object>(new { mean = 0.6 });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionKeepsHistoryWhenLocationOrNamesAndBriefingFail(bool namesFail)
    {
        const long id = 90000001;
        using var data = new FakeSde();
        var logs = new EveLogService(new EveLogOptions { Path = data.Folder });
        var history = new HistoryStore(new ComputerOptions { DataPath = data.Folder });
        var now = DateTime.UtcNow;
        history.AddSession(id, new PilotSession.Report(now.AddMinutes(-5), now, "Jita", 1000, 1, 0, 0, null, 0, 0, 1));

        var (esi, http) = TestEsiClientFactory.Create();
        using var esiClient = esi;
        using var ssoHttp = new HttpClient();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens.bin") };
        var tokens = new TokenStore(options, null);
        tokens.Upsert(new StoredCharacter(id, "Demo Pilot", "refresh", SsoOptions.DefaultScopes.ToList(), DateTimeOffset.UtcNow));
        var sso = new EveSsoService(options, tokens, ssoHttp, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(id, "test-token", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, sso, new UniverseService(esi, data.Tables, data.Service),
            new SearchService(esi), new MarketService(esi));
        if (namesFail)
            http.QueueJsonResponse(new { solar_system_id = 30000142, structure_id = 1000000000001L });
        else
            http.QueueResponse(HttpStatusCode.Unauthorized);
        var engine = new FakeEngine
        {
            Pilot = new PilotNow("Demo Pilot", "Unknown", null, null, null, null, null, null, id),
            OnBriefing = () => throw new InvalidOperationException("ESI rejected the request (401 Unauthorized).")
        };

        using var result = JsonDocument.Parse(await ComputerTools.Session(engine, history, me, logs));
        var summary = result.RootElement.GetProperty("summary");
        var unavailable = summary.GetProperty("unavailable").EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Contains(unavailable, note => note.StartsWith("briefing:") && note.Contains("401"));
        Assert.False(summary.TryGetProperty("briefing", out _));
        Assert.Equal(1000, Assert.Single(result.RootElement.GetProperty("data").EnumerateArray()).GetProperty("bounty_isk").GetDouble());
        Assert.Single(http.Requests);
        if (namesFail)
        {
            var pilot = summary.GetProperty("pilot");
            Assert.Equal("Jita", pilot.GetProperty("system").GetString());
            Assert.False(pilot.TryGetProperty("station", out _));
            Assert.Contains(unavailable, note => note.Contains(EsiReadScopes.Structure));
        }
        else
        {
            Assert.False(summary.TryGetProperty("pilot", out _));
            Assert.Contains(unavailable, note => note.StartsWith("location:") && note.Contains("401"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Session_UsesTheGameLogFilesAndFallsBackWhenLocationIsUnknown(bool hasLogLocation)
    {
        const long id = 90000001;
        using var data = new FakeSde();
        var folder = Directory.CreateDirectory(Path.Combine(data.Folder, "Gamelogs"));
        var now = DateTime.UtcNow.AddMinutes(-5);
        void Write(string name, int age, params string[] lines)
        {
            var started = now.AddMinutes(-age);
            var entries = lines.Select((line, i) => $" [ {started.AddMinutes(i):yyyy.MM.dd HH:mm:ss} ] {line}");
            File.WriteAllLines(Path.Combine(folder.FullName, name),
                ["Listener: Demo Pilot", $"Session Started: {started:yyyy.MM.dd HH:mm:ss}", .. entries]);
        }
        Write("old.txt", 60, "(info) Quiet login");
        Write("20261128_193507_90000001.txt", 20, "(None) Jumping from Jita to Perimeter",
            "(bounty) 1,000 ISK added", "(combat) 42 from Demo Target - Hits");
        Write("20261128_193508_90000002.txt", 15, "(info) Another pilot's login");
        Write("empty.txt", 10);

        var logs = new EveLogService(new EveLogOptions { Path = data.Folder });
        using var logSummary = JsonDocument.Parse(await LogTools.ReadGamelog(logs, hours: 2));
        Assert.Equal(3, logSummary.RootElement.GetProperty("sessions").GetArrayLength());
        var history = new HistoryStore(new ComputerOptions { DataPath = data.Folder });
        var (esi, http) = TestEsiClientFactory.Create();
        using var esiClient = esi;
        using var ssoHttp = new HttpClient();
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens.bin") };
        var tokens = new TokenStore(options, null);
        tokens.Upsert(new StoredCharacter(id, "Demo Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow));
        var sso = new EveSsoService(options, tokens, ssoHttp, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(id, "test-token", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, sso, new UniverseService(esi, data.Tables, data.Service),
            new SearchService(esi), new MarketService(esi));
        if (!hasLogLocation)
            http.QueueJsonResponse(new { solar_system_id = 30000142, station_id = 60003760 });
        var engine = new FakeEngine
        {
            Pilot = new PilotNow("Demo Pilot", hasLogLocation ? "InSpace" : "Unknown", null, null, false, false, now, null, id)
        };

        using var result = JsonDocument.Parse(await ComputerTools.Session(engine, history, me, logs, limit: 2));
        var root = result.RootElement;
        var recent = root.GetProperty("data");
        Assert.Equal(2, recent.GetArrayLength());
        Assert.Equal(1000, recent[0].GetProperty("bounty_isk").GetDouble());
        Assert.Equal(42, recent[0].GetProperty("damage_taken").GetInt64());
        Assert.Equal("Jita", recent[0].GetProperty("from_system").GetString());
        Assert.Equal(1, recent[0].GetProperty("jumps").GetInt32());
        Assert.Equal(0, recent[1].GetProperty("bounty_isk").GetDouble());
        var pilot = root.GetProperty("summary").GetProperty("pilot");
        Assert.Equal(hasLogLocation ? "InSpace" : "Docked", pilot.GetProperty("where").GetString());
        if (hasLogLocation)
            Assert.Empty(http.Requests);
        else
        {
            Assert.Equal("Jita", pilot.GetProperty("system").GetString());
            Assert.Contains("Jita IV", pilot.GetProperty("station").GetString());
            Assert.Equal($"/characters/{id}/location", Assert.Single(http.Requests).RequestUri!.AbsolutePath.TrimEnd('/'));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task RerouteStop_ListsTheRouteIdParameterFirst(string? text)
    {
        var engine = new FakeEngine();
        var result = await ComputerTools.ComputerWrite(engine, null!, "reroute_stop", text);

        Assert.Equal("Invalid parameter: Pass the route ID in text.", result);
        Assert.Empty(engine.Routes);
    }

    [Fact]
    public async Task Route_CrossesTheChannel()
    {
        var (engine, client, stop, _) = await Start();
        using var _s = stop;

        // Under a loaded test run the pipe may open after the first connect attempt gives up
        for (var i = 0; i < 20 && engine.Routes.Count == 0; i++)
            try { await client.RouteAsync(null, default); }
            catch (InvalidOperationException) { await Task.Delay(100); }
        engine.Routes.Clear();

        var set = JsonSerializer.Serialize(await client.RouteAsync(new RouteRequest(30002537, AddWaypoint: true, First: true), default));
        await client.RouteAsync(null, default);

        Assert.Equal("""{"route":{"destination":"Amamake","jumps_left":4}}""", set);
        Assert.Equal(2, engine.Routes.Count);
        Assert.Equal(new RouteRequest(30002537, true, true), engine.Routes[0]! with { Systems = null });
        Assert.Null(engine.Routes[1]);
    }

    private string NewPipe()
    {
#if WINDOWS
        return $"EveBoardComputer-test-{Guid.NewGuid():N}";
#else
        _socketFolder ??= Directory.CreateTempSubdirectory("ebc-");
        return Path.Combine(_socketFolder.FullName, $"{Guid.NewGuid():N}.sock");
#endif
    }

    private static string NewMutex() => $"{EngineOwnership.MutexName}-test-{Guid.NewGuid():N}";

    [Fact]
    public async Task LostRouteReplyIsUncertainAndDoesNotRepeatTheWaypointOrTheEngineCommand()
    {
        const long characterId = 90000001;
        var folder = Directory.CreateTempSubdirectory("evebc-route-reply-");
        var pipe = NewPipe();
        using var stop = new CancellationTokenSource();
        long? addressed = null;
        var engine = new FakeEngine();
        var server = EngineChannel.ServeAsync(pipe, engine, null, null, stop.Token);
        var starts = 0;
        var client = new RemoteBoardComputer(pipe, startEngine: () => { starts++; return false; });
        try
        {
            var (esi, http) = TestEsiClientFactory.Create();
            using var esiClient = esi;
            http.QueueResponse(HttpStatusCode.NoContent);
            var ssoOptions = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(folder.FullName, "tokens.bin") };
            var tokens = new TokenStore(ssoOptions, null);
            tokens.Upsert(new StoredCharacter(characterId, "Test Pilot", "refresh", ["esi-ui.write_waypoint.v1"], DateTimeOffset.UtcNow));
            using var ssoHttp = new HttpClient();
            var sso = new EveSsoService(ssoOptions, tokens, ssoHttp, NullLogger<EveSsoService>.Instance);
            sso.SeedAccessToken(characterId, "test-token", TimeSpan.FromMinutes(20));
            var search = new SearchService(esi);
            var me = new CharacterDataService(esi, sso, new UniverseService(esi), search, new MarketService(esi));
            engine.OnRoute = async (request, ct, id) =>
            {
                addressed = id;
                await me.SetWaypointAsync(id!.Value, request!.WaypointId!.Value, request.AddWaypoint, request.First, ct);
                stop.Cancel(); // close the channel after the ESI write, before it can reply
                return new { watching = true };
            };
            var sde = new SdeService(new SdeOptions { Path = folder.FullName }, NullLogger<SdeService>.Instance);
            var data = ReplayEngine.Sde();
            const string generation = "route-watch-test";
            data.Version = SdeLite.CurrentVersion;
            data.Source = generation;
            void WriteCache<T>(string fileName, T value)
            {
                using var file = File.Create(Path.Combine(folder.FullName, fileName));
                using var compressed = new GZipStream(file, CompressionMode.Compress);
                JsonSerializer.Serialize(compressed, value);
            }
            var toolsKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(generation)));
            WriteCache($"sde-tools-{toolsKey}.json.gz", data.Tools);
            WriteCache("sde-core.json.gz", data);
            Assert.Contains(ReplayEngine.Tama, (await sde.GetAsync()).Systems.Keys);

            var checkedRoute = new ActionTools.CheckedRoute(characterId, ReplayEngine.Tama, [ReplayEngine.Tama]);
            var result = await ActionTools.SetDestination(me, search, sde, ReplayEngine.Tama.ToString(),
                checkedRoute: checkedRoute, computer: client);

            Assert.Contains("Engine outcome uncertain", result, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("/ui/autopilot/waypoint", Assert.Single(http.Requests).RequestUri!.AbsolutePath);
            Assert.Equal(ReplayEngine.Tama, Assert.Single(engine.Routes)!.DestinationSystemId);
            Assert.Equal(checkedRoute.Systems, engine.Routes[0]!.Systems);
            Assert.Equal(characterId, addressed);
            Assert.Equal(0, starts);
        }
        finally
        {
            stop.Cancel();
            await server;
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task QualifiedCommandsAreCheckedByTheOwningEngine()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        using var replay = new ReplayEngine(now, new ComputerConfig { Voice = false });
        var view = replay.Get<IBoardComputerView>();
        var route = replay.Get<RouteFeature>();
        var pilotA = new StoredCharacter(1, "Pilot A", "", [], now);
        var pilotB = new StoredCharacter(2, "Pilot B", "", [], now);
        replay.Pilot.SetWho(pilotA);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);

        var pipe = NewPipe();
        using var stop = new CancellationTokenSource();
        var server = EngineChannel.ServeAsync(pipe, view, null, null, stop.Token);
        var client = new RemoteBoardComputer(pipe, startEngine: null);
        var request = new RouteRequest(ReplayEngine.Okkamon);
        List<FightState.MissionWave> waves = [new("Wave one", null, "Frigate")];
        try
        {
            Assert.Equal(1L, (await client.PilotAsync(default, 1)).CharacterId);
            await Assert.ThrowsAsync<EngineCharacterMismatchException>(() => client.PilotAsync(default, 2));
            await Assert.ThrowsAsync<EngineCharacterMismatchException>(() => client.RouteAsync(null, default, 2));
            await Assert.ThrowsAsync<EngineCharacterMismatchException>(() => client.RouteAsync(request, default, 2));
            await Assert.ThrowsAsync<EngineCharacterMismatchException>(() => client.FightMissionAsync("Wrong pilot", waves, default, 2));
            Assert.Null(route.Watch.Current);
            Assert.Null(replay.GameLog.Fight.MissionTitle);

            await client.RouteAsync(request, default, 1);
            await client.FightMissionAsync("Mission A", waves, default, 1);
            Assert.Equal(ReplayEngine.Okkamon, Assert.Single(route.Watch.Current!.Destinations));
            Assert.Equal("Mission A", replay.GameLog.Fight.MissionTitle);

            replay.Pilot.SetWho(pilotB);
            await Assert.ThrowsAsync<EngineCharacterMismatchException>(() => client.PilotAsync(default, 1));
            Assert.Null((await client.PilotAsync(default, 2)).System);
            Assert.Null(route.Watch.Current);
            Assert.Null(replay.GameLog.Fight.MissionTitle);
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    [Fact]
    public async Task DesktopRetriesTakeoverWhenTheHeadlessPipeOpensLate()
    {
        var pipe = NewPipe();
        var mutex = NewMutex();
        var timeout = TimeSpan.FromSeconds(30);
        var headlessReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openPipe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var yieldRequests = 0;
        using var headlessStop = new CancellationTokenSource();
        using var trayStop = new CancellationTokenSource();
        var headless = new EngineOwnership().RunAsync(mutex, Timeout.InfiniteTimeSpan, () => { }, async ct =>
        {
            headlessReady.SetResult();
            await openPipe.Task.WaitAsync(ct);
            var server = EngineChannel.ServeAsync(pipe, new FakeEngine(),
                (method, _) => ValueTask.FromResult<JsonNode?>(method == "yield" ? new JsonObject { ["yielding"] = true } : null), null, ct,
                method =>
                {
                    if (method != "yield") return;
                    Interlocked.Increment(ref yieldRequests);
                    _ = headlessStop.CancelAsync();
                });
            listening.SetResult();
            await server;
        }, headlessStop.Token);
        Task<bool>? desktop = null;
        try
        {
            await headlessReady.Task.WaitAsync(timeout);
            var becameActive = false;
            desktop = new EngineOwnership().RunAsync(mutex, Timeout.InfiniteTimeSpan, () => { }, _ =>
            {
                becameActive = true;
                return Task.CompletedTask;
            }, trayStop.Token, async ct =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                await EngineChannelServer.AskHeadlessEngineToYieldAsync(pipe, ct);
                if (attempt == 1) openPipe.SetResult();
            });
            if (await Task.WhenAny(desktop, Task.Delay(timeout)) != desktop)
                Assert.Fail($"Desktop takeover timed out after {attempts} attempt(s). First attempt finished: {openPipe.Task.IsCompleted}. Pipe listening: {listening.Task.IsCompleted}. Yields received: {yieldRequests}. Headless task: {headless.Status}. Desktop activated: {becameActive}.");
            Assert.True(await desktop);
            Assert.True(becameActive);
            Assert.True(attempts >= 2);
            Assert.True(yieldRequests >= 1);
            Assert.True(await headless.WaitAsync(timeout));
        }
        finally
        {
            openPipe.TrySetResult();
            await trayStop.CancelAsync();
            await headlessStop.CancelAsync();
            await headless.WaitAsync(timeout);
            if (desktop is not null) await desktop.WaitAsync(timeout);
        }
    }

    [Fact]
    public async Task TakeoverWaitsForAConfigureWriteAndTheOtherEngineWork()
    {
        var pipe = NewPipe();
        var mutex = NewMutex();
        var directory = Directory.CreateTempSubdirectory("evebc-handoff-");
        try
        {
            var path = Path.Combine(directory.FullName, "computer.json");
            using var oldSettings = new SettingsStore(path, watch: false, engineOwned: true);
            using var newSettings = new SettingsStore(path, watch: false, engineOwned: true);
            using var stop = new CancellationTokenSource();
            using var finishWrite = new ManualResetEventSlim();
            var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishFeature = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pipeDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var engine = new FakeEngine
            {
                Configure = _ => oldSettings.Update(c =>
                {
                    writing.TrySetResult();
                    finishWrite.Wait();
                    c.Radius = 9;
                })
            };
            async Task Serve(CancellationToken ct)
            {
                await EngineChannel.ServeAsync(pipe, engine, null, null, ct);
                pipeDrained.SetResult();
            }
            var owner = oldSettings.Ownership.RunAsync(mutex, Timeout.InfiniteTimeSpan, oldSettings.LoadForOwner, ct =>
            {
                Assert.True(oldSettings.TryStartEngineWork(_ => finishFeature.Task, NullLogger.Instance));
                return Serve(ct);
            }, stop.Token);
            var limit = TimeSpan.FromSeconds(30);
            var configure = EngineChannel.CallAsync(pipe, "configure", new JsonObject { ["patch"] = new JsonObject() }, limit, limit, default);
            try
            {
                await writing.Task.WaitAsync(limit);
                var stopping = stop.CancelAsync();
                Assert.False(await new EngineOwnership().RunAsync(mutex, TimeSpan.FromMilliseconds(100), () => { },
                    _ => Task.CompletedTask, default));

                finishWrite.Set();
                await stopping.WaitAsync(limit);
                await pipeDrained.Task.WaitAsync(limit);
                Assert.Equal(9, oldSettings.Current.Radius);
                Assert.False(await new EngineOwnership().RunAsync(mutex, TimeSpan.FromMilliseconds(100), () => { },
                    _ => Task.CompletedTask, default));
                finishFeature.SetResult();
                Assert.True(await owner.WaitAsync(limit));
                Assert.True(await newSettings.Ownership.RunAsync(mutex, limit, newSettings.LoadForOwner, _ =>
                {
                    newSettings.Update(c => c.Killfeed = false);
                    return Task.CompletedTask;
                }, default));
                using var saved = new SettingsStore(path, watch: false);
                Assert.Equal(9, saved.Current.Radius);
                Assert.False(saved.Current.Killfeed);
            }
            finally
            {
                finishWrite.Set();
                finishFeature.TrySetResult();
                await stop.CancelAsync();
                await owner.WaitAsync(limit);
                try { await configure; }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PassiveEngineCannotWriteItsStaleSettingsSnapshot()
    {
        var directory = Directory.CreateTempSubdirectory("evebc-passive-");
        try
        {
            var path = Path.Combine(directory.FullName, "computer.json");
            using var headless = new SettingsStore(path, watch: false, engineOwned: true);
            using var desktop = new SettingsStore(path, watch: false, engineOwned: true);
            Assert.True(await headless.Ownership.RunAsync(NewMutex(), Timeout.InfiniteTimeSpan, headless.LoadForOwner, _ =>
            {
                headless.Update(c => c.Radius = 10);
                Assert.NotEqual(10, desktop.Current.Radius);
                bool entered = false;
                Assert.Throws<EngineInactiveException>(() => desktop.Update(c =>
                {
                    entered = true;
                    c.Killfeed = !c.Killfeed;
                }));
                Assert.False(entered);
                using var saved = new SettingsStore(path, watch: false);
                Assert.Equal(10, saved.Current.Radius);
                Assert.Equal(headless.Current.Killfeed, saved.Current.Killfeed);
                return Task.CompletedTask;
            }, default));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task BoardSaveReturnsTheSameIdOverThePipeAndPersistsTheClient()
    {
        const long pilot = 42;
        var now = new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc);
        using var replay = new ReplayEngine(now, new());
        replay.Pilot.SetWho(new(pilot, "Demo Pilot", "", [], now));
        var fight = DebriefBuilder.Build("encounter", now.AddMinutes(-1), now, "Vexor", "Rens", null, null,
            [], [], true, "Jumped out", now) with { Encounter = new(pilot, 30002543, now.AddMinutes(-1)) };
        replay.Trust.Debriefs.Put(fight);
        var view = replay.Get<IBoardComputerView>();
        var pipe = NewPipe();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = EngineChannel.ServeAsync(pipe, view,
            (m, _) => ValueTask.FromResult<JsonNode?>(m == "hello" ? new JsonObject() : null), null, stop.Token);
        var client = new RemoteBoardComputer(pipe, startEngine: null);
        var draft = new BoardResultDraft("fight_debrief", pilot, fight.Id, "Align after first contact.", ["contact"], now, "fight:1");
        try
        {
            await EngineChannel.CallAsync(pipe, "hello", null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), stop.Token);
            await Assert.ThrowsAsync<ArgumentException>(() => client.BoardSaveAsync(draft with { PilotId = 99 }, "Codex", stop.Token));
            var id = await client.BoardSaveAsync(draft, "Codex", stop.Token);
            Assert.Equal(id, await client.BoardSaveAsync(draft, "Codex", stop.Token));
            var answer = Assert.Single(replay.Get<AssistantBoard>().Results(pilot, objectRef: fight.Id));
            Assert.Equal(id, answer.Result.Id);
            Assert.Equal("Codex", answer.Result.Actor);
            Assert.Equal("current", answer.State);

            var secondSession = new RemoteBoardComputer(pipe, startEngine: null);
            using var boardRead = JsonDocument.Parse(await ComputerTools.Computer(secondSession, "board",
                id: id.ToString(), characterId: pilot, ct: stop.Token));
            var item = Assert.Single(boardRead.RootElement.GetProperty("data").EnumerateArray());
            Assert.Equal(id, item.GetProperty("Result").GetProperty("Id").GetGuid());
            Assert.Equal("current", item.GetProperty("State").GetString());
            var denied = await ComputerTools.Computer(secondSession, "board", id: id.ToString(), characterId: 99, ct: stop.Token);
            Assert.Contains("not linked", denied);
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    [Fact]
    public async Task AssistantProposesAWatchOverThePipeForLocalArming()
    {
        const long pilot = 42;
        var now = new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc);
        using var replay = new ReplayEngine(now, new());
        replay.Pilot.SetWho(new(pilot, "Hauler", "", [], now));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Get<RouteFeature>().Apply(new(ReplayEngine.Okkamon, WatchOnly: true));
        var pipe = NewPipe();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = EngineChannel.ServeAsync(pipe, replay.Get<IBoardComputerView>(), null, null, stop.Token);
        var client = new RemoteBoardComputer(pipe, startEngine: null);
        try
        {
            var route = Assert.IsType<JsonElement>(await client.RouteAsync(null, stop.Token));
            Assert.Equal(pilot, route.GetProperty("pilot_id").GetInt64());
            var result = await WatchTools.Propose(client, pilot, route.GetProperty("trip_id").GetGuid(),
                "fresh_camp", 2, "both", ct: stop.Token);
            using var reply = JsonDocument.Parse(result);
            var watch = Assert.Single(replay.Get<AssistantWatches>().Views(pilot));
            Assert.Equal(watch.Id, reply.RootElement.GetProperty("Id").GetGuid());
            Assert.Equal("proposed", watch.State);
            Assert.Equal("Assistant", watch.Actor);
            Assert.Equal("Okkamon", watch.Destination);
            using var proposed = JsonDocument.Parse(await ComputerTools.Computer(client, "watches", characterId: pilot,
                tripId: watch.TripId, ct: stop.Token));
            Assert.Equal("proposed", proposed.RootElement.GetProperty("data")[0].GetProperty("State").GetString());
            Assert.False(proposed.RootElement.GetProperty("data")[0].GetProperty("armed").GetBoolean());
            replay.Get<AssistantWatches>().SetState(pilot, watch.Id, "proposed", "armed");
            using var armed = JsonDocument.Parse(await ComputerTools.Computer(client, "watches", characterId: pilot,
                id: watch.Id.ToString(), ct: stop.Token));
            Assert.Equal("waiting", armed.RootElement.GetProperty("data")[0].GetProperty("State").GetString());
            Assert.True(armed.RootElement.GetProperty("data")[0].GetProperty("armed").GetBoolean());
            using var receipts = JsonDocument.Parse(await ComputerTools.Computer(client, "receipts", characterId: pilot,
                id: watch.Id.ToString(), ct: stop.Token));
            Assert.Contains(receipts.RootElement.GetProperty("data").EnumerateArray(),
                r => r.GetProperty("Actor").GetString() == "Assistant" && r.GetProperty("Outcome").GetString() == "Proposed");
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    [Fact]
    public async Task LostWatchProposalReplyIsUncertainAfterTheProposalCommits()
    {
        const long pilot = 42;
        var now = new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc);
        using var replay = new ReplayEngine(now, new());
        replay.Pilot.SetWho(new(pilot, "Hauler", "", [], now));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(ReplayEngine.Okkamon, WatchOnly: true));
        var trip = route.Watch.Current!.TripId;
        var view = replay.Get<IBoardComputerView>();

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var engine = new FakeEngine
        {
            OnWatchPropose = async (draft, actor, ct) =>
            {
                var proposed = await view.WatchProposeAsync(draft, actor, ct);
                stop.Cancel();
                return proposed;
            }
        };
        var pipe = NewPipe();
        var server = EngineChannel.ServeAsync(pipe, engine, null, null, stop.Token);
        var client = new RemoteBoardComputer(pipe, startEngine: null);
        try
        {
            await Assert.ThrowsAsync<EngineOutcomeUncertainException>(() =>
                client.WatchProposeAsync(new(pilot, trip, "fresh_camp", 2, "both", null), "Assistant", default));
            Assert.Equal("proposed", Assert.Single(replay.Get<AssistantWatches>().Views(pilot)).State);
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    private async Task<(FakeEngine Engine, RemoteBoardComputer Client, CancellationTokenSource Stop, Task Server)> Start()
    {
        var pipe = NewPipe();
        var engine = new FakeEngine();
        var stop = new CancellationTokenSource();
        var server = EngineChannel.ServeAsync(pipe, engine,
            (m, _) => ValueTask.FromResult<JsonNode?>(m == "hello" ? new JsonObject { ["host"] = "desktop" } : null), null, stop.Token);
        // Wait until the server answers: on a busy machine the client could otherwise try before the pipe exists
        await EngineChannel.CallAsync(pipe, "hello", null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), default);
        return (engine, new RemoteBoardComputer(pipe, startEngine: null), stop, server);
    }

    [Fact]
    public async Task RoundTrip_ReadsTheEnginesState()
    {
        var (_, client, stop, _) = await Start();
        using var _s = stop;

        var status = JsonSerializer.Serialize(await client.StatusAsync(default));
        Assert.Equal("""{"running":true,"system":"Amamake","kills":12}""", status);

        var alerts = await client.RecentAsync(5, default);
        Assert.Equal(5, alerts.Count);
        Assert.Equal("alert 4", alerts[4].Text);
        Assert.Equal(DateTimeKind.Utc, alerts[0].Time.Kind);

        var pilot = await client.PilotAsync(default);
        Assert.Equal("Hek", pilot.System);
        Assert.True(pilot.InCombat);
        Assert.Equal(12_000_000, pilot.Session!.BountyIsk);
        Assert.Equal(12_000_000, pilot.Session.IskPerHour!.Value, 0);

        Assert.Equal(["briefing for 42"], await client.BriefingAsync(42, default));
    }

    [Fact]
    public async Task Say_CarriesWhenItWasRaised()
    {
        var (engine, client, stop, _) = await Start();
        using var _s = stop;
        var raised = DateTime.UtcNow.AddSeconds(-20);

        await client.SayAsync("Warning. Tackled.", 2, raised, default);

        var said = Assert.Single(engine.Said);
        Assert.Equal("Warning. Tackled.", said.Text);
        Assert.Equal(2, said.Priority);
        Assert.Equal(raised, said.At.ToUniversalTime(), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Configure_GoesThroughTheEnginesStore_AndTheDesktopKeepsItsFields()
    {
        var (engine, client, stop, _) = await Start();
        using var _s = stop;
        // The desktop set these; Claude never sends them
        engine.Settings.Update(c => { c.PushUrl = "https://ntfy.sh/secret-topic"; c.WebUi = true; c.Volume = 0.55; });

        var after = await client.ConfigureAsync(new JsonObject { ["Radius"] = 35, ["Killfeed"] = false }, default);

        Assert.Equal(30, after.Radius);                       // clamped by the one validation path
        Assert.False(after.Killfeed);
        Assert.Equal("(set)", after.PushUrl);                // secrets never leave the engine
        Assert.True(engine.Settings.Current.WebUi);          // desktop-only fields untouched
        Assert.Equal(0.55, engine.Settings.Current.Volume);
        Assert.Equal("https://ntfy.sh/secret-topic", engine.Settings.Current.PushUrl);
    }

    [Fact]
    public async Task Configure_RefusedKeysFailWhole_AsArgumentErrors()
    {
        var (engine, client, stop, _) = await Start();
        using var _s = stop;

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ConfigureAsync(new JsonObject { ["Radius"] = 9, ["PushUrl"] = "https://evil.example/x" }, default));

        Assert.Contains("PushUrl", ex.Message);
        Assert.Null(engine.Settings.Current.PushUrl);
        Assert.Equal(5, engine.Settings.Current.Radius);     // nothing applied
    }

    [Fact]
    public async Task RedList_AddAndRemoveApplyInsideTheEngine()
    {
        var (engine, client, stop, _) = await Start();
        using var _s = stop;
        engine.Settings.Update(c => c.RedList = ["Old Enemy"]);

        await client.ConfigureAsync(new JsonObject { ["_redlistAdd"] = new JsonArray("Bad Guy", "old enemy") }, default);
        var after = await client.ConfigureAsync(new JsonObject { ["_redlistRemove"] = new JsonArray("OLD ENEMY") }, default);

        Assert.Equal(["Bad Guy"], after.RedList);
    }

    [Fact]
    public async Task UnknownMethod_IsAnArgumentError()
    {
        var pipe = NewPipe();
        using var stop = new CancellationTokenSource();
        _ = EngineChannel.ServeAsync(pipe, new FakeEngine(), null, null, stop.Token);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            EngineChannel.CallAsync(pipe, "launch_missiles", null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), default));
    }

    [Fact]
    public async Task NoEngine_AndNothingToStart_SaysSo()
    {
        var client = new RemoteBoardComputer(NewPipe(), startEngine: null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.StatusAsync(default));
        Assert.Contains("not running", ex.Message);
    }

    [Fact]
    public async Task NoEngine_StartsOne_AndRetries()
    {
        var pipe = NewPipe();
        using var stop = new CancellationTokenSource();
        var starts = 0;
        var client = new RemoteBoardComputer(pipe, startEngine: () =>
        {
            Interlocked.Increment(ref starts);
            // The started engine host takes a moment to open the channel
            _ = Task.Run(async () =>
            {
                await Task.Delay(700);
                await EngineChannel.ServeAsync(pipe, new FakeEngine(), null, null, stop.Token);
            });
            return true;
        }, startWait: TimeSpan.FromSeconds(15));

        var settings = await client.ConfigureAsync(new JsonObject { ["Radius"] = 8 }, default);
        await client.RecentAsync(1, default);

        Assert.Equal(8, settings.Radius);
        Assert.Equal(1, starts);
        stop.Cancel();
    }

    [Fact]
    public async Task HostMethods_AnswerBeforeTheEngine()
    {
        var pipe = NewPipe();
        using var stop = new CancellationTokenSource();
        _ = EngineChannel.ServeAsync(pipe, new FakeEngine(),
            (m, _) => ValueTask.FromResult<JsonNode?>(m == "hello" ? new JsonObject { ["host"] = "computer" } : null), null, stop.Token);

        var hello = await EngineChannel.CallAsync(pipe, "hello", null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), default);

        Assert.Equal("computer", hello?["host"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DifferentDataFoldersAreRejectedBeforeDispatchOrFallback(bool differentRoot)
    {
        var folder = Path.GetTempPath();
        var expected = EngineScope.For(new DataPathOptions(Path.Combine(folder, "data")), new() { DataPath = Path.Combine(folder, "settings") });
        var actual = EngineScope.For(new DataPathOptions(Path.Combine(folder, differentRoot ? "other" : "data")),
            new() { DataPath = Path.Combine(folder, differentRoot ? "settings" : "other") });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe = NewPipe();
        var reached = 0;
        var engine = new FakeEngine { Configure = _ => { reached++; return new(); } };
        var server = EngineChannel.ServeAsync(pipe, engine, null, null, stop.Token, scope: expected);
        var starts = 0;
        var client = new RemoteBoardComputer(pipe, () => { starts++; return false; }) { Scope = actual };
        var valid = new RemoteBoardComputer(pipe, null) { Scope = expected };
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConfigureAsync(new(), stop.Token));
            Assert.Contains("different data folders", error.Message);
            Assert.Equal(0, reached);
            Assert.Equal(0, starts);
            await valid.ConfigureAsync(new(), stop.Token);
            Assert.Equal(1, reached);
        }
        finally
        {
            await stop.CancelAsync();
            await server;
        }
    }

#if WINDOWS
    [Fact]
    [Trait("Platform", "Windows")]
    public async Task LocalPipeUsesTheCurrentUserAclAndAcceptsALocalConnection()
    {
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        var name = NewPipe();
        using var server = EngineChannel.CreateLocalServer(name);
        var sid = typeof(System.Security.Principal.SecurityIdentifier);
        var acl = System.IO.Pipes.PipesAclExtensions.GetAccessControl(server);
        Assert.Equal(me.User, acl.GetOwner(sid));
        var rule = Assert.Single(acl.GetAccessRules(true, false, sid).OfType<System.IO.Pipes.PipeAccessRule>());
        Assert.Equal(me.User, rule.IdentityReference);
        Assert.True(rule.PipeAccessRights.HasFlag(System.IO.Pipes.PipeAccessRights.ReadWrite));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = server.WaitForConnectionAsync(stop.Token);
        using var client = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut);
        await client.ConnectAsync(stop.Token);
        await pending;
        Assert.True(server.IsConnected);
    }

#endif

    [Fact]
    public async Task SameUsersContenderTimesOutOnTheOwnershipMutex()
    {
        var name = NewMutex();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new EngineOwnership().RunAsync(name, Timeout.InfiniteTimeSpan, () => { }, async ct =>
        {
            active.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }, stop.Token);
        try
        {
            await active.Task.WaitAsync(stop.Token);
            Assert.False(await new EngineOwnership().RunAsync(name, TimeSpan.FromMilliseconds(100),
                () => Assert.Fail("Second owner initialized"), _ => Task.CompletedTask, stop.Token));
        }
        finally
        {
            await stop.CancelAsync();
            Assert.True(await owner);
        }
    }

#if WINDOWS
    [Fact]
    [Trait("Platform", "Windows")]
    public void PipeName_IsPerUser()
    {
        var name = EngineChannel.PipeName;
        Assert.StartsWith("EveBoardComputer-S-1-", name); // the Windows SID of the current user
        Assert.Equal($@"Global\{name}", EngineOwnership.MutexName);
    }
#endif
}
