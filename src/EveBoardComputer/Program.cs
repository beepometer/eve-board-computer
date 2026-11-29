using EveBoardComputer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;
using EveBoardComputer.Services;

// Modes:
//   (double-click, no args)        → tray app: the board computer with a menu in the notification area
//   started by an MCP client       → MCP server over stdio (detected: stdin is a pipe), or --mcp
//   --computer                     → headless board computer, no tray, no MCP
//   --computer --on-demand         → the same, started by Claude's process when no engine answered;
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
    builder.Logging.AddProvider(new EveBoardComputer.Tray.FileLoggerProvider(Path.Combine(
        builder.Configuration["DataPath"] is { Length: > 0 } dp ? dp : DataPaths.Root, "app.log")));
DataPaths.Root = builder.Configuration["DataPath"] ?? "";
// Data folder (DataPathOptions) and the downloaded data sets' caches, shared by the engine, tools and tray
builder.Services.AddDataServices(DataPaths.Current);

if (!computerOnly)
{
    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithRequestFilters(f => f.AddCallToolFilter(ToolErrorFilter.MarkErrors)) // failed tool runs → isError
        .WithToolsFromAssembly()
        .WithPromptsFromAssembly()
        .WithResourcesFromAssembly();
}

// Overridable via appsettings.json or ESI__* environment variables
var esiOptions = builder.Configuration.GetSection("ESI").Get<EsiClientOptions>() ?? new EsiClientOptions();
builder.Services.AddSingleton(esiOptions);
builder.Services
    .AddHttpClient(nameof(EsiClient), http => http.Timeout = TimeSpan.FromSeconds(esiOptions.TimeoutSeconds))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        // EsiClient is a singleton: rotate pooled connections so DNS changes are picked up
        PooledConnectionLifetime = TimeSpan.FromMinutes(15)
    });

// One shared EsiClient so the response cache and ESI error-limit state see all traffic
builder.Services.AddSingleton(sp => new EsiClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(EsiClient)),
    sp.GetRequiredService<EsiClientOptions>(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<EsiClient>()));

builder.Services.AddSingleton<UniverseService>();
builder.Services.AddSingleton<MarketService>();
builder.Services.AddSingleton<SearchService>();
builder.Services.AddSingleton<CharacterService>();
builder.Services.AddSingleton<GameplayService>();
builder.Services.AddSingleton<InfrastructureService>();
builder.Services.AddSingleton<ContractService>();

// Local EVE client logs (read-only). Override the folder with EveLogs__Path.
builder.Services.AddSingleton(builder.Configuration.GetSection("EveLogs").Get<EveLogOptions>() ?? new EveLogOptions());
builder.Services.AddSingleton<EveLogService>();

// EVE SSO (PKCE, no client secret). EveSso__ClientId enables the character tools.
builder.Services.AddSingleton(builder.Configuration.GetSection("EveSso").Get<SsoOptions>() ?? new SsoOptions());
builder.Services.AddSingleton<TokenStore>();
builder.Services.AddHttpClient(nameof(EveSsoService), http =>
{
    http.Timeout = TimeSpan.FromSeconds(30);
    http.DefaultRequestHeaders.UserAgent.ParseAdd(esiOptions.UserAgent);
});
builder.Services.AddSingleton(sp => new EveSsoService(
    sp.GetRequiredService<SsoOptions>(),
    sp.GetRequiredService<TokenStore>(),
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(EveSsoService)),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<EveSsoService>()));
builder.Services.AddSingleton<CharacterDataService>();

// CCP static data export (skill requirements, Alpha caps, agents, stargates). Folder: Sde__Path.
builder.Services.AddSingleton(builder.Configuration.GetSection("Sde").Get<SdeOptions>() ?? new SdeOptions());
builder.Services.AddSingleton<SdeService>();
builder.Services.AddSingleton<EveBoardComputer.Sde.SdeTables>();
builder.Services.AddSingleton<EveBoardComputer.Dogma.DogmaService>();
builder.Services.AddHttpClient(nameof(EveBoardComputer.Setup.DataSetup), http =>
{
    http.Timeout = TimeSpan.FromMinutes(15);
    http.DefaultRequestHeaders.UserAgent.ParseAdd(esiOptions.UserAgent);
});
builder.Services.AddSingleton<EveBoardComputer.Setup.DataSetup>();

// zKillboard (recent kills for route danger)
builder.Services.AddHttpClient(nameof(ZkillClient), http =>
{
    http.Timeout = TimeSpan.FromSeconds(20);
    http.DefaultRequestHeaders.UserAgent.ParseAdd(esiOptions.UserAgent);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Brotli
});
builder.Services.AddSingleton(sp => new ZkillClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(ZkillClient))));

// Other community/third-party services (Fuzzwork, wiki, EVE-Scout, ...): own timeout, per-host pacing
builder.Services.AddHttpClient(ThirdPartyHttp.Name, http => ThirdPartyHttp.Configure(http, esiOptions.UserAgent))
    .ConfigurePrimaryHttpMessageHandler(ThirdPartyHttp.PrimaryHandler)
    .AddHttpMessageHandler(() => new ThirdPartyPacing());

// Board computer: background intel engine with voice. Only the tray or --computer hosts it (one active
// per Windows session, named mutex); Claude's MCP process reaches it over the per-user engine channel.
var computerOptions = builder.Configuration.GetSection("Computer").Get<EveBoardComputer.Computer.ComputerOptions>() ?? new EveBoardComputer.Computer.ComputerOptions();
computerOptions.Host = trayMode ? "tray" : "computer";
computerOptions.ExitIfPassive = !trayMode && args.Contains("--on-demand");
builder.Services.AddSingleton(computerOptions);
builder.Services.AddSingleton<EveBoardComputer.Computer.HistoryStore>();
if (computerOnly)
{
    builder.Services.AddSingleton<EveBoardComputer.Computer.BoardComputer>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<EveBoardComputer.Computer.BoardComputer>());
    builder.Services.AddSingleton<EveBoardComputer.Computer.IBoardComputerView>(sp =>
        new EveBoardComputer.Computer.LocalBoardComputerView(sp.GetRequiredService<EveBoardComputer.Computer.BoardComputer>()));
    builder.Services.AddHostedService<EveBoardComputer.Computer.EngineChannelServer>();

    // Web control center (phone dashboard): only in the board computer process, never in Claude's MCP instance
    builder.Services.AddSingleton<EveBoardComputer.WebUi.WebUiServer>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<EveBoardComputer.WebUi.WebUiServer>());
}
else
{
    // Claude's process never takes the engine role: it asks the tray (starting --computer when nothing answers)
    builder.Services.AddSingleton<EveBoardComputer.Computer.IBoardComputerView>(sp => new EveBoardComputer.Computer.RemoteBoardComputer(
        EveBoardComputer.Computer.EngineChannel.PipeName, EveBoardComputer.Computer.RemoteBoardComputer.StartEngineProcess,
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<EveBoardComputer.Computer.RemoteBoardComputer>()));
}

// A background loop that fails must not stop the app (the tray would keep showing "Active" over a dead engine)
builder.Services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

var host = builder.Build();
if (trayMode)
    return EveBoardComputer.Tray.TrayApp.Run(host);
await host.RunAsync();
return 0;
