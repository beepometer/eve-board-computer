using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Sde;

/// <summary>Downloaded data sets that "Update static data" (or a monthly refresh) can replace.</summary>
[Flags]
public enum StaticDataKind
{
    None = 0,
    /// <summary>CCP's static data export (sde.zip) and everything built from it.</summary>
    Sde = 1,
    /// <summary>The wormhole and signature tables (WormholeSystems, Pathfinder).</summary>
    Wormholes = 2,
    /// <summary>The danger baseline from CCP's economic report.</summary>
    DangerBaseline = 4,
    All = Sde | Wormholes | DangerBaseline
}

/// <summary>
/// A cache of one downloaded data set. Each one reloads by itself when its files change on disk
/// (another process updated them) and is reset by <see cref="Setup.DataSetup.Updated"/> right after
/// an update in this process.
/// </summary>
public interface IStaticDataCache
{
    StaticDataKind Kind { get; }
    void Reset();
}

/// <summary>A cheap identity of files on disk: changes when any is replaced; null when one is missing.</summary>
public static class FileStamp
{
    public static string? Of(params string[] paths)
    {
        var parts = new string[paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            var info = new FileInfo(paths[i]);
            if (!info.Exists) return null;
            parts[i] = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        return string.Join("|", parts);
    }

    internal static string OfOpenFile(FileStream file)
        => $"{file.Length}:{File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks}";
}

/// <summary>
/// A value loaded from files, kept until their <see cref="FileStamp"/> changes or <see cref="Reset"/> is
/// called. Loads under a lock (one load at a time); a load that throws is not cached.
/// </summary>
public sealed class StampedCache<T> where T : class
{
    private readonly Func<string?> _stamp;
    private readonly Func<T?> _load;
    private readonly object _gate = new();
    private T? _value;
    private string? _key;

    /// <param name="stamp">The files' stamp, or null when the data is not there (then <see cref="Get"/> returns null).</param>
    public StampedCache(Func<string?> stamp, Func<T?> load)
    {
        _stamp = stamp;
        _load = load;
    }

    public T? Get()
    {
        lock (_gate)
        {
            var key = _stamp();
            if (key is null)
            {
                _value = null;
                _key = null;
                return null;
            }
            if (_value is not null && key == _key) return _value;
            _value = _load();
            _key = key;
            return _value;
        }
    }

    /// <summary>The current value, or null while another thread is loading or resetting it.</summary>
    public T? Peek()
    {
        if (!Monitor.TryEnter(_gate)) return null;
        try { return _value is not null && _stamp() == _key ? _value : null; }
        finally { Monitor.Exit(_gate); }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _value = null;
            _key = null;
        }
    }
}

public static class StaticDataServices
{
    /// <summary>
    /// The data folder options and one instance of every data-set cache, shared by the engine, the tools and
    /// the desktop. With the process-wide <see cref="DataPaths.Current"/> these also back the static helpers
    /// kept for compatibility (<see cref="DangerBaseline.Load"/>, <see cref="WormholeData.Load"/>).
    /// Needs <see cref="SdeService"/> registered.
    /// </summary>
    public static IServiceCollection AddDataServices(this IServiceCollection services, DataPathOptions paths)
    {
        var shared = ReferenceEquals(paths, DataPaths.Current);
        var danger = new DangerBaselineStore(paths);
        var wormholes = new WormholeStore(paths);
        if (shared)
        {
            DangerBaselineStore.Shared = danger;
            WormholeStore.Shared = wormholes;
        }
        services.AddSingleton(paths);
        services.AddSingleton(danger);
        services.AddSingleton(sp =>
        {
            wormholes.StartMissingDownload = Setup.McpDataSetup.DownloadStarter(sp);
            return wormholes;
        });
        services.AddSingleton(sp =>
        {
            var npcs = new NpcCatalogStore(sp.GetRequiredService<SdeService>());
            if (shared) NpcCatalogStore.Shared = npcs;
            return npcs;
        });
        services.AddSingleton<EpicArcStore>();
        services.AddSingleton<IStaticDataCache>(danger);
        services.AddSingleton<IStaticDataCache>(sp => sp.GetRequiredService<WormholeStore>());
        services.AddSingleton<IStaticDataCache>(sp => sp.GetRequiredService<NpcCatalogStore>());
        services.AddSingleton<IStaticDataCache>(sp => sp.GetRequiredService<EpicArcStore>());
        return services;
    }
}
