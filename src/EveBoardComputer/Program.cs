using Microsoft.Extensions.DependencyInjection;
using EveBoardComputer.Setup;
using EveBoardComputer;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;

#if WINDOWS
const bool linuxSession = false;
var redirected = EveBoardComputer.Setup.StdIo.InputIsRedirected();
#else
var linuxSession = OperatingSystem.IsLinux() && (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
    || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")));
var redirected = Console.IsInputRedirected && !(linuxSession && new FileInfo("/proc/self/fd/0").LinkTarget == "/dev/null");
#endif
LaunchOptions options;
try { options = LaunchOptions.Parse(args, OperatingSystem.IsWindows() || linuxSession, redirected); }
catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
if (options.Mode == LaunchMode.RenderWeb) return WebUiDemo.Render(options.Folder!);
if (options.Mode == LaunchMode.ServeWeb) return WebUiDemo.Serve(options.Minutes);
var desktopMode = options.Mode is LaunchMode.Desktop or LaunchMode.RenderDesktop;

// Settings (appsettings.json) live next to the executable, whatever the working directory is
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = options.Configuration,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Logging.AddConsole(consoleLogOptions =>
{
    // stdout carries the JSON-RPC stream; all logs must go to stderr
    consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
});
DataPaths.Current = new DataPathOptions(builder.Configuration["DataPath"], builder.Environment.ContentRootPath);
try
{
    var folder = Composition.ResolveComputerFolder(builder.Configuration["Computer:DataPath"],
        DataPaths.Current, builder.Environment.ContentRootPath);
    if (options.Mode == LaunchMode.PairPhone) return await PairPhoneAsync(EngineChannel.PipeName, EngineScope.ForFolder(DataPaths.Current, folder));
#if !WINDOWS
    DataPathOptions.EnsurePrivateRoot(DataPaths.Root);
    DataPathOptions.EnsurePrivateRoot(folder);
#endif
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
#if WINDOWS
if (options.Mode == LaunchMode.Desktop)
{
    builder.Services.AddSingleton<Func<EveBoardComputer.Desktop.IVoiceCommands>>(sp => () => new EveBoardComputer.Setup.VoiceCommands(sp));
    builder.Services.AddSingleton<EveBoardComputer.Desktop.IClipboardWatch>(sp =>
        EveBoardComputer.Setup.WindowsClipboardWatch.Listen(sp, sp.GetRequiredService<ILogger<EveBoardComputer.Setup.WindowsClipboardWatch>>())!);
}
#endif
if (options.Mode == LaunchMode.Desktop) builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(DataPaths.Root, "app.log")));
// Data folder (DataPathOptions) and the downloaded data sets' caches, shared by the engine, tools and desktop
EveBoardComputer.Sde.StaticDataServices.AddDataServices(builder.Services, DataPaths.Current);

// Each mode composes what it needs (see Composition)
if (options.Mode == LaunchMode.RenderDesktop)
    builder.Services.AddSingleton<TimeProvider>(new EveBoardComputer.Desktop.RenderClock());
builder.AddEveCore();
if (options.Mode != LaunchMode.Mcp)
{
    // The engine host: desktop or --computer. The web control center lives here, never in the MCP process.
    builder.AddBoardComputerEngine(host: desktopMode ? "desktop" : "computer", exitIfPassive: options.OnDemand);
    builder.AddWebUi();
}
else
{
    // The MCP process: tools over stdio, and the engine only through the engine channel
    builder.AddMcpSurface();
    builder.AddRemoteBoardComputer();
}

var host = builder.Build();
if (desktopMode)
    return EveBoardComputer.Desktop.DesktopHost.Run(host, options.Folder);
await host.RunAsync();
return 0;

static async Task<int> PairPhoneAsync(string pipe, EngineScope scope)
{
    try
    {
        var reply = await EngineChannel.CallAsync(pipe, EngineChannel.PairPhoneMethod, null,
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15), CancellationToken.None, scope);
        var pairing = reply?.Deserialize<WebUiServer.Pairing>(EngineChannel.Wire)
            ?? throw new InvalidOperationException("No pairing details from the engine.");
        foreach (var url in pairing.Urls) Console.WriteLine(url);
        Console.WriteLine($"PIN: {pairing.Pin}");
        if (!pairing.HasPhoneAddress) Console.Error.WriteLine("No LAN listener.");
        foreach (var url in pairing.FailedAddresses) Console.Error.WriteLine($"Could not open {url}.");
        return 0;
    }
    catch (EngineConnectionException)
    {
        Console.Error.WriteLine("Start the engine with --computer and try again.");
    }
    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException)
    {
        Console.Error.WriteLine(ex.Message);
    }
    return 1;
}
