using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Modules;

/// <summary>
/// An optional module: a separate assembly the pilot builds and drops into the data folder's
/// "modules" directory. Releases ship none. The interface only lets a module talk and report,
/// but it runs inside the app with the user's rights, so only modules the pilot approved in the
/// tray (by the file's SHA-256) are loaded; a changed file needs approving again.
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

    /// <summary>A module DLL in the folder: its name, path and SHA-256 (hex).</summary>
    public sealed record Found(string Name, string Path, string Sha256);

    /// <summary>Every module DLL in the folder (modules\&lt;Name&gt;\&lt;Name&gt;.dll), approved or not.</summary>
    public static List<Found> Scan()
    {
        var found = new List<Found>();
        if (!Directory.Exists(Folder)) return found;
        foreach (var dir in Directory.GetDirectories(Folder))
        {
            var name = System.IO.Path.GetFileName(dir);
            var dll = System.IO.Path.Combine(dir, name + ".dll");
            if (!File.Exists(dll)) continue;
            try
            {
                using var f = File.OpenRead(dll);
                found.Add(new Found(name, dll, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f))));
            }
            catch (IOException) { }
        }
        return found;
    }

    /// <summary>Module types in an assembly (public, concrete, with a parameterless constructor).</summary>
    internal static IEnumerable<IOptionalModule> FindIn(Assembly assembly)
        => assembly.GetExportedTypes()
            .Where(t => typeof(IOptionalModule).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false } && t.GetConstructor(Type.EmptyTypes) is not null)
            .Select(t => (IOptionalModule)Activator.CreateInstance(t)!)
            .ToList();

    /// <summary>Load the approved modules (name → SHA-256); anything else in the folder is skipped and reported.</summary>
    public static (List<Loaded> Loaded, List<Found> NotApproved) LoadAll(ILogger logger, IReadOnlyDictionary<string, string> approved)
    {
        var loaded = new List<Loaded>();
        var skipped = new List<Found>();
        foreach (var f in Scan())
        {
            if (!approved.TryGetValue(f.Name, out var hash) || !hash.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add(f);
                continue;
            }
            try
            {
                var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(f.Path);
                loaded.AddRange(FindIn(assembly).Select(m => new Loaded(m, f.Path)));
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or FileNotFoundException or ReflectionTypeLoadException
                                       or TypeLoadException or MissingMethodException or TargetInvocationException)
            {
                logger.LogWarning(ex, "Optional module {Path} could not be loaded", f.Path);
            }
        }
        return (loaded, skipped);
    }
}
