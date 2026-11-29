using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

/// <summary>The engine channel: Claude's process (client) against an engine host (server) over a real named pipe.</summary>
public class EngineChannelTests
{
    /// <summary>An engine host stand-in: records calls, keeps real settings (a store without a file).</summary>
    private sealed class FakeEngine : IBoardComputerView
    {
        public readonly SettingsStore Settings = new(null);
        public readonly List<(string Text, int Priority, DateTime At)> Said = [];

        public Task<object> StatusAsync(CancellationToken ct) => Task.FromResult<object>(new { running = true, system = "Amamake", kills = 12 });
        public Task<List<Alert>> RecentAsync(int count, CancellationToken ct)
            => Task.FromResult(Enumerable.Range(0, count).Select(i => new Alert(new DateTime(2026, 11, 29, 12, 0, i, DateTimeKind.Utc), i % 3, "kill", $"alert {i}")).ToList());
        public Task<PilotNow> PilotAsync(CancellationToken ct) => Task.FromResult(new PilotNow("Demo Pilot", "InSpace", "Hek", null, false, true,
            new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc),
            new PilotSession.Report(new DateTime(2026, 11, 29, 11, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc), "Hek", 12_000_000, 4, 500, 900, "Guristas", 3, 0, 40)));
        public Task<List<string>> BriefingAsync(long? characterId, CancellationToken ct) => Task.FromResult(new List<string> { $"briefing for {characterId}" });
        public Task<object> FightAsync(CancellationToken ct) => Task.FromResult<object>(new { active = false });
        public Task<object> ThreatsAsync(CancellationToken ct) => Task.FromResult<object>(new { camps = Array.Empty<object>() });
        public Task<object> VoicesAsync(CancellationToken ct) => Task.FromResult<object>(new { engine = "windows" });
        public Task SayAsync(string text, int priority, DateTime raisedAt, CancellationToken ct)
        {
            lock (Said) Said.Add((text, priority, raisedAt));
            return Task.CompletedTask;
        }
        public Task<ComputerConfig> ConfigAsync(CancellationToken ct) => Task.FromResult(SettingsStore.Redacted(Settings.Current));
        public Task<ComputerConfig> ConfigureAsync(JsonObject patch, CancellationToken ct)
            => Task.FromResult(SettingsStore.Redacted(Settings.Apply(patch, SettingsScope.Claude, strict: true)));
        public Task FightAnchorAsync(double? shield, double? armor, double? hull, string source, CancellationToken ct) => Task.CompletedTask;
        public Task FightRepairerAsync(bool running, CancellationToken ct) => Task.CompletedTask;
        public Task FightMissionAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct) => Task.CompletedTask;
        public readonly List<RouteRequest?> Routes = [];
        public Task<object> RouteAsync(RouteRequest? request, CancellationToken ct)
        {
            lock (Routes) Routes.Add(request);
            return Task.FromResult<object>(new { route = new { destination = "Amamake", jumps_left = 4 } });
        }
        public Task<object> IntelAsync(CancellationToken ct) => Task.FromResult<object>(new { mean = 0.6 });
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

    private static string NewPipe() => $"EveBoardComputer-test-{Guid.NewGuid():N}";

    private static async Task<(FakeEngine Engine, RemoteBoardComputer Client, CancellationTokenSource Stop, Task Server)> Start()
    {
        var pipe = NewPipe();
        var engine = new FakeEngine();
        var stop = new CancellationTokenSource();
        var server = EngineChannel.ServeAsync(pipe, engine, m => m == "hello" ? new JsonObject { ["host"] = "tray" } : null, null, stop.Token);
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
    public async Task Configure_GoesThroughTheEnginesStore_AndTheTrayKeepsItsFields()
    {
        var (engine, client, stop, _) = await Start();
        using var _s = stop;
        // The tray set these; Claude never sends them
        engine.Settings.Update(c => { c.PushUrl = "https://ntfy.sh/secret-topic"; c.WebUi = true; c.Radius = 8; });

        var after = await client.ConfigureAsync(new JsonObject { ["Volume"] = 5.0, ["Killfeed"] = false }, default);

        Assert.Equal(1.0, after.Volume);                     // clamped by the one validation path
        Assert.False(after.Killfeed);
        Assert.Equal("(set)", after.PushUrl);                // secrets never leave the engine
        Assert.True(engine.Settings.Current.WebUi);          // tray-only fields untouched
        Assert.Equal(8, engine.Settings.Current.Radius);
        Assert.Equal("https://ntfy.sh/secret-topic", engine.Settings.Current.PushUrl);
    }

    [Fact]
    public async Task Configure_RefusedKeysFailWhole_AsArgumentErrors()
    {
        var (engine, client, stop, _) = await Start();
        using var _s = stop;

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            client.ConfigureAsync(new JsonObject { ["Volume"] = 0.3, ["PushUrl"] = "https://evil.example/x" }, default));

        Assert.Contains("PushUrl", ex.Message);
        Assert.Null(engine.Settings.Current.PushUrl);
        Assert.Equal(0.8, engine.Settings.Current.Volume);   // nothing applied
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

        var alerts = await client.RecentAsync(2, default);
        await client.RecentAsync(1, default);

        Assert.Equal(2, alerts.Count);
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task HostMethods_AnswerBeforeTheEngine()
    {
        var pipe = NewPipe();
        using var stop = new CancellationTokenSource();
        _ = EngineChannel.ServeAsync(pipe, new FakeEngine(), m => m == "hello" ? new JsonObject { ["host"] = "computer" } : null, null, stop.Token);

        var hello = await EngineChannel.CallAsync(pipe, "hello", null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), default);

        Assert.Equal("computer", hello?["host"]?.GetValue<string>());
    }

    [Fact]
    public void PipeName_IsPerUser()
    {
        var name = EngineChannel.PipeName;
        Assert.StartsWith("EveBoardComputer-S-1-", name); // the Windows SID of the current user
    }
}
