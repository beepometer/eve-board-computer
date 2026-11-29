using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Modules;

/// <summary>
/// An optional module: a separate assembly the pilot builds from the repository's optional/
/// folder and drops into the data folder's "modules" directory. Releases ship none. Modules can
/// only report to the board computer; they get no access to ESI tokens or settings.
/// </summary>
public interface IOptionalModule
{
    /// <summary>Short name shown in the tray, e.g. "HUD reader".</summary>
    string Name { get; }

    /// <summary>One line on what it does.</summary>
    string Description { get; }

    /// <summary>True when it does something outside the project's clean methods (e.g. reads the screen).</summary>
    bool GreyArea { get; }

    /// <summary>Runs until <paramref name="stop"/> is cancelled.</summary>
    Task RunAsync(IModuleHost host, CancellationToken stop);
}

/// <summary>What a module may do: talk to the pilot and report readings.</summary>
public interface IModuleHost
{
    ILogger Logger { get; }

    /// <summary>The module's own folder for settings and calibration files.</summary>
    string Folder { get; }

    /// <summary>Raise an alert (0 info, 1 notable, 2 urgent).</summary>
    void Announce(int priority, string text, string? speech = null);

    /// <summary>A measured ship state (fractions 0..1; null when not read).</summary>
    void Report(ShipStateReading reading);
}

/// <param name="Source">Which module measured it (shown wherever the value is used).</param>
public sealed record ShipStateReading(DateTime Time, double? Shield, double? Armor, double? Hull, double? Capacitor, string Source);

/// <summary>Finds and runs optional modules. Nothing loads unless the pilot switched it on.</summary>
public static class ModuleLoader
{
    public static string Folder => Path.Combine(DataPaths.Root, "modules");

    public sealed record Loaded(IOptionalModule Module, string Path);

    /// <summary>Module types in an assembly (public, concrete, with a parameterless constructor).</summary>
    internal static IEnumerable<IOptionalModule> FindIn(Assembly assembly)
        => assembly.GetExportedTypes()
            .Where(t => typeof(IOptionalModule).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false } && t.GetConstructor(Type.EmptyTypes) is not null)
            .Select(t => (IOptionalModule)Activator.CreateInstance(t)!);

    /// <summary>One DLL per module folder: modules\&lt;Name&gt;\&lt;Name&gt;.dll.</summary>
    public static List<Loaded> LoadAll(ILogger logger)
    {
        var found = new List<Loaded>();
        if (!Directory.Exists(Folder)) return found;
        foreach (var dir in Directory.GetDirectories(Folder))
        {
            var dll = Path.Combine(dir, Path.GetFileName(dir) + ".dll");
            if (!File.Exists(dll)) continue;
            try
            {
                var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
                found.AddRange(FindIn(assembly).Select(m => new Loaded(m, dll)));
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or ReflectionTypeLoadException or TypeLoadException or MissingMethodException)
            {
                logger.LogWarning(ex, "Optional module {Path} could not be loaded", dll);
            }
        }
        return found;
    }
}
