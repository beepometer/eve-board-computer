namespace EveBoardComputer;

/// <summary>
/// Where EVE Board Computer keeps its data: one folder per Windows user.
/// Default %LOCALAPPDATA%\EVE Board Computer; override with the EVEBC_DATA
/// environment variable or "DataPath" in appsettings.json.
/// </summary>
public static class DataPaths
{
    private static string? _root;

    public static string Root
    {
        get => _root ??= Default();
        set => _root = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string Default()
        => Environment.GetEnvironmentVariable("EVEBC_DATA") is { Length: > 0 } env
            ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EVE Board Computer");

    /// <summary>CCP static data export (sde.zip) and its caches.</summary>
    public static string Sde => Path.Combine(Root, "sde");

    /// <summary>Wormhole statics table (Pathfinder, MIT).</summary>
    public static string Wormholes => Path.Combine(Root, "wormholes");

    /// <summary>Optional local neural voice (Piper) and its voices.</summary>
    public static string Piper => Path.Combine(Root, "piper");

    /// <summary>Long-term snapshots and wallet journal per character.</summary>
    public static string History => Path.Combine(Root, "history");

    /// <summary>EVE SSO refresh tokens, encrypted with Windows DPAPI.</summary>
    public static string Tokens => Path.Combine(Root, "tokens.bin");

    /// <summary>Board computer settings.</summary>
    public static string Config => Path.Combine(Root, "computer.json");

    /// <summary>Every alert, one per line.</summary>
    public static string AlertLog => Path.Combine(Root, "alerts.log");
}
