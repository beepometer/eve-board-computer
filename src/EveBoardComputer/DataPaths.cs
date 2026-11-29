namespace EveBoardComputer;

/// <summary>
/// Where EVE Board Computer keeps its data: one folder per Windows user.
/// Default %LOCALAPPDATA%\EVE Board Computer; override with the EVEBC_DATA
/// environment variable or "DataPath" in appsettings.json.
/// Registered as a singleton (see Program.cs): new code takes it injected.
/// </summary>
public sealed class DataPathOptions
{
    /// <param name="root">The data folder; null or blank = the default.</param>
    /// <param name="contentRoot">Base directory for relative paths; defaults to the executable directory.</param>
    public DataPathOptions(string? root = null, string? contentRoot = null)
        => Root = Path.GetFullPath(string.IsNullOrWhiteSpace(root) ? DefaultRoot() : root, contentRoot ?? AppContext.BaseDirectory);

    public string Root { get; }

    internal static string DefaultRoot()
        => Environment.GetEnvironmentVariable("EVEBC_DATA") is { Length: > 0 } env
            ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EVE Board Computer");

    /// <summary>CCP static data export (sde.zip) and its caches.</summary>
    public string Sde => Path.Combine(Root, "sde");

    /// <summary>Wormhole statics table (Pathfinder, MIT).</summary>
    public string Wormholes => Path.Combine(Root, "wormholes");

    /// <summary>Optional local neural voice (Piper) and its voices.</summary>
    public string Piper => Path.Combine(Root, "piper");

    /// <summary>Long-term snapshots and wallet journal per character.</summary>
    public string History => Path.Combine(Root, "history");

    /// <summary>EVE SSO refresh tokens, encrypted with Windows DPAPI.</summary>
    public string Tokens => Path.Combine(Root, "tokens.bin");

    /// <summary>Board computer settings.</summary>
    public string Config => Path.Combine(Root, "computer.json");

    /// <summary>Board computer settings that are secrets or grant trust (push URL, Hue bridge and key, approved modules).</summary>
    public string PrivateConfig => Path.Combine(Root, Computer.SettingsStore.PrivateFileName);

    /// <summary>Every alert, one per line.</summary>
    public string AlertLog => Path.Combine(Root, "alerts.log");

    /// <summary>The monthly danger baseline built from CCP's economic report.</summary>
    public string DangerBaseline => Path.Combine(Root, "danger-baseline.json");

    /// <summary>Hour-of-week hazard profiles (zKillboard heatmaps, weekly) and how often the pilot visits each system; local only.</summary>
    public string HazardPrior => Path.Combine(Root, Services.HazardPriorStore.FileName);

    /// <summary>Intel-channel reporters (names as written in chat) and how often their reports were confirmed; local only, never shared.</summary>
    public string IntelReporters => Path.Combine(Root, Computer.ReporterReliability.FileName);
}

/// <summary>
/// The process-wide <see cref="DataPathOptions"/> for code that has no injected one (static tools,
/// the tray). Kept for compatibility: new code takes <see cref="DataPathOptions"/> from DI.
/// </summary>
public static class DataPaths
{
    private static DataPathOptions? _current;

    /// <summary>The options in use (the same instance Program.cs registers).</summary>
    public static DataPathOptions Current
    {
        get => _current ??= new DataPathOptions();
        set => _current = value;
    }

    public static string Root
    {
        get => Current.Root;
        set => _current = new DataPathOptions(value);
    }

    /// <inheritdoc cref="DataPathOptions.Sde"/>
    public static string Sde => Current.Sde;

    /// <inheritdoc cref="DataPathOptions.Wormholes"/>
    public static string Wormholes => Current.Wormholes;

    /// <inheritdoc cref="DataPathOptions.Piper"/>
    public static string Piper => Current.Piper;

    /// <inheritdoc cref="DataPathOptions.History"/>
    public static string History => Current.History;

    /// <inheritdoc cref="DataPathOptions.Tokens"/>
    public static string Tokens => Current.Tokens;

    /// <inheritdoc cref="DataPathOptions.Config"/>
    public static string Config => Current.Config;

    /// <inheritdoc cref="DataPathOptions.AlertLog"/>
    public static string AlertLog => Current.AlertLog;
}
