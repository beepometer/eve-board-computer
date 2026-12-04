using Microsoft.Extensions.DependencyInjection;
using EveBoardComputer;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;

// Modes:
//   (double-click, no args)        → tray app: the board computer with a menu in the notification area
//   --mcp                          → MCP server over stdio, started by eve-board-computer-mcp.exe
//   stdin pipe, no mode flag       → MCP server over stdio (direct launches)
//   --computer                     → headless board computer, no tray, no MCP
//   --computer --on-demand         → the same, started by the MCP process when no engine answered;
//                                    exits if another engine host is active, steps aside when the tray starts
//   --pair-phone (Mac)             → get a one-time PIN from the active engine
var renderIndex = Array.IndexOf(args, "--render-desktop");
var desktopMode = !args.Contains("--mcp") && (args.Contains("--desktop") || renderIndex >= 0
    || args.Length == 0 && EveBoardComputer.Setup.MacBoard.Bundled);
if (desktopMode && renderIndex >= 0 && renderIndex + 1 >= args.Length)
{
    Console.Error.WriteLine("--render-desktop requires an output folder.");
    return 2;
}
#if WINDOWS
var mcpMode = args.Contains("--mcp") || (!desktopMode && !args.Contains("--tray") && !args.Contains("--computer") && EveBoardComputer.Tray.StdIo.InputIsPipe());
var trayMode = !desktopMode && !mcpMode && !args.Contains("--computer");
#else
if (args.Any(a => a is "--tray" or "--render-ui" or "--render-web" or "--serve-web"))
{
    Console.Error.WriteLine("Use --computer or --mcp on macOS.");
    return 2;
}
var mcpMode = args.Contains("--mcp") || (!desktopMode && !args.Contains("--computer") && Console.IsInputRedirected);
const bool trayMode = false;
var pairPhone = args.Contains("--pair-phone");
if (pairPhone) args = args.Where(a => a != "--pair-phone").ToArray();
#endif

// Settings (appsettings.json) live next to the executable, whatever the working directory is
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Logging.AddConsole(consoleLogOptions =>
{
    // stdout carries the JSON-RPC stream; all logs must go to stderr
    consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
});
DataPaths.Current = new DataPathOptions(builder.Configuration["DataPath"], builder.Environment.ContentRootPath);
#if !WINDOWS
try
{
    var pipe = EngineChannel.PipeName;
    var folder = Composition.ResolveComputerFolder(builder.Configuration["Computer:DataPath"],
        DataPaths.Current, builder.Environment.ContentRootPath);
    if (pairPhone) return await PairPhoneAsync(pipe, EngineScope.ForFolder(DataPaths.Current, folder));
    DataPathOptions.EnsurePrivateRoot(DataPaths.Root);
    DataPathOptions.EnsurePrivateRoot(folder);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
#endif
#if WINDOWS
if (trayMode)
    builder.AddTray();
if (desktopMode && renderIndex < 0)
{
    builder.Services.AddSingleton<Func<EveBoardComputer.Desktop.IVoiceCommands>>(sp => () => new EveBoardComputer.Setup.WindowsBoardVoice(sp));
    builder.Services.AddSingleton<EveBoardComputer.Desktop.IClipboardWatch>(sp =>
        EveBoardComputer.Setup.WindowsClipboardWatch.Listen(sp, sp.GetRequiredService<ILogger<EveBoardComputer.Setup.WindowsClipboardWatch>>())!);
}
#endif
if (desktopMode && renderIndex < 0) builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(DataPaths.Root, "app.log")));
// Data folder (DataPathOptions) and the downloaded data sets' caches, shared by the engine, tools and tray
EveBoardComputer.Sde.StaticDataServices.AddDataServices(builder.Services, DataPaths.Current);

// Each mode composes what it needs (see Composition)
if (desktopMode && renderIndex >= 0)
    builder.Services.AddSingleton<TimeProvider>(new EveBoardComputer.Desktop.RenderClock());
builder.AddEveCore();
if (!mcpMode)
{
    // The engine host: tray or --computer. The web control center lives here, never in the MCP process.
    builder.AddBoardComputerEngine(host: trayMode || desktopMode ? "tray" : "computer", exitIfPassive: !trayMode && !desktopMode && args.Contains("--on-demand"));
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
    return EveBoardComputer.Desktop.DesktopHost.Run(host, renderIndex >= 0 ? args[renderIndex + 1] : null);
#if WINDOWS
if (trayMode)
    return EveBoardComputer.Tray.TrayApp.Run(host);
#endif
await host.RunAsync();
return 0;

#if !WINDOWS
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
#endif
