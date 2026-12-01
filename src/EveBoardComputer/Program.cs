using EveBoardComputer;
using EveBoardComputer.Computer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Modes:
//   (double-click, no args)        → tray app: the board computer with a menu in the notification area
//   --mcp                          → MCP server over stdio, started by eve-board-computer-mcp.exe
//   stdin pipe, no mode flag       → MCP server over stdio (direct launches)
//   --computer                     → headless board computer, no tray, no MCP
//   --computer --on-demand         → the same, started by the MCP process when no engine answered;
//                                    exits if another engine host is active, steps aside when the tray starts
#if WINDOWS
var mcpMode = args.Contains("--mcp") || (!args.Contains("--tray") && !args.Contains("--computer") && EveBoardComputer.Tray.StdIo.InputIsPipe());
var trayMode = !mcpMode && !args.Contains("--computer");
#else
if (args.Any(a => a is "--tray" or "--render-ui" or "--render-web" or "--serve-web"))
{
    Console.Error.WriteLine("Use --computer or --mcp on macOS.");
    return 2;
}
var mcpMode = args.Contains("--mcp") || (!args.Contains("--computer") && Console.IsInputRedirected);
const bool trayMode = false;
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
#if WINDOWS
if (trayMode)
    builder.AddTray();
#endif
// Data folder (DataPathOptions) and the downloaded data sets' caches, shared by the engine, tools and tray
EveBoardComputer.Sde.StaticDataServices.AddDataServices(builder.Services, DataPaths.Current);

// Each mode composes what it needs (see Composition)
builder.AddEveCore();
if (!mcpMode)
{
    // The engine host: tray or --computer. The web control center lives here, never in the MCP process.
    builder.AddBoardComputerEngine(host: trayMode ? "tray" : "computer", exitIfPassive: !trayMode && args.Contains("--on-demand"));
    builder.AddWebUi();
}
else
{
    // The MCP process: tools over stdio, and the engine only through the engine channel
    builder.AddMcpSurface();
    builder.AddRemoteBoardComputer();
}

#if !WINDOWS
try
{
    _ = EngineChannel.PipeName;
    DataPathOptions.EnsurePrivateRoot(DataPaths.Root);
    DataPathOptions.EnsurePrivateRoot(Composition.ResolveComputerFolder(
        builder.Configuration["Computer:DataPath"], DataPaths.Current, builder.Environment.ContentRootPath));
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
#endif

var host = builder.Build();
#if WINDOWS
if (trayMode)
    return EveBoardComputer.Tray.TrayApp.Run(host);
#endif
await host.RunAsync();
return 0;
