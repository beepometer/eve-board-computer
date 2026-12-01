namespace EveBoardComputer.Modules;

/// <summary>
/// The optional-module API version. A module records the version it was built against through its
/// reference to this assembly; the app loads it when the major matches and the module's minor is not
/// newer than the app's.
/// </summary>
public static class ModuleApi
{
    /// <summary>Changes that break built modules.</summary>
    public const int Major = 2;

    /// <summary>Additions (new readings, new host members with defaults).</summary>
    public const int Minor = 0;

    /// <summary>This app's module API version.</summary>
    public static Version Version { get; } = new(Major, Minor);

    /// <summary>Can a module built against <paramref name="builtAgainst"/> run on this API?</summary>
    public static bool Supports(Version builtAgainst) => builtAgainst.Major == Major && builtAgainst.Minor <= Minor;
}
