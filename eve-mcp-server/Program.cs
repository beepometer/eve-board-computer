using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using eve_mcp_server.Auth;
using eve_mcp_server.Esi;
using eve_mcp_server.Logs;
using eve_mcp_server.Sde;
using eve_mcp_server.Tools;
using eve_mcp_server.Services;

// --computer: run only the board computer (voice/intel engine), without MCP, e.g. from Windows startup
var computerOnly = args.Contains("--computer");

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

if (!computerOnly)
{
    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithToolsFromAssembly()
        .WithPromptsFromAssembly();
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
builder.Services.AddSingleton<eve_mcp_server.Dogma.DogmaService>();
builder.Services.AddHttpClient(nameof(SdeService), http =>
{
    http.Timeout = TimeSpan.FromMinutes(10);
    http.DefaultRequestHeaders.UserAgent.ParseAdd(esiOptions.UserAgent);
});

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

// Board computer: background intel engine with voice (one active instance per Windows session)
builder.Services.AddSingleton(builder.Configuration.GetSection("Computer").Get<eve_mcp_server.Computer.ComputerOptions>() ?? new eve_mcp_server.Computer.ComputerOptions());
builder.Services.AddSingleton<eve_mcp_server.Computer.HistoryStore>();
builder.Services.AddSingleton<eve_mcp_server.Computer.BoardComputer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<eve_mcp_server.Computer.BoardComputer>());

await builder.Build().RunAsync();
