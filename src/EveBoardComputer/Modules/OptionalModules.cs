using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Modules;

// The module API (IOptionalModule, IModuleHost, readings) lives in EveBoardComputer.Modules.Abstractions:
// modules compile against that small versioned assembly only, never against the app.

/// <summary>
/// One module's own process-lifetime load context. It shares only the abstractions assembly (so the
/// module's IOptionalModule is the app's) and .NET's own libraries with the app; anything else comes
/// from the module's folder, whose DLLs the pilot approved together (<see cref="ModuleLoader.Scan()"/>).
/// The app's own assembly and its private dependencies are never handed to a module.
/// </summary>
public sealed class ModuleLoadContext(string name, string folder) : AssemblyLoadContext("module:" + name)
{
    /// <summary>The one app assembly modules share.</summary>
    public static readonly string SharedAssembly = typeof(IOptionalModule).Assembly.GetName().Name!;

    public string Folder { get; } = folder;

    /// <summary>Libraries a module gets from the app's context: .NET itself (not the app or its packages).</summary>
    internal static bool IsFramework(string assembly)
        => assembly is "mscorlib" or "netstandard" or "WindowsBase" or "Accessibility" or "Microsoft.CSharp"
           || assembly.StartsWith("System", StringComparison.Ordinal)
           || assembly.StartsWith("Microsoft.Win32.", StringComparison.Ordinal)
           || assembly.StartsWith("Microsoft.VisualBasic", StringComparison.Ordinal);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var name = assemblyName.Name ?? "";
        if (name == SharedAssembly) return null; // the app's copy: one IOptionalModule type for all
        var local = Path.Combine(Folder, name + ".dll");
        if (File.Exists(local)) return LoadFromAssemblyPath(local);
        if (IsFramework(name)) return null;
        throw new FileLoadException($"{name} is not available to modules: reference only {SharedAssembly} and ship other libraries in the module's folder.");
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var local = Path.Combine(Folder, unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? unmanagedDllName : unmanagedDllName + ".dll");
        return File.Exists(local) ? LoadUnmanagedDllFromPath(local) : IntPtr.Zero;
    }
}

/// <summary>Finds and runs optional modules. Nothing loads unless the pilot switched it on; only the engine host loads them.</summary>
public static class ModuleLoader
{
    public static string Folder => Path.Combine(DataPaths.Root, "modules");

    /// <summary>A loaded module and its task status.</summary>
    public sealed class Loaded(IOptionalModule module, string path)
    {
        private volatile bool _running;
        public IOptionalModule Module { get; } = module;
        public string Path { get; } = path;
        public bool Running { get => _running; internal set => _running = value; }
    }

    /// <summary>A module DLL in the folder: its name, path and SHA-256 (hex; over all its folder's DLLs when it ships more than one).</summary>
    public sealed record Found(string Name, string Path, string Sha256);

    /// <summary>A module that was approved but could not be loaded, and why.</summary>
    public sealed record Failed(Found Module, string Reason);

    public sealed record Result(List<Loaded> Loaded, List<Found> NotApproved, List<Failed> Failed);

    /// <summary>Every module DLL in the folder (modules\&lt;Name&gt;\&lt;Name&gt;.dll), approved or not.</summary>
    public static List<Found> Scan() => Scan(Folder);

    public static List<Found> Scan(string folder)
    {
        var found = new List<Found>();
        if (!Directory.Exists(folder)) return found;
        foreach (var dir in Directory.GetDirectories(folder))
        {
            var name = Path.GetFileName(dir);
            var dll = Path.Combine(dir, name + ".dll");
            if (!File.Exists(dll)) continue;
            try
            {
                found.Add(new Found(name, dll, Hash(dir, dll)));
            }
            catch (IOException) { }
        }
        return found;
    }

    /// <summary>
    /// What the pilot approves: the module DLL's SHA-256, or, when its folder holds more DLLs (its
    /// own dependencies, loaded into its context), one SHA-256 over every DLL's name and hash, so a
    /// changed dependency needs approving again too.
    /// </summary>
    internal static string Hash(string dir, string dll)
    {
        static string FileHash(string path)
        {
            using var f = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(f));
        }
        var dlls = Directory.GetFiles(dir, "*.dll").Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (dlls.Count <= 1) return FileHash(dll);
        var all = new StringBuilder();
        foreach (var d in dlls)
            all.Append(Path.GetFileName(d).ToLowerInvariant()).Append('\n').Append(FileHash(d)).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())));
    }

    /// <summary>Module types in an assembly (public, concrete, closed, with a parameterless constructor).</summary>
    internal static IEnumerable<IOptionalModule> FindIn(Assembly assembly)
        => assembly.GetExportedTypes()
            .Where(t => typeof(IOptionalModule).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false } && t.GetConstructor(Type.EmptyTypes) is not null)
            .Select(t => (IOptionalModule)Activator.CreateInstance(t)!)
            .ToList();

    /// <summary>Why an assembly cannot run as a module on this app (null when it can): API version, references.</summary>
    internal static string? Incompatible(Assembly assembly)
    {
        var refs = assembly.GetReferencedAssemblies();
        var app = typeof(ModuleLoader).Assembly.GetName().Name;
        if (refs.Any(r => r.Name == app))
            return $"it references the app itself; build it against {ModuleLoadContext.SharedAssembly} only (see optional/README.md)";
        if (refs.FirstOrDefault(r => r.Name == ModuleLoadContext.SharedAssembly)?.Version is not { } built)
            return $"it does not reference {ModuleLoadContext.SharedAssembly}";
        if (!ModuleApi.Supports(built))
            return $"it was built for module API {built.Major}.{built.Minor}; this app has {ModuleApi.Version}";
        return null;
    }

    /// <summary>Load the approved modules from the data folder (name → SHA-256); anything else there is skipped and reported.</summary>
    public static Result LoadAll(ILogger logger, IReadOnlyDictionary<string, string> approved) => LoadAll(logger, approved, Folder);

    public static Result LoadAll(ILogger logger, IReadOnlyDictionary<string, string> approved, string folder)
    {
        var loaded = new List<Loaded>();
        var skipped = new List<Found>();
        var failed = new List<Failed>();
        foreach (var f in Scan(folder))
        {
            if (!approved.TryGetValue(f.Name, out var hash) || !hash.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add(f);
                continue;
            }
            var context = new ModuleLoadContext(f.Name, Path.GetDirectoryName(f.Path)!);
            try
            {
                var assembly = context.LoadFromAssemblyPath(f.Path);
                if (Incompatible(assembly) is { } why)
                {
                    failed.Add(new Failed(f, why));
                    continue;
                }
                var modules = FindIn(assembly).Select(m => new Loaded(m, f.Path)).ToList();
                if (modules.Count == 0)
                {
                    failed.Add(new Failed(f, "it contains no public IOptionalModule class with a parameterless constructor"));
                    continue;
                }
                loaded.AddRange(modules);
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or FileNotFoundException or ReflectionTypeLoadException
                                       or TypeLoadException or MissingMethodException or TargetInvocationException)
            {
                logger.LogWarning(ex, "Optional module {Path} could not be loaded", f.Path);
                failed.Add(new Failed(f, ex.Message));
            }
        }
        return new Result(loaded, skipped, failed);
    }
}
