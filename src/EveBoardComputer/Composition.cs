using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace EveBoardComputer;

/// <summary>
/// The app's container, one piece per role, so each mode composes only what it needs:
/// <list type="bullet">
/// <item>tray: <see cref="AddEveCore"/> + <see cref="AddBoardComputerEngine"/> + <see cref="AddWebUi"/> + <c>AddTray</c></item>
/// <item>--computer: <see cref="AddEveCore"/> + <see cref="AddBoardComputerEngine"/> + <see cref="AddWebUi"/></item>
/// <item>The MCP process: <see cref="AddEveCore"/> + <see cref="AddMcpSurface"/> + <see cref="AddRemoteBoardComputer"/>; it never hosts the engine</item>
/// </list>
/// </summary>
public static class Composition
{
    /// <summary>Data, ESI, SSO, static data, community services: what every mode's tools and engine use.</summary>
    public static IHostApplicationBuilder AddEveCore(this IHostApplicationBuilder builder)
    {
        var services = builder.Services;
        var config = builder.Configuration;
        var paths = config["DataPath"] is { } root
            ? new DataPathOptions(root, builder.Environment.ContentRootPath) : DataPaths.Current;
        services.TryAddSingleton(paths);

        // Overridable via appsettings.json or ESI__* environment variables
        var esiOptions = config.GetSection("ESI").Get<EsiClientOptions>() ?? new EsiClientOptions();
        services.AddSingleton(esiOptions);
        services
            .AddHttpClient(nameof(EsiClient), http => http.Timeout = TimeSpan.FromSeconds(esiOptions.TimeoutSeconds))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // EsiClient is a singleton: rotate pooled connections so DNS changes are picked up
                PooledConnectionLifetime = TimeSpan.FromMinutes(15)
            });

        // One response cache per process, with shared rate-limit state for the tray and MCP.
        services.AddSingleton(sp => new EsiClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(EsiClient)),
            sp.GetRequiredService<EsiClientOptions>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<EsiClient>(),
            sharedRateFolder: sp.GetService<DataPathOptions>()?.Root));

        services.AddSingleton<UniverseService>();
        services.AddSingleton<MarketService>();
        services.AddSingleton<SearchService>();
        services.AddSingleton<CharacterService>();
        services.AddSingleton<GameplayService>();
        services.AddSingleton<InfrastructureService>();
        string ContractsFolder(IServiceProvider sp) => Path.Combine(sp.GetRequiredService<ComputerOptions>().Folder, "contracts");
        services.AddSingleton(sp =>
        {
            var http = ThirdPartyHttp.Create(sp.GetRequiredService<IHttpClientFactory>());
            http.Timeout = TimeSpan.FromMinutes(2);
            return new EveRefContracts(http, ContractsFolder(sp), sp.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton(sp => new EsiContractCache(sp.GetRequiredService<EsiClient>(), ContractsFolder(sp),
            sp.GetRequiredService<ILogger<EsiContractCache>>(), TimeSpan.FromSeconds(1)));
        services.AddSingleton(sp => new ContractService(sp.GetRequiredService<SettingsStore>(),
            sp.GetRequiredService<EveRefContracts>(), sp.GetRequiredService<EsiContractCache>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<RemoteBoardComputer>()));

        // Local EVE client logs (read-only). Override the folder with EveLogs__Path.
        var logOptions = config.GetSection("EveLogs").Get<EveLogOptions>() ?? new EveLogOptions();
        logOptions.Path = ResolveSharedPath(logOptions.Path, builder.Environment.ContentRootPath);
        services.AddSingleton(logOptions);
        services.AddSingleton<EveLogService>();

        // EVE SSO (PKCE, no client secret). EveSso__ClientId enables the character tools.
        var ssoOptions = config.GetSection("EveSso").Get<SsoOptions>() ?? new SsoOptions();
        ssoOptions.TokenFile = ResolveSharedPath(ssoOptions.TokenFile, builder.Environment.ContentRootPath);
        services.AddSingleton(ssoOptions);
        services.AddSingleton<TokenStore>();
#if WINDOWS
        services.AddSingleton<Tray.CharacterRoster>();
#endif
        services.AddThirdPartyHttpClient<EveSsoService>(esiOptions.UserAgent, TimeSpan.FromSeconds(30));
        services.AddSingleton(sp => new EveSsoService(
            sp.GetRequiredService<SsoOptions>(),
            sp.GetRequiredService<TokenStore>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(EveSsoService)),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<EveSsoService>()));
        services.AddSingleton<CharacterDataService>();
        services.AddSingleton<TradingOrderService>();
        services.AddSingleton<TradingLedger>();
        services.AddSingleton<TradingFeeService>();
        services.AddSingleton<TradingOpportunities>();
        services.AddSingleton<FuzzworkClient>();

        // CCP static data export (skill requirements, Alpha caps, agents, stargates). Folder: Sde__Path.
        var sdeOptions = config.GetSection("Sde").Get<SdeOptions>() ?? new SdeOptions();
        sdeOptions.Path = ResolveSharedPath(sdeOptions.Path, builder.Environment.ContentRootPath);
        services.AddSingleton(sdeOptions);
        services.AddSingleton(sp => new SdeService(sp.GetRequiredService<SdeOptions>(), sp.GetRequiredService<ILogger<SdeService>>())
        {
            StartMissingDownload = Setup.McpDataSetup.DownloadStarter(sp)
        });
        services.AddSingleton<SdeTables>();
        services.AddSingleton<Dogma.DogmaService>();
        services.AddThirdPartyHttpClient<Setup.DataSetup>(esiOptions.UserAgent, TimeSpan.FromMinutes(15));
        services.AddSingleton<Setup.DataSetup>();

        const string killboardAgent = "EVEBoardComputer/1.0 (+https://github.com/beepometer/eve-board-computer)";
        // Keep killboard requests independent of the configurable ESI contact information.
        services.AddThirdPartyHttpClient<ZkillClient>(killboardAgent, TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Brotli
            });
        services.AddSingleton(sp => new ZkillClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(ZkillClient))));

        services.AddThirdPartyHttpClient<EveKillFeed>(killboardAgent, TimeSpan.FromSeconds(40))
            .ConfigurePrimaryHttpMessageHandler(ThirdPartyHttp.PrimaryHandler);
        services.AddThirdPartyHttpClient<KillmailStream>(killboardAgent, TimeSpan.FromSeconds(70))
            .ConfigurePrimaryHttpMessageHandler(ThirdPartyHttp.PrimaryHandler);
        services.AddThirdPartyHttpClient<EveCynoCamps>(killboardAgent, TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(ThirdPartyHttp.PrimaryHandler);

        // Other community/third-party services (Fuzzwork, wiki, EVE-Scout, ...): own timeout, per-host pacing
        services.AddHttpClient(ThirdPartyHttp.Name, http => ThirdPartyHttp.Configure(http, esiOptions.UserAgent))
            .ConfigurePrimaryHttpMessageHandler(ThirdPartyHttp.PrimaryHandler)
            .AddHttpMessageHandler(() => new ThirdPartyPacing());

        // Board computer settings and history: read by the engine and by the MCP history tools alike
        var computerOptions = config.GetSection("Computer").Get<ComputerOptions>() ?? new ComputerOptions();
        computerOptions.DataPath = ResolveComputerFolder(computerOptions.DataPath, paths, builder.Environment.ContentRootPath);
        services.AddSingleton(computerOptions);
        services.AddSingleton<HistoryStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<PatchNotesArchive>();
        if (config.AbyssEnabled())
        {
            services.AddSingleton<AbyssHistory>();
            services.AddSingleton<AbyssPredictions>();
            services.AddSingleton(sp => new AbyssTelemetry(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(ThirdPartyHttp.Name), computerOptions,
                sp.GetRequiredService<ILogger<AbyssTelemetry>>()));
        }
        services.AddSingleton<AssistantActivity>();
        services.AddSingleton<WriteReceipts>();
        services.AddSingleton<HaulQuoteIds>();

        // Hour-of-week hazard prior (zKillboard heatmaps, cached weekly in the data folder): the engine's threat field and route danger
        services.AddSingleton(sp => new HazardPriorStore(sp.GetRequiredService<ComputerOptions>().Folder));
        services.TryAddSingleton<IHazardSource>(sp => new ZkillHazardSource(sp.GetRequiredService<ZkillClient>()));
        services.AddSingleton(sp => new HazardPriorService(sp.GetRequiredService<HazardPriorStore>(), sp.GetRequiredService<IHazardSource>(),
            sp.GetService<TimeProvider>()));

        // Mission lookup and desktop tracking.
        services.AddSingleton<MissionService>();

        // A background loop that fails must not stop the app (the tray would keep showing "Active" over a dead engine)
        services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
        return builder;
    }

    internal static string ResolveComputerFolder(string? path, DataPathOptions paths, string contentRoot)
        => string.IsNullOrWhiteSpace(path) ? paths.Root : Path.GetFullPath(path, contentRoot);

    internal static bool AbyssEnabled(this IConfiguration config) => config.GetValue<bool>("Abyss:Enabled");

    // On Mac the same files must resolve from both the MCP client and the detached engine.
    private static string? ResolveSharedPath(string? path, string contentRoot)
        => OperatingSystem.IsWindows() ? path
            : string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, contentRoot);

    /// <summary>
    /// A named HTTP client for one service class (named after <typeparamref name="T"/>): its own
    /// timeout and the app's User-Agent, as community services ask.
    /// </summary>
    public static IHttpClientBuilder AddThirdPartyHttpClient<T>(this IServiceCollection services, string userAgent, TimeSpan timeout)
        => services.AddHttpClient(typeof(T).Name, http =>
        {
            http.Timeout = timeout;
            http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        });

    /// <summary>
    /// The board computer engine provides background intel, voice, the MCP engine channel and
    /// the host for approved modules. Only the tray or --computer hosts it (one active per
    /// Windows session, named mutex). Requires <see cref="AddEveCore"/>.
    /// </summary>
    /// <param name="host">"tray" or "computer", reported over the engine channel.</param>
    /// <param name="exitIfPassive">Started on demand by the MCP process: exit when another engine host is active.</param>
    public static IHostApplicationBuilder AddBoardComputerEngine(this IHostApplicationBuilder builder, string host, bool exitIfPassive)
    {
        var services = builder.Services;
        services.PostConfigureComputerOptions(o =>
        {
            o.Host = host;
            o.ExitIfPassive = exitIfPassive;
        });
        // The engine's parts: settings, alerts, speech, the pilot's position, then the features in the order they start
        services.AddSingleton(sp => new SettingsStore(Path.Combine(sp.GetRequiredService<ComputerOptions>().Folder, "computer.json"),
            sp.GetRequiredService<ILogger<SettingsStore>>(), engineOwned: true));
        services.AddSingleton(sp => new AlertJournal(sp.GetRequiredService<ComputerOptions>().Folder));
        services.TryAddSingleton<ISpeechOutput>(sp => sp.GetRequiredService<SpeechService>());
        services.TryAddSingleton<IKokoroSynthesizer, KokoroSynthesizer>();
        services.TryAddSingleton(sp => new SpeechService(sp.GetRequiredService<SettingsStore>(),
            sp.GetRequiredService<ComputerOptions>(), sp.GetRequiredService<ILogger<SpeechService>>(),
            sp.GetService<TimeProvider>(), sp.GetService<Ambient>(), sp.GetRequiredService<IKokoroSynthesizer>()));
        services.AddSingleton<AlertBus>();
        services.AddSingleton<PilotTracker>();
        services.AddSingleton<IPilotContext>(sp => sp.GetRequiredService<PilotTracker>());
        services.AddSingleton(_ => new EveClientProbe());
        // Local and d-scan pastes (the tray's clipboard intel writes; the duel reads who is in Local)
        services.AddSingleton<ScanMemory>();
        // Intel report observations (intel-reporters.json in the data folder, local only)
        services.AddSingleton(sp => new ReporterReliability(sp.GetRequiredService<ComputerOptions>().Folder));
        // The outside world: killboards and the EVE client's log folders (replaced in replay tests)
        services.TryAddSingleton<IKillFeed>(sp => new ZkillKillFeed(sp.GetRequiredService<ZkillClient>()));
        services.TryAddSingleton(sp => new EveKillFeed(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(EveKillFeed)), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IEveKillFeed>(sp => sp.GetRequiredService<EveKillFeed>());
        services.TryAddSingleton<IEveKillStream>(sp => sp.GetRequiredService<EveKillFeed>());
        services.TryAddSingleton<IKillmailStream>(sp => new KillmailStream(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(KillmailStream)), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IEveCynoCamps>(sp => new EveCynoCamps(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(EveCynoCamps)), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IKillHistory>(sp => sp.GetRequiredService<ZkillClient>());
        services.TryAddSingleton<ILogSources>(sp => new FolderLogSources(sp.GetRequiredService<EveLogService>()));
        services.AddBoardFeature<SpeechService>();
        services.AddBoardFeature<PositionFeature>();
        services.AddBoardFeature<KillfeedFeature>();
        services.AddBoardFeature<HazardPriorFeature>();
        services.AddBoardFeature<RouteFeature>();
        services.AddBoardFeature<ChatIntelFeature>();
        services.AddBoardFeature<GameLogFeature>();
#if WINDOWS
        if (host == "tray" && builder.Configuration.AbyssEnabled())
        {
            services.AddSingleton(sp => new AbyssHudSampler(sp.GetRequiredService<ComputerOptions>(),
                sp.GetRequiredService<AbyssHistory>(), sp.GetRequiredService<GameLogFeature>().HudState,
                sp.GetRequiredService<TimeProvider>(), () => new Tray.WindowsAbyssHudSource(sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<ILogger<Tray.WindowsAbyssHudSource>>()),
                () => Services.Abyss.Hud.WindowsHudOcr.TryCreate()));
            services.AddBoardFeature<AbyssHudSampler>();
        }
#endif
        services.AddBoardFeature<WatchersFeature>();
        services.AddBoardFeature<ContractWatchFeature>();
        services.AddBoardFeature<ContractPrefetchFeature>();
        services.AddBoardFeature<BriefingFeature>();
        services.AddBoardFeature<ModuleHostFeature>();
        // Trust and learning: scores the calls above, debriefs fights (reads the other features, changes none)
        services.TryAddSingleton<IPilotKillmails, EsiPilotKillmails>();
        services.AddBoardFeature<TrustFeature>();
        services.AddBoardFeature<AssistantBoard>();
        services.AddBoardFeature<AssistantWatches>();
        services.AddSingleton<BoardComputer>();
        services.AddHostedService(sp => sp.GetRequiredService<BoardComputer>());
        services.AddSingleton<IBoardComputerView>(sp => new LocalBoardComputerView(sp.GetRequiredService<BoardComputer>(), sp.GetRequiredService<RouteFeature>(),
            sp.GetRequiredService<ReporterReliability>()));
        services.AddHostedService<EngineChannelServer>();
        return builder;
    }

    /// <summary>A board computer feature: one instance, reachable by its type and among the features the engine runs.</summary>
    private static void AddBoardFeature<T>(this IServiceCollection services) where T : class, IBoardFeature
    {
        services.TryAddSingleton<T>();
        services.AddSingleton<IBoardFeature>(sp => sp.GetRequiredService<T>());
    }

    /// <summary>
    /// The web control center (phone dashboard). Only next to the engine (<see cref="AddBoardComputerEngine"/>),
    /// never in the MCP process.
    /// </summary>
    public static IHostApplicationBuilder AddWebUi(this IHostApplicationBuilder builder)
    {
        builder.Services.AddSingleton<WebUi.WebUiServer>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<WebUi.WebUiServer>());
        return builder;
    }

#if WINDOWS
    /// <summary>The tray: logs to app.log in the data folder as well (the window runs from <see cref="Tray.TrayApp.Run"/>).</summary>
    public static IHostApplicationBuilder AddTray(this IHostApplicationBuilder builder)
    {
        builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(DataPaths.Root, "app.log")));
        return builder;
    }
#endif

    /// <summary>The MCP server over stdio with a fixed tool profile, prompts and resources.</summary>
    public static IHostApplicationBuilder AddMcpSurface(this IHostApplicationBuilder builder)
    {
        var config = builder.Configuration;
        bool compact = config["EVEBC_MCP_CATALOGUE"]?.Trim().ToLowerInvariant() switch
        {
            null or "" or "compact" => true,
            "native" => false,
            _ => throw new InvalidOperationException("EVEBC_MCP_CATALOGUE must be compact or native.")
        };
        var abyssEnabled = config.AbyssEnabled();
        builder.Services.AddSingleton<Setup.McpDataSetup>();
        builder.Services.AddSingleton(sp => new ToolCatalogue(sp, config, abyssEnabled));
        builder.Services.AddOptions<McpServerOptions>()
            .Configure<ToolCatalogue>((options, catalogue) => options.ToolCollection = new CatalogueTools(catalogue).PublicTools(compact));

        builder.Services
            .AddMcpServer(options => options.ServerInstructions = McpInstructions(abyssEnabled, compact))
            .WithStdioServerTransport()
            .WithMessageFilters(f => f.AddIncomingFilter(McpProtocolValidation.ValidateRequest)
                .AddIncomingFilter(McpAssistant.TrackUse))
            .WithRequestFilters(f => f.AddCallToolFilter(ToolErrorFilter.MarkErrors)) // failed tool runs → isError
            .WithPromptsFromAssembly()
            .WithResourcesFromAssembly();
        return builder;
    }

    internal static McpServerTool TrimToolInputSchema(McpServerTool tool)
    {
        // Trim the advertised schema after the SDK has set up argument binding.
        var schema = JsonObject.Create(tool.ProtocolTool.InputSchema)!;
        if (schema["properties"] is not JsonObject properties)
            return tool;

        var required = (schema["required"] as JsonArray)?.GetValues<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var (name, property) in properties)
        {
            if (required?.Contains(name) == true || property is not JsonObject parameter)
                continue;

            if (parameter["default"] is null)
                parameter.Remove("default");
            if (parameter["type"] is JsonArray { Count: 2 } types)
            {
                var first = types[0]!.GetValue<string>();
                var second = types[1]!.GetValue<string>();
                if (first == "null" || second == "null")
                    parameter["type"] = first == "null" ? second : first;
            }
        }

        tool.ProtocolTool.InputSchema = JsonSerializer.SerializeToElement(schema);
        return tool;
    }

    // Answers from memory miss renamed items, patch changes and exceptions; the tools hold the current data.
    internal static string McpInstructions(bool abyssEnabled, bool compact) =>
        "Check mechanics, numbers, names and patch-dependent facts with eve_lookup before stating them. " +
        "Prefer the newest relevant source, cite it, and say when a claim is unchecked. " +
        "For fit and market numbers use eve_fit_stats, eve_fit_check or eve_get_market_summary via eve_tool_index." +
        " For paged tools, limit is at most 100. Pass next_cursor as cursor with the same filters." +
        " When detail_fields are returned, pass a listed JSON Pointer as detail." +
        " Give the pilot name or ID for login selection when several pilots are linked." +
        (compact ? " For tools taking an arguments object, use the schema and invocation from eve_tool_index." : "") +
        (abyssEnabled ? " For Abyss numbers use the alpha tool eve_abyss_check via eve_tool_index." : "");

    /// <summary>
    /// The MCP process never takes the engine role: it asks the tray over the engine channel
    /// (starting --computer when nothing answers).
    /// </summary>
    public static IHostApplicationBuilder AddRemoteBoardComputer(this IHostApplicationBuilder builder)
    {
        builder.Services.AddSingleton(sp => new SettingsStore(Path.Combine(sp.GetRequiredService<ComputerOptions>().Folder, "computer.json"),
            sp.GetRequiredService<ILogger<SettingsStore>>(), engineOwned: true));
        builder.Services.AddSingleton(sp =>
        {
            var paths = sp.GetRequiredService<DataPathOptions>();
            var options = sp.GetRequiredService<ComputerOptions>();
            return new RemoteBoardComputer(EngineChannel.PipeName, () => RemoteBoardComputer.StartEngineProcess(paths, options),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<RemoteBoardComputer>())
            {
                Scope = EngineScope.For(paths, options)
            };
        });
        builder.Services.AddSingleton<IBoardComputerView>(sp => sp.GetRequiredService<RemoteBoardComputer>());
        return builder;
    }

    /// <summary>Adjust the one <see cref="ComputerOptions"/> instance <see cref="AddEveCore"/> registered.</summary>
    private static void PostConfigureComputerOptions(this IServiceCollection services, Action<ComputerOptions> change)
    {
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(ComputerOptions))?.ImplementationInstance as ComputerOptions
                         ?? throw new InvalidOperationException("AddEveCore must come before AddBoardComputerEngine.");
        change(registered);
    }
}
