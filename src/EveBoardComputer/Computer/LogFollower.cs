namespace EveBoardComputer.Computer;

/// <summary>
/// The log files worth reading in one folder (chat or game logs). Listing the folder costs more
/// every year of logs, so it is listed only every <see cref="RescanEvery"/> or when a
/// FileSystemWatcher says a file was created; between listings only the tracked files are looked
/// at (their length, through <see cref="FileInfo.Refresh"/>). Change events are not used for
/// growth: NTFS reports them late or not at all for files EVE holds open.
/// </summary>
internal sealed class LogFollower : IDisposable
{
    public static readonly TimeSpan RescanEvery = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);
    /// <summary>A file created since the last listing and smaller than this is read from its start (a login's first lines).</summary>
    public const long ReadFromStartBelow = 64 * 1024;

    public sealed class Tracked(FileInfo file, bool fromStart, DateTime seen)
    {
        public FileInfo File { get; } = file;
        /// <summary>Created after the follower started looking: its first lines are new, read them.</summary>
        public bool FromStart { get; } = fromStart;
        internal long Length = file.Length;
        /// <summary>When this follower last saw it grow (the folder's write times lag for files held open).</summary>
        internal DateTime LastGrowth = seen;
    }

    private readonly string _folder;
    private readonly string _pattern;
    private readonly Dictionary<string, Tracked> _files = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private volatile bool _created;
    private bool _watcherFailed;
    private DateTime _scannedAt = DateTime.MinValue;
    private bool _scannedOnce;

    public LogFollower(string folder, string pattern = "*.txt")
    {
        _folder = folder;
        _pattern = pattern;
    }

    /// <summary>Listings so far (for tests and the log).</summary>
    public int Scans { get; private set; }

    /// <summary>Should the folder be listed now?</summary>
    internal static bool RescanDue(DateTime lastScan, DateTime now, bool created)
        => created || now - lastScan >= RescanEvery || now < lastScan;

    /// <summary>Stop following a file: neither the folder nor this follower saw it written for <see cref="MaxAge"/>.</summary>
    internal static bool Expired(DateTime lastWrite, DateTime lastGrowth, DateTime now)
        => now - lastWrite > MaxAge && now - lastGrowth > MaxAge;

    /// <summary>
    /// The tracked files, after a listing if one is due. <paramref name="added"/> gets the files
    /// new since the last call, <paramref name="dropped"/> the full paths no longer followed.
    /// </summary>
    public IReadOnlyCollection<Tracked> Poll(DateTime now, List<Tracked>? added = null, List<string>? dropped = null)
    {
        if (!Directory.Exists(_folder))
        {
            foreach (var path in _files.Keys) dropped?.Add(path);
            _files.Clear();
            Dispose(); // a recreated folder needs a new watcher
            _watcherFailed = false;
            _scannedOnce = false;
            return [];
        }
        EnsureWatcher();
        if (RescanDue(_scannedAt, now, _created))
            Scan(now, added, dropped);
        return _files.Values;
    }

    private void Scan(DateTime now, List<Tracked>? added, List<string>? dropped)
    {
        _created = false;
        var previous = _scannedAt;
        _scannedAt = now;
        Scans++;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in new DirectoryInfo(_folder).EnumerateFiles(_pattern))
            {
                present.Add(file.FullName);
                if (_files.TryGetValue(file.FullName, out var known))
                {
                    if (file.Length != known.Length) { known.Length = file.Length; known.LastGrowth = now; }
                    if (Expired(file.LastWriteTimeUtc, known.LastGrowth, now))
                    {
                        _files.Remove(file.FullName);
                        dropped?.Add(file.FullName);
                    }
                    continue;
                }
                if (now - file.LastWriteTimeUtc > MaxAge)
                    continue;
                // Created since the previous listing (a login): read it from the start, so the session's
                // first lines (undock, first shots) are not skipped. The first listing starts at the end.
                var fresh = _scannedOnce && file.CreationTimeUtc >= previous.AddSeconds(-2) && file.Length < ReadFromStartBelow;
                var tracked = new Tracked(file, fresh, now);
                _files[file.FullName] = tracked;
                added?.Add(tracked);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // the folder went away mid-listing: keep what is known, try again next time
        }
        foreach (var gone in _files.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _files.Remove(gone);
            dropped?.Add(gone);
        }
        _scannedOnce = true;
    }

    /// <summary>Note growth seen between listings (keeps a long session's file from expiring).</summary>
    /// <returns>Whether the (refreshed) file changed length since last noted.</returns>
    public static bool Grew(Tracked t, DateTime now)
    {
        var length = t.File.Exists ? t.File.Length : 0;
        if (length == t.Length) return false;
        t.Length = length;
        t.LastGrowth = now;
        return true;
    }

    private void EnsureWatcher()
    {
        if (_watcher is not null || _watcherFailed) return;
        try
        {
            _watcher = new FileSystemWatcher(_folder, _pattern) { NotifyFilter = NotifyFilters.FileName, IncludeSubdirectories = false };
            _watcher.Created += (_, _) => _created = true;
            _watcher.Renamed += (_, _) => _created = true;
            _watcher.Error += (_, _) => _created = true; // buffer overflow: list again to be safe
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            _watcher?.Dispose();
            _watcher = null;
            _watcherFailed = true; // periodic listings still find new files
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
    }
}
