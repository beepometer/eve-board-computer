using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// The engine channel: how Claude's MCP process reaches the board computer running in the tray
/// (or --computer). A named pipe per Windows user (<c>\\.\pipe\EveBoardComputer-&lt;SID&gt;</c>), created
/// with <see cref="PipeOptions.CurrentUserOnly"/> on both ends: only this user's processes can open it,
/// and the client only talks to a pipe this user owns. One request per connection, one line of JSON
/// each way: <c>{"m":"status","p":{…}}</c> → <c>{"ok":true,"r":…}</c> or <c>{"ok":false,"kind":"argument","error":"…"}</c>.
/// </summary>
public static class EngineChannel
{
    public const int Protocol = 1;

    /// <summary>Requests, responses and results on the wire (nulls left out, names as in the C# types).</summary>
    internal static readonly JsonSerializerOptions Wire = new(Services.CompactJson.Options);

    private const int MaxLine = 1 << 20;

    public static string PipeName
    {
        get
        {
            var sid = OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().User?.Value : null;
            return $"EveBoardComputer-{sid ?? Environment.UserName}";
        }
    }

    // ---- server ----

    /// <summary>
    /// Only this Windows user may open the pipe, and the user (not the Administrators group, which an
    /// elevated process would make the default owner) owns it: the client's current-user check then
    /// passes whether the tray or Claude runs elevated or not.
    /// </summary>
    private static PipeSecurity UserOnlySecurity()
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        return security;
    }

    /// <summary>Answer requests on <paramref name="pipeName"/> until cancelled.</summary>
    /// <param name="extra">Host-level methods (hello, yield); return null when the method is not one of them.</param>
    public static async Task ServeAsync(string pipeName, IBoardComputerView view, Func<string, JsonNode?>? extra, ILogger? logger, CancellationToken stop)
    {
        const int maxHandlers = 8;
        var handlers = new List<Task>(maxHandlers);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (handlers.Count == maxHandlers)
                    await Task.WhenAny(handlers).WaitAsync(stop);
                handlers.RemoveAll(task => task.IsCompletedSuccessfully);
                stop.ThrowIfCancellationRequested();
                var server = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, UserOnlySecurity());
                try { await server.WaitForConnectionAsync(stop); }
                catch
                {
                    await server.DisposeAsync();
                    throw;
                }
                // A synchronous command can block its own handler while other connections are served.
                handlers.Add(Task.Run(() => RunHandlerAsync(server, view, extra, logger, stop)));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(handlers); }
    }

    private static async Task RunHandlerAsync(Stream server, IBoardComputerView view, Func<string, JsonNode?>? extra,
        ILogger? logger, CancellationToken stop)
    {
        try
        {
            await using (server)
            {
                stop.ThrowIfCancellationRequested();
                await HandleAsync(server, view, extra, logger, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { logger?.LogWarning(ex, "Engine channel handler failed"); }
    }

    private static async Task HandleAsync(Stream pipe, IBoardComputerView view, Func<string, JsonNode?>? extra, ILogger? logger, CancellationToken stop)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        JsonObject response;
        try
        {
            var line = await ReadLineAsync(pipe, cts.Token);
            var request = JsonNode.Parse(line ?? "") as JsonObject ?? throw new ArgumentException("request must be a JSON object");
            var method = request["m"]?.GetValue<string>() ?? throw new ArgumentException("no method");
            var p = request["p"] as JsonObject ?? [];
            cts.Token.ThrowIfCancellationRequested();
            var result = extra?.Invoke(method) ?? await DispatchAsync(view, method, p, cts.Token);
            response = new JsonObject { ["ok"] = true, ["r"] = result };
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException or InvalidOperationException && ex is not ObjectDisposedException)
        {
            response = new JsonObject { ["ok"] = false, ["kind"] = ex is InvalidOperationException ? "error" : "argument", ["error"] = ex.Message };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Engine channel request failed");
            response = new JsonObject { ["ok"] = false, ["kind"] = "error", ["error"] = ex.Message };
        }
        try
        {
            var bytes = Encoding.UTF8.GetBytes(response.ToJsonString(Wire) + "\n");
            await pipe.WriteAsync(bytes, cts.Token);
            await pipe.FlushAsync(cts.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // the caller went away
        }
    }

    private static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Wire);

    private static async Task<JsonNode?> DispatchAsync(IBoardComputerView view, string method, JsonObject p, CancellationToken ct)
    {
        T? Get<T>(string name) => p[name] is { } n ? n.Deserialize<T>(Wire) : default;
        switch (method)
        {
            case "status": return ToNode(await view.StatusAsync(ct));
            case "alerts": return ToNode(await view.RecentAsync(Get<int?>("count") ?? 20, ct));
            case "pilot": return ToNode(await view.PilotAsync(ct));
            case "briefing": return ToNode(await view.BriefingAsync(Get<long?>("characterId"), ct));
            case "fight": return ToNode(await view.FightAsync(ct));
            case "threats": return ToNode(await view.ThreatsAsync(ct));
            case "voices": return ToNode(await view.VoicesAsync(ct));
            case "config": return ToNode(await view.ConfigAsync(ct));
            case "configure":
                return ToNode(await view.ConfigureAsync(p["patch"] as JsonObject ?? throw new ArgumentException("configure needs a patch"), ct));
            case "say":
                var text = Get<string>("text");
                if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("say needs text.");
                await view.SayAsync(text.Length > 500 ? text[..500] : text, Get<int?>("priority") ?? 1, Get<DateTime?>("at") ?? DateTime.UtcNow, ct);
                return true;
            case "fight_anchor":
                await view.FightAnchorAsync(Get<double?>("shield"), Get<double?>("armor"), Get<double?>("hull"), Get<string>("source") ?? "Claude", ct);
                return true;
            case "fight_repairer":
                await view.FightRepairerAsync(Get<bool>("on"), ct);
                return true;
            case "trust":
                return ToNode(await view.TrustAsync(Get<string>("part") ?? "all", Get<int?>("count") ?? 10, ct));
            case "fight_mission":
                await view.FightMissionAsync(Get<string>("title") ?? "", Get<List<FightState.MissionWave>>("waves"), ct);
                return true;
            case "route":
                return ToNode(await view.RouteAsync(Get<RouteRequest>("request"), ct));
            case "intel": return ToNode(await view.IntelAsync(ct));
            default:
                throw new ArgumentException($"unknown method '{method}' (the engine host may be an older version)");
        }
    }

    private static async Task<string?> ReadLineAsync(Stream pipe, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var n = await pipe.ReadAsync(chunk, ct);
            if (n == 0) break;
            var end = Array.IndexOf(chunk, (byte)'\n', 0, n);
            buffer.Write(chunk, 0, end >= 0 ? end : n);
            if (end >= 0) break;
            if (buffer.Length > MaxLine) throw new ArgumentException("message too long");
        }
        return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    // ---- client ----

    /// <summary>One request to the engine host. Throws <see cref="TimeoutException"/> or <see cref="IOException"/> when none answers.</summary>
    internal static async Task<JsonNode?> CallAsync(string pipeName, string method, JsonObject? p, TimeSpan connectTimeout, TimeSpan callTimeout, CancellationToken ct)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(connectTimeout);
            try { await pipe.ConnectAsync(connect.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("no engine host answered"); }
        }
        // Talk only to a pipe this user created (another user could squat the name): owned by our user
        // account, or by our own default owner (the Administrators group when this process is elevated).
        // .NET's CurrentUserOnly checks only the latter, which fails across elevation levels.
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        using (var me = WindowsIdentity.GetCurrent())
            if (owner is null || (owner != me.User && owner != me.Owner))
                throw new UnauthorizedAccessException("The engine channel is not owned by this Windows user.");
        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
        call.CancelAfter(callTimeout);
        var request = new JsonObject { ["v"] = Protocol, ["m"] = method, ["p"] = p ?? [] };
        try
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString(Wire) + "\n"), call.Token);
            await pipe.FlushAsync(call.Token);
            var line = await ReadLineAsync(pipe, call.Token) ?? throw new IOException("the engine host closed the channel");
            var response = JsonNode.Parse(line) as JsonObject ?? throw new IOException("unreadable answer from the engine host");
            if (response["ok"]?.GetValue<bool>() == true)
                return response["r"];
            var error = response["error"]?.GetValue<string>() ?? "the board computer refused the request";
            throw response["kind"]?.GetValue<string>() == "argument" ? new ArgumentException(error) : new InvalidOperationException(error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("The board computer did not answer in time.");
        }
    }
}

/// <summary>
/// The board computer as Claude's MCP process sees it: every call goes to the engine host over the
/// engine channel. When none answers, it starts <c>eve-board-computer.exe --computer --on-demand</c>
/// (detached, at most once a minute) and retries, so Claude-only users keep working. It never runs the engine itself.
/// </summary>
public sealed class RemoteBoardComputer : IBoardComputerView
{
    private readonly string _pipe;
    private readonly Func<bool>? _startEngine;
    private readonly ILogger? _logger;
    private readonly TimeSpan _startWait;
    private readonly object _spawnLock = new();
    private DateTime _spawnedAt = DateTime.MinValue;

    /// <param name="startEngine">Starts an engine host; null never starts one (tests).</param>
    public RemoteBoardComputer(string pipeName, Func<bool>? startEngine, ILogger? logger = null, TimeSpan? startWait = null)
    {
        _pipe = pipeName;
        _startEngine = startEngine;
        _logger = logger;
        _startWait = startWait ?? TimeSpan.FromSeconds(20);
    }

    /// <summary>Start the engine host next to this executable, detached from Claude's pipes.</summary>
    public static bool StartEngineProcess(DataPathOptions paths, ComputerOptions options)
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !Path.GetFileNameWithoutExtension(exe).Equals("eve-board-computer", StringComparison.OrdinalIgnoreCase))
            return false;
        // Shell execute: the child inherits no handles, so it never holds Claude's stdin/stdout open
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add("--computer");
        start.ArgumentList.Add("--on-demand");
        start.ArgumentList.Add($"--DataPath={paths.Root}");
        start.ArgumentList.Add($"--Computer:DataPath={options.Folder}");
        using var p = Process.Start(start);
        return p is not null;
    }

    internal async Task<JsonNode?> CallAsync(string method, JsonObject? p, CancellationToken ct, TimeSpan? callTimeout = null)
    {
        var timeout = callTimeout ?? TimeSpan.FromSeconds(15);
        try
        {
            // 2 s: a busy engine host may take a moment to accept, and a wrong "not running" would start a second host
            return await EngineChannel.CallAsync(_pipe, method, p, TimeSpan.FromSeconds(2), timeout, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            if (!TryStartEngine())
                throw new InvalidOperationException("The board computer is not running. Start EVE Board Computer (the tray app) and try again.");
        }
        // Started (or starting): give it time to take the engine role and open the channel
        var until = DateTime.UtcNow + _startWait;
        while (true)
        {
            try
            {
                return await EngineChannel.CallAsync(_pipe, method, p, TimeSpan.FromSeconds(1), timeout, ct);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException && DateTime.UtcNow < until)
            {
                await Task.Delay(400, ct);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                throw new InvalidOperationException("The board computer did not start in time (an older tray version may be running; restart it).");
            }
        }
    }

    private bool TryStartEngine()
    {
        if (_startEngine is null) return false;
        lock (_spawnLock)
        {
            if (DateTime.UtcNow - _spawnedAt < TimeSpan.FromMinutes(1)) return true; // already starting
            _spawnedAt = DateTime.UtcNow;
        }
        try
        {
            var started = _startEngine();
            if (started) _logger?.LogInformation("No board computer answered; started one (--computer)");
            return started;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            _logger?.LogWarning(ex, "Could not start the board computer");
            return false;
        }
    }

    private async Task<T> GetAsync<T>(string method, JsonObject? p, CancellationToken ct, TimeSpan? timeout = null)
        => (await CallAsync(method, p, ct, timeout)).Deserialize<T>(EngineChannel.Wire)
           ?? throw new InvalidOperationException($"The board computer sent no {method}.");

    // Free-form snapshots stay JSON: they are serialized again unchanged
    private async Task<object> RawAsync(string method, CancellationToken ct)
        => (await CallAsync(method, null, ct))?.Deserialize<JsonElement>() ?? (object)new { };

    public Task<object> StatusAsync(CancellationToken ct) => RawAsync("status", ct);
    public Task<List<Alert>> RecentAsync(int count, CancellationToken ct) => GetAsync<List<Alert>>("alerts", new JsonObject { ["count"] = count }, ct);
    public Task<PilotNow> PilotAsync(CancellationToken ct) => GetAsync<PilotNow>("pilot", null, ct);
    public Task<List<string>> BriefingAsync(long? characterId, CancellationToken ct)
        => GetAsync<List<string>>("briefing", new JsonObject { ["characterId"] = characterId }, ct, TimeSpan.FromSeconds(55));
    public Task<object> FightAsync(CancellationToken ct) => RawAsync("fight", ct);
    public Task<object> ThreatsAsync(CancellationToken ct) => RawAsync("threats", ct);
    public Task<object> VoicesAsync(CancellationToken ct) => RawAsync("voices", ct);

    public Task SayAsync(string text, int priority, DateTime raisedAt, CancellationToken ct)
        => CallAsync("say", new JsonObject { ["text"] = text, ["priority"] = priority, ["at"] = raisedAt.ToUniversalTime() }, ct);

    public Task<ComputerConfig> ConfigAsync(CancellationToken ct) => GetAsync<ComputerConfig>("config", null, ct);
    public Task<ComputerConfig> ConfigureAsync(JsonObject patch, CancellationToken ct)
        => GetAsync<ComputerConfig>("configure", new JsonObject { ["patch"] = patch.DeepClone() }, ct);

    public Task FightAnchorAsync(double? shield, double? armor, double? hull, string source, CancellationToken ct)
        => CallAsync("fight_anchor", new JsonObject { ["shield"] = shield, ["armor"] = armor, ["hull"] = hull, ["source"] = source }, ct);
    public Task FightRepairerAsync(bool running, CancellationToken ct) => CallAsync("fight_repairer", new JsonObject { ["on"] = running }, ct);
    public async Task<object> TrustAsync(string part, int count, CancellationToken ct)
        => (await CallAsync("trust", new JsonObject { ["part"] = part, ["count"] = count }, ct))?.Deserialize<JsonElement>() ?? (object)new { };
    public Task FightMissionAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct)
        => CallAsync("fight_mission", new JsonObject { ["title"] = title, ["waves"] = JsonSerializer.SerializeToNode(waves, EngineChannel.Wire) }, ct);

    public async Task<object> RouteAsync(RouteRequest? request, CancellationToken ct)
        => (await CallAsync("route", new JsonObject { ["request"] = JsonSerializer.SerializeToNode(request, EngineChannel.Wire) }, ct))?.Deserialize<JsonElement>()
           ?? (object)new { };

    public Task<object> IntelAsync(CancellationToken ct) => RawAsync("intel", ct);
}

/// <summary>
/// The engine host side of the channel: opens the pipe once this process holds the engine mutex
/// (a passive instance never answers), and lets the tray take over from an on-demand --computer.
/// </summary>
public sealed class EngineChannelServer(BoardComputer computer, IBoardComputerView view, ComputerOptions options,
    IHostApplicationLifetime lifetime, ILogger<EngineChannelServer> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stop) => computer.RunChannelAsync(ServeAsync, stop);

    private async Task ServeAsync(CancellationToken stop)
    {
        logger.LogInformation("Engine channel open ({Host})", options.Host);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await EngineChannel.ServeAsync(EngineChannel.PipeName, view, Extra, logger, stop);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Engine channel failed; reopening in 5 s");
                await Task.Delay(TimeSpan.FromSeconds(5), stop);
            }
        }
    }

    private JsonNode? Extra(string method)
    {
        switch (method)
        {
            case "hello":
                return new JsonObject { ["protocol"] = EngineChannel.Protocol, ["host"] = options.Host, ["pid"] = Environment.ProcessId, ["active"] = computer.Summary.Active };
            case "yield":
                // The tray always wins: a headless engine steps aside when the tray starts
                if (options.Host == "tray") return new JsonObject { ["yielding"] = false };
                logger.LogInformation("The tray is starting: handing the engine over");
                // Stop on another thread: host shutdown waits for this handler to finish.
                _ = Task.Run(lifetime.StopApplication);
                return new JsonObject { ["yielding"] = true };
            default:
                return null;
        }
    }

    /// <summary>Tray start: ask a running headless engine (--computer) to hand over. Quick and best effort.</summary>
    public static bool AskHeadlessEngineToYield()
    {
        try
        {
            var hello = EngineChannel.CallAsync(EngineChannel.PipeName, "hello", null, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(3), CancellationToken.None)
                .GetAwaiter().GetResult();
            if (hello?["host"]?.GetValue<string>() != "computer") return false;
            var answer = EngineChannel.CallAsync(EngineChannel.PipeName, "yield", null, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(3), CancellationToken.None)
                .GetAwaiter().GetResult();
            return answer?["yielding"]?.GetValue<bool>() == true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
