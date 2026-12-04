using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
#if WINDOWS
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
#else
using System.Net.Sockets;
using System.Reflection;
#endif

namespace EveBoardComputer.Computer;

/// <summary>
/// The engine channel: how the MCP process reaches the board computer running in the desktop
/// (or --computer). A local pipe restricted to the current user. The client checks peer ownership and
/// the server checks the configured data folders before dispatch. One request per connection, one line of JSON
/// each way: <c>{"m":"status","p":{…}}</c> → <c>{"ok":true,"r":…}</c> or <c>{"ok":false,"kind":"argument","error":"…"}</c>.
/// </summary>
public static class EngineChannel
{
    public const int Protocol = 5;

    /// <summary>Requests, responses and results on the wire (nulls left out, names as in the C# types).</summary>
    internal static readonly JsonSerializerOptions Wire = new(Services.CompactJson.Options);

    private const int MaxLine = 1 << 20;
    internal const string PairPhoneMethod = "pair_phone";

    public static string PipeName
    {
        get
        {
#if WINDOWS
            using var identity = WindowsIdentity.GetCurrent();
            return $"EveBoardComputer-{identity.User?.Value ?? Environment.UserName}";
#else
            var path = Path.Combine(DataPathOptions.UserRoot, "ipc", "e.sock");
            try { _ = new UnixDomainSocketEndPoint(path); }
            catch (ArgumentException ex)
            {
                throw new IOException($"Engine socket path is too long. Use a shorter macOS home directory. Path: {path}", ex);
            }
            return path;
#endif
        }
    }

    // ---- server ----

#if WINDOWS
    /// <summary>
    /// Only this Windows user may open the pipe, and the user (not the Administrators group, which an
    /// elevated process would make the default owner) owns it: the client's current-user check then
    /// passes whether the desktop or the MCP process runs elevated or not.
    /// </summary>
    private static PipeSecurity UserOnlySecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    // Reject remote pipe connections at the transport. A local Windows process can be running
    // under a network logon token (for example, under Windows OpenSSH).
    internal static NamedPipeServerStream CreateLocalServer(string pipeName)
    {
        const uint duplex = 0x00000003;
        const uint overlapped = 0x40000000;
        const uint rejectRemoteClients = 0x00000008;
        const uint unlimitedInstances = 255;
        var descriptor = GCHandle.Alloc(UserOnlySecurity().GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
        SafePipeHandle handle;
        int lastError;
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = descriptor.AddrOfPinnedObject()
            };
            handle = CreateNamedPipe($@"\\.\pipe\{pipeName}", duplex | overlapped, rejectRemoteClients,
                unlimitedInstances, 0, 0, 0, ref attributes);
            lastError = Marshal.GetLastPInvokeError();
        }
        finally { descriptor.Free(); }
        if (handle.IsInvalid)
        {
            var error = new Win32Exception(lastError);
            handle.Dispose();
            throw new IOException("Could not create the local engine pipe.", error);
        }
        try { return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle); }
        catch { handle.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes securityAttributes);

#else
    internal static NamedPipeServerStream CreateLocalServer(string pipeName)
        => new(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#endif

    /// <summary>Answer requests on <paramref name="pipeName"/> until cancelled.</summary>
    /// <param name="extra">Host-level methods. Return null to dispatch to the board computer view.</param>
    internal static async Task ServeAsync(string pipeName, IBoardComputerView view, Func<string, CancellationToken, ValueTask<JsonNode?>>? extra,
        ILogger? logger, CancellationToken stop, Action<string>? handled = null, EngineScope? scope = null)
    {
        const int maxHandlers = 8;
        var handlers = new List<Task>(maxHandlers);
#if !WINDOWS
        DataPathOptions.EnsurePrivateRoot(Path.GetDirectoryName(pipeName)!);
        // Keep the shared Unix listener bound even when every request completes between accepts.
        using var listener = CreateLocalServer(pipeName);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(pipeName, DataPathOptions.PrivateFileMode);
#endif
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (handlers.Count == maxHandlers)
                    await Task.WhenAny(handlers).WaitAsync(stop);
                handlers.RemoveAll(task => task.IsCompletedSuccessfully);
                stop.ThrowIfCancellationRequested();
                var server = CreateLocalServer(pipeName);
                try { await server.WaitForConnectionAsync(stop); }
                catch
                {
                    await server.DisposeAsync();
                    throw;
                }
                // A synchronous command can block its own handler while other connections are served.
                handlers.Add(Task.Run(() => RunHandlerAsync(server, view, extra, logger, stop, handled, scope)));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(handlers); }
    }

    private static async Task RunHandlerAsync(Stream server, IBoardComputerView view, Func<string, CancellationToken, ValueTask<JsonNode?>>? extra,
        ILogger? logger, CancellationToken stop, Action<string>? handled, EngineScope? scope)
    {
        try
        {
            await using (server)
            {
                stop.ThrowIfCancellationRequested();
                await HandleAsync(server, view, extra, logger, stop, handled, scope);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { logger?.LogWarning(ex, "Engine channel handler failed"); }
    }

    private static async Task HandleAsync(Stream pipe, IBoardComputerView view, Func<string, CancellationToken, ValueTask<JsonNode?>>? extra,
        ILogger? logger, CancellationToken stop, Action<string>? handled, EngineScope? scope)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        JsonObject response;
        string? completed = null;
        try
        {
            var line = await ReadLineAsync(pipe, cts.Token);
            var request = JsonNode.Parse(line ?? "") as JsonObject ?? throw new ArgumentException("request must be a JSON object");
            if (request["v"]?.GetValue<int>() != Protocol)
                throw new InvalidOperationException("Engine channel version mismatch. Restart EVE Board Computer.");
            if (scope is not null && !scope.Matches(request["scope"]?.Deserialize<EngineScope>(Wire)))
                throw new InvalidOperationException("The board computer is using different data folders.");
            var method = request["m"]?.GetValue<string>() ?? throw new ArgumentException("no method");
            var p = request["p"] as JsonObject ?? [];
            cts.Token.ThrowIfCancellationRequested();
            var local = extra is null ? null : await extra(method, cts.Token);
            var result = local ?? await DispatchAsync(view, method, p, cts.Token);
            response = new JsonObject { ["ok"] = true, ["r"] = result };
            completed = method;
        }
        catch (EngineCharacterMismatchException ex)
        {
            response = new JsonObject { ["ok"] = false, ["kind"] = "character", ["error"] = ex.Message };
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
        finally
        {
            if (completed is not null) handled?.Invoke(completed);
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
            case "pilot_state": return ToNode(await view.PilotAsync(ct, Get<long?>("characterId")));
            case "briefing": return ToNode(await view.BriefingAsync(Get<long?>("characterId"), ct));
            case "fight": return ToNode(await view.FightAsync(ct));
            case "threats": return ToNode(await view.ThreatsAsync(ct));
            case "config": return ToNode(await view.ConfigAsync(ct));
            case "configure":
                return ToNode(await view.ConfigureAsync(p["patch"] as JsonObject ?? throw new ArgumentException("configure needs a patch"), ct, Get<string>("actor") ?? "Assistant"));
            case "say":
                var text = Get<string>("text");
                if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("say needs text.");
                await view.SayAsync(text.Length > 500 ? text[..500] : text, Get<int?>("priority") ?? 1, Get<DateTime?>("at") ?? DateTime.UtcNow, ct);
                return true;
            case "fight_anchor":
                await view.FightAnchorAsync(Get<double?>("shield"), Get<double?>("armor"), Get<double?>("hull"), Get<string>("source") ?? "MCP", ct);
                return true;
            case "trust":
                return ToNode(await view.TrustAsync(Get<string>("part") ?? "all", Get<int?>("count") ?? 10, ct));
            case "flight_mission":
                await view.FightMissionAsync(Get<string>("title") ?? "", Get<List<FightState.MissionWave>>("waves"), ct, Get<long?>("characterId"));
                return true;
            case "route_watch":
                return ToNode(await view.RouteAsync(Get<RouteRequest>("request"), ct, Get<long?>("characterId")));
            case "intel": return ToNode(await view.IntelAsync(ct));
            case "assistant_read":
                return ToNode(await view.AssistantReadAsync(Get<string>("action") ?? "", Get<long>("pilotId"),
                    Get<string>("kind"), Get<string>("objectRef"), Get<string>("id"), Get<Guid?>("tripId"),
                    Get<int>("count"), ct));
            case "board_save":
                return ToNode(await view.BoardSaveAsync(Get<BoardResultDraft>("draft") ?? throw new ArgumentException("A board result is required."),
                    Get<string>("actor") ?? "Assistant", ct));
            case "watch_propose":
                return ToNode(await view.WatchProposeAsync(Get<WatchRuleDraft>("draft") ?? throw new ArgumentException("A watch rule is required."),
                    Get<string>("actor") ?? "Assistant", ct));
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

    /// <summary>One request to the engine host, with connection failures distinguished from lost replies.</summary>
    internal static async Task<JsonNode?> CallAsync(string pipeName, string method, JsonObject? p, TimeSpan connectTimeout, TimeSpan callTimeout, CancellationToken ct, EngineScope? scope = null)
    {
        var options = PipeOptions.Asynchronous;
#if !WINDOWS
        options |= PipeOptions.CurrentUserOnly;
#endif
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, options);
        // The pipe wait enforces the deadline even when a thread-pool timer is delayed.
        try { await pipe.ConnectAsync(checked((int)connectTimeout.TotalMilliseconds), ct); }
        catch (Exception ex) when (ex is TimeoutException or IOException) { throw new EngineConnectionException(ex); }
#if WINDOWS
        // Talk only to a pipe this user created (another user could squat the name): owned by our user
        // account, or by our own default owner (the Administrators group when this process is elevated).
        // .NET's CurrentUserOnly checks only the latter, which fails across elevation levels.
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        using (var me = WindowsIdentity.GetCurrent())
            if (owner is null || (owner != me.User && owner != me.Owner))
                throw new UnauthorizedAccessException("The engine channel is not owned by this Windows user.");
#endif
        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
        call.CancelAfter(callTimeout);
        var request = new JsonObject
        {
            ["v"] = Protocol, ["m"] = method, ["p"] = p?.DeepClone() ?? new JsonObject(),
            ["scope"] = ToNode(scope)
        };
        var bytes = Encoding.UTF8.GetBytes(request.ToJsonString(Wire) + "\n");
        var mutates = method is "board_save" or "watch_propose" or "configure" or "say" or "fight_anchor" or "flight_mission" or "yield" or PairPhoneMethod
            || method == "route_watch" && p?["request"] is not null;
        JsonObject response;
        bool ok;
        call.Token.ThrowIfCancellationRequested();
        try
        {
            await pipe.WriteAsync(bytes, call.Token);
            await pipe.FlushAsync(call.Token);
            var line = await ReadLineAsync(pipe, call.Token) ?? throw new IOException("the engine host closed the channel");
            response = JsonNode.Parse(line) as JsonObject ?? throw new IOException("unreadable answer from the engine host");
            if (response["ok"] is not JsonValue status || !status.TryGetValue(out ok))
                throw new IOException("unreadable answer from the engine host");
        }
        catch (Exception ex) when (mutates && ex is IOException or TimeoutException or OperationCanceledException or JsonException or ArgumentException)
        {
            throw new EngineOutcomeUncertainException(ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("The board computer did not answer in time.");
        }
        if (ok) return response["r"];
        var error = response["error"]?.GetValue<string>() ?? "The board computer refused the request.";
        throw response["kind"]?.GetValue<string>() switch
        {
            "argument" => new ArgumentException(error),
            "character" => new EngineCharacterMismatchException(error),
            _ => new InvalidOperationException(error)
        };
    }
}

internal sealed record EngineScope(string DataRoot, string SettingsFolder)
{
    internal static EngineScope For(DataPathOptions paths, ComputerOptions options)
        => ForFolder(paths, options.Folder);

    internal static EngineScope ForFolder(DataPathOptions paths, string folder)
        => new(Normalize(paths.Root), Normalize(folder));

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal bool Matches(EngineScope? other)
        => other is not null && DataPathOptions.PathComparer.Equals(DataRoot, other.DataRoot)
           && DataPathOptions.PathComparer.Equals(SettingsFolder, other.SettingsFolder);
}

internal sealed class EngineConnectionException(Exception cause) : IOException("Could not connect to the engine.", cause) { }

/// <summary>The engine may have applied a command whose reply was lost.</summary>
public sealed class EngineOutcomeUncertainException(Exception cause)
    : InvalidOperationException("Engine outcome uncertain. Check its state before retrying.", cause) { }

/// <summary>
/// The board computer as the MCP process sees it: every call goes to the engine host over the
/// engine channel. When none answers, it starts the application with <c>--computer --on-demand</c>
/// (detached, at most once a minute) and retries, so MCP clients work with the desktop closed. It never runs the engine itself.
/// </summary>
public sealed class RemoteBoardComputer : IBoardComputerView
{
    private readonly string _pipe;
    private readonly Func<bool>? _startEngine;
    private readonly ILogger? _logger;
    private readonly TimeSpan _startWait;
    internal EngineScope? Scope { get; init; }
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

    /// <summary>Start the engine host next to this executable, detached from the MCP client's pipes.</summary>
    public static bool StartEngineProcess(DataPathOptions paths, ComputerOptions options)
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return false;
        var name = Path.GetFileNameWithoutExtension(exe);
#if WINDOWS
        if (!name.Equals("eve-board-computer", StringComparison.OrdinalIgnoreCase)) return false;
        // Shell execute: the child inherits no handles, so it never holds the MCP process's stdin/stdout open
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        };
#else
        var entry = name == "dotnet" ? Assembly.GetEntryAssembly()?.Location : null;
        if (name != "eve-board-computer" && (entry is null || !Path.IsPathFullyQualified(entry)
            || Path.GetFileName(entry) != "eve-board-computer.dll"))
            return false;

        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory };
        // The exec'd engine must not hold any of the MCP transport's stdio descriptors open.
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("exec \"$@\" </dev/null >/dev/null 2>&1");
        start.ArgumentList.Add("eve-board-computer");
        start.ArgumentList.Add(exe);
        if (entry is not null) start.ArgumentList.Add(entry);
#endif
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
            return await EngineChannel.CallAsync(_pipe, method, p, TimeSpan.FromSeconds(2), timeout, ct, Scope);
        }
        catch (EngineConnectionException)
        {
            if (!TryStartEngine())
                throw new InvalidOperationException("The board computer is not running. Start EVE Board Computer and try again.");
        }
        // Started (or starting): give it time to take the engine role and open the channel
        var until = DateTime.UtcNow + _startWait;
        while (true)
        {
            try
            {
                return await EngineChannel.CallAsync(_pipe, method, p, TimeSpan.FromSeconds(1), timeout, ct, Scope);
            }
            catch (EngineConnectionException) when (DateTime.UtcNow < until)
            {
                await Task.Delay(400, ct);
            }
            catch (EngineConnectionException)
            {
                throw new InvalidOperationException("The board computer did not start in time (an older desktop version may be running; restart it).");
            }
        }
    }

    private DateTime _lastWake;

    // Cache-only contract reads can finish while the engine starts filling a newly requested area.
    internal void WakeForContractPrefetch()
    {
        lock (_spawnLock)
        {
            if (DateTime.UtcNow - _lastWake < TimeSpan.FromMinutes(1)) return;
            _lastWake = DateTime.UtcNow;
        }
        _ = WakeAsync();
        async Task WakeAsync()
        {
            try { await CallAsync("hello", null, CancellationToken.None); }
            catch (Exception ex) { _logger?.LogDebug(ex, "Could not wake contract prefetch"); }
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
    public Task<PilotNow> PilotAsync(CancellationToken ct, long? characterId = null)
        => GetAsync<PilotNow>("pilot_state", new JsonObject { ["characterId"] = characterId }, ct);
    public Task<List<string>> BriefingAsync(long? characterId, CancellationToken ct)
        => GetAsync<List<string>>("briefing", new JsonObject { ["characterId"] = characterId }, ct, TimeSpan.FromSeconds(55));
    public Task<object> FightAsync(CancellationToken ct) => RawAsync("fight", ct);
    public Task<object> ThreatsAsync(CancellationToken ct) => RawAsync("threats", ct);

    public Task SayAsync(string text, int priority, DateTime raisedAt, CancellationToken ct)
        => CallAsync("say", new JsonObject { ["text"] = text, ["priority"] = priority, ["at"] = raisedAt.ToUniversalTime() }, ct);

    public Task<ComputerConfig> ConfigAsync(CancellationToken ct) => GetAsync<ComputerConfig>("config", null, ct);
    public Task<ComputerConfig> ConfigureAsync(JsonObject patch, CancellationToken ct, string actor = "Assistant")
        => GetAsync<ComputerConfig>("configure", new JsonObject { ["patch"] = patch.DeepClone(), ["actor"] = actor }, ct);

    public Task FightAnchorAsync(double? shield, double? armor, double? hull, string source, CancellationToken ct)
        => CallAsync("fight_anchor", new JsonObject { ["shield"] = shield, ["armor"] = armor, ["hull"] = hull, ["source"] = source }, ct);
    public async Task<object> TrustAsync(string part, int count, CancellationToken ct)
        => (await CallAsync("trust", new JsonObject { ["part"] = part, ["count"] = count }, ct))?.Deserialize<JsonElement>() ?? (object)new { };
    public Task FightMissionAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct, long? characterId = null)
        => CallAsync("flight_mission", new JsonObject
        {
            ["title"] = title, ["waves"] = JsonSerializer.SerializeToNode(waves, EngineChannel.Wire), ["characterId"] = characterId
        }, ct);

    public async Task<object> RouteAsync(RouteRequest? request, CancellationToken ct, long? characterId = null)
        => (await CallAsync("route_watch", new JsonObject
           {
               ["request"] = JsonSerializer.SerializeToNode(request, EngineChannel.Wire), ["characterId"] = characterId
           }, ct, request is { WaypointId: not null } ? TimeSpan.FromSeconds(60) : null))?.Deserialize<JsonElement>()
           ?? (object)new { };

    public Task<object> IntelAsync(CancellationToken ct) => RawAsync("intel", ct);

    public async Task<object> AssistantReadAsync(string action, long pilotId, string? kind, string? objectRef, string? id,
        Guid? tripId, int count, CancellationToken ct)
        => await GetAsync<JsonElement>("assistant_read", new JsonObject
        {
            ["action"] = action, ["pilotId"] = pilotId, ["kind"] = kind, ["objectRef"] = objectRef,
            ["id"] = id, ["tripId"] = tripId?.ToString("D"), ["count"] = count
        }, ct);

    public Task<Guid> BoardSaveAsync(BoardResultDraft draft, string actor, CancellationToken ct)
        => GetAsync<Guid>("board_save", new JsonObject
        {
            ["draft"] = JsonSerializer.SerializeToNode(draft, EngineChannel.Wire), ["actor"] = actor
        }, ct);

    public Task<WatchRuleView> WatchProposeAsync(WatchRuleDraft draft, string actor, CancellationToken ct)
        => GetAsync<WatchRuleView>("watch_propose", new JsonObject
        {
            ["draft"] = JsonSerializer.SerializeToNode(draft, EngineChannel.Wire), ["actor"] = actor
        }, ct);
}

/// <summary>
/// The engine host side of the channel: opens the pipe once this process holds the engine mutex
/// (a passive instance never answers), and lets the desktop take over from an on-demand --computer.
/// </summary>
public sealed class EngineChannelServer(BoardComputer computer, IBoardComputerView view, ComputerOptions options,
    IHostApplicationLifetime lifetime, ILogger<EngineChannelServer> logger, DataPathOptions paths, WebUiServer? webUi = null) : BackgroundService
{
    private int _yielding;

    protected override Task ExecuteAsync(CancellationToken stop) => computer.RunChannelAsync(ServeAsync, stop);

    private async Task ServeAsync(CancellationToken stop)
    {
        logger.LogInformation("Engine channel open ({Host})", options.Host);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await EngineChannel.ServeAsync(EngineChannel.PipeName, view, Extra, logger, stop, AfterRequest, EngineScope.For(paths, options));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                logger.LogWarning(ex, "Engine channel failed; reopening in 5 s");
                await Task.Delay(TimeSpan.FromSeconds(5), stop);
            }
        }
    }

    private async ValueTask<JsonNode?> Extra(string method, CancellationToken stop)
    {
        switch (method)
        {
            case "hello":
                return new JsonObject { ["protocol"] = EngineChannel.Protocol, ["host"] = options.Host, ["pid"] = Environment.ProcessId, ["active"] = computer.Summary.Active };
            case "yield":
                return new JsonObject { ["yielding"] = options.Host != "desktop" };
            case EngineChannel.PairPhoneMethod when webUi is not null:
                return JsonSerializer.SerializeToNode(await webUi.PairPhoneAsync(stop), EngineChannel.Wire);
            default:
                return null;
        }
    }

    private void AfterRequest(string method)
    {
        if (method != "yield" || options.Host == "desktop" || Interlocked.Exchange(ref _yielding, 1) != 0) return;
        logger.LogInformation("The desktop is starting: handing the engine over");
        // Stop on another thread: host shutdown waits for this handler to finish.
        _ = Task.Run(lifetime.StopApplication);
    }

    /// <summary>One bounded attempt to ask a headless engine to hand over.</summary>
    internal static async Task AskHeadlessEngineToYieldAsync(string pipeName, CancellationToken stop, EngineScope? scope = null)
    {
        try
        {
            await EngineChannel.CallAsync(pipeName, "yield", null, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2), stop, scope);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            // While waiting for the mutex, the desktop will try again.
        }
    }
}
