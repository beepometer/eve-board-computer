using EveBoardComputer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Modes:
//   (double-click, no args)        → tray app: the board computer with a menu in the notification area
//   --mcp                          → MCP server over stdio, started by eve-board-computer-mcp.exe
//   stdin pipe, no mode flag       → MCP server over stdio (direct launches)
//   --computer                     → headless board computer, no tray, no MCP
//   --computer --on-demand         → the same, started by the MCP process when no engine answered;
//                                    exits if another engine host is active, steps aside when the tray starts
var mcpMode = args.Contains("--mcp") || (!args.Contains("--tray") && !args.Contains("--computer") && EveBoardComputer.Tray.StdIo.InputIsPipe());
var trayMode = !mcpMode && !args.Contains("--computer");
var computerOnly = !mcpMode;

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
if (trayMode)
    builder.AddTray();
DataPaths.Current = new DataPathOptions(builder.Configuration["DataPath"], builder.Environment.ContentRootPath);
// Data folder (DataPathOptions) and the downloaded data sets' caches, shared by the engine, tools and tray
EveBoardComputer.Sde.StaticDataServices.AddDataServices(builder.Services, DataPaths.Current);

// Each mode composes what it needs (see Composition)
builder.AddEveCore();
if (computerOnly)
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

var host = builder.Build();
if (trayMode)
    return EveBoardComputer.Tray.TrayApp.Run(host);
await host.RunAsync();
return 0;
