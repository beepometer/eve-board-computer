using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EveBoardComputer.Logs;

/// <summary>Where the EVE client writes its logs (Documents\EVE\logs by default).</summary>
public sealed class EveLogOptions
{
    public string? Path { get; set; }

    public string ResolvedPath => string.IsNullOrWhiteSpace(Path)
        ? System.IO.Path.Combine(OperatingSystem.IsMacOS()
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents")
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "EVE", "logs")
        : Path;
}

public enum LogKind { Game, Chat, Market, Fleet }

/// <summary>One log file: who wrote it, when, and (for chat) which channel.</summary>
public sealed record LogFileInfo(
    string File, LogKind Kind, string? Listener, string? Channel, DateTime? SessionStarted,
    DateTime LastWriteUtc, long SizeBytes, long? CharacterId);

/// <summary>A timestamped line; times are EVE time (UTC).</summary>
public sealed record LogLine(DateTime Time, string? Category, string? Speaker, string Text);

/// <summary>
/// Read-only access to the EVE client's local log files. Never writes, and
/// opens files with full sharing so it is safe while the client is running.
/// File names from callers are reduced to a bare name inside the log folder.
/// </summary>
public sealed partial class EveLogService
{
    private readonly string _root;

    public EveLogService(EveLogOptions options) => _root = options.ResolvedPath;

    public string Root => _root;

    private static string Folder(LogKind kind) => kind switch
    {
        LogKind.Game => "Gamelogs",
        LogKind.Chat => "Chatlogs",
        LogKind.Market => "Marketlogs",
        LogKind.Fleet => "Fleetlogs",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public bool Exists => Directory.Exists(_root);

    internal enum GameLogState { Waiting, Detected, Unreadable }

    /// <summary>Newest readable game log for this pilot. A quiet or docked client may have no recent lines.</summary>
    internal (GameLogState State, DateTime? LastWrite) GameLogReadiness(long characterId, string name)
    {
        var unreadable = false;
        try
        {
            var dir = new DirectoryInfo(System.IO.Path.Combine(_root, Folder(LogKind.Game)));
            foreach (var file in dir.EnumerateFiles("*.txt").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                var id = GameLogCharacterId(file.Name);
                if (id is not null && id != characterId) continue;
                try
                {
                    var log = Describe(file, LogKind.Game);
                    if (log.SizeBytes > 0 && (id == characterId || string.Equals(log.Listener, name, StringComparison.OrdinalIgnoreCase)))
                        return (GameLogState.Detected, log.LastWriteUtc);
                }
                catch (FileNotFoundException) { } // The log was moved during the scan.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable = true; }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable = true; }
        return (unreadable ? GameLogState.Unreadable : GameLogState.Waiting, null);
    }

    /// <summary>The pilot ID in a gamelog named like 20261128_230352_90000001.txt.</summary>
    internal static long? GameLogCharacterId(string fileName)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
        var i = stem.LastIndexOf('_');
        return i > 0 && stem.Count(c => c == '_') >= 2 && long.TryParse(stem[(i + 1)..], out var id) ? id : null;
    }

    /// <summary>Log files of the given kinds, newest first.</summary>
    public List<LogFileInfo> ListFiles(IEnumerable<LogKind> kinds, int limit = 50)
        => DescribeFiles(FindFiles(kinds).Take(limit)).ToList();

    private IEnumerable<LogFileInfo> DescribeFiles(IEnumerable<FileInfo> files)
    {
        foreach (var file in files)
        {
            LogFileInfo info;
            try { info = Describe(file); }
            catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            yield return info;
        }
    }

    internal FileInfo[] FindFiles(IEnumerable<LogKind> kinds)
    {
        var files = new List<FileInfo>();
        foreach (var kind in kinds)
        {
            var dir = new DirectoryInfo(System.IO.Path.Combine(_root, Folder(kind)));
            if (dir.Exists)
                files.AddRange(dir.EnumerateFiles("*.txt"));
        }
        return files
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenBy(f => f.FullName, StringComparer.Ordinal)
            .ToArray();
    }

    internal LogFileInfo Describe(FileInfo file) => Describe(file, KindOf(file));

    private LogKind KindOf(FileInfo f)
    {
        var parent = f.Directory?.Name ?? "";
        foreach (var kind in Enum.GetValues<LogKind>())
            if (parent.Equals(Folder(kind), StringComparison.OrdinalIgnoreCase))
                return kind;
        throw new InvalidOperationException($"Not a log folder: {parent}");
    }

    /// <summary>Resolve a caller-supplied file name to a file inside the kind's folder.</summary>
    public FileInfo Resolve(LogKind kind, string fileName)
    {
        var bare = System.IO.Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(bare) || bare != fileName.Trim() || fileName.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("Give a bare file name as listed by eve_logs_list.", nameof(fileName));
        var file = new FileInfo(System.IO.Path.Combine(_root, Folder(kind), bare));
        if (!file.Exists)
            throw new ArgumentException($"No {kind.ToString().ToLowerInvariant()} log named '{bare}'.", nameof(fileName));
        return file;
    }

    public LogFileInfo Describe(FileInfo file, LogKind kind)
    {
        string? listener = null, channel = null;
        DateTime? started = null;
        if (kind is LogKind.Game or LogKind.Chat)
        {
            foreach (var line in ReadLines(file).Take(15))
            {
                var m = HeaderLine().Match(line);
                if (!m.Success)
                    continue;
                var value = m.Groups[2].Value.Trim();
                switch (m.Groups[1].Value.ToLowerInvariant())
                {
                    case "listener": listener = value; break;
                    case "channel name": channel = value; break;
                    case "session started": started = ParseTime(value); break;
                }
            }
        }
        else if (kind is LogKind.Market)
        {
            // "<Region>-<Item>-<yyyy.MM.dd HHmmss>.txt"
            var m = MarketFileName().Match(file.Name);
            if (m.Success)
            {
                channel = $"{m.Groups[1].Value} / {m.Groups[2].Value}";
                started = DateTime.TryParseExact(m.Groups[3].Value, "yyyy.MM.dd HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
            }
        }

        var idMatch = CharacterIdSuffix().Match(file.Name);
        long? charId = idMatch.Success && long.TryParse(idMatch.Groups[1].Value, NumberStyles.None,
            CultureInfo.InvariantCulture, out var id) ? id : null;
        return new LogFileInfo(file.Name, kind, listener, channel, started, file.LastWriteTimeUtc, file.Length, charId);
    }

    /// <summary>Timestamped lines of a game or chat log, tags stripped.</summary>
    public IEnumerable<LogLine> ReadEntries(FileInfo file, LogKind kind)
        => ReadEntries(file, kind, skipMissing: false);

    private static IEnumerable<LogLine> ReadEntries(FileInfo file, LogKind kind, bool skipMissing)
    {
        LogLine? current = null;
        foreach (var raw in ReadLines(file, skipMissing))
        {
            var m = EntryLine().Match(raw);
            if (!m.Success)
            {
                // Multi-line chat messages continue on following lines
                if (current is not null && kind == LogKind.Chat && raw.Length > 0 && !raw.TrimStart().StartsWith("---"))
                    current = current with { Text = current.Text + "\n" + StripTags(raw) };
                continue;
            }
            if (current is not null)
                yield return current;

            current = null;
            if (ParseTime(m.Groups[1].Value) is not { } time)
                continue;
            var rest = m.Groups[2].Value;
            if (kind == LogKind.Game)
            {
                current = ParseGameEntry(time, rest);
            }
            else
            {
                var sep = rest.IndexOf(" > ", StringComparison.Ordinal);
                current = sep > 0
                    ? new LogLine(time, null, rest[..sep].Trim(), StripTags(rest[(sep + 3)..]))
                    : new LogLine(time, null, null, StripTags(rest));
            }
        }
        if (current is not null)
            yield return current;
    }

    /// <summary>Read a market export (CSV written by the in-game market window's Export button).</summary>
    public List<MarketExportRow> ReadMarketExport(FileInfo file)
    {
        var rows = new List<MarketExportRow>();
        string[]? header = null;
        foreach (var line in ReadLines(file))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var cells = line.TrimEnd(',').Split(',');
            if (header is null)
            {
                header = cells.Select(c => c.Trim()).ToArray();
                continue;
            }
            string Cell(string name)
            {
                var i = Array.FindIndex(header, h => h.Equals(name, StringComparison.OrdinalIgnoreCase));
                return i >= 0 && i < cells.Length ? cells[i].Trim() : "";
            }
            bool Int(string name, out long value) => long.TryParse(Cell(name),
                NumberStyles.Integer | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
            if (!double.TryParse(Cell("price"), NumberStyles.Float, CultureInfo.InvariantCulture, out var price)
                || !double.IsFinite(price) || price <= 0
                || !bool.TryParse(Cell("bid"), out var isBuy)
                || !Int("volRemaining", out var volume) || volume <= 0
                || !Int("minVolume", out var minimum) || minimum <= 0
                || !Int("range", out var range) || range is < int.MinValue or > int.MaxValue
                || !Int("stationID", out var station) || station <= 0
                || !Int("solarSystemID", out var system) || system <= 0
                || !Int("jumps", out var jumps) || jumps is < int.MinValue or > int.MaxValue
                || !Int("typeID", out var type) || type <= 0)
                continue;

            rows.Add(new MarketExportRow(price, volume, minimum, isBuy, (int)range, station, system, (int)jumps, type));
        }
        return rows;
    }

    // ---- low-level helpers ----

    private static IEnumerable<string> ReadLines(FileInfo file, bool skipMissing = false)
    {
        // The client keeps logs open while it runs: share everything, never lock
        FileStream stream;
        try { stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (IOException ex) when (skipMissing && ex is FileNotFoundException or DirectoryNotFoundException) { yield break; }
        // Chat logs are UTF-16 LE with BOM; game logs are BOM-less UTF-8/ASCII
        using (stream)
        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            while (reader.ReadLine() is { } line)
                yield return line.Replace("\uFEFF", "");
        }
    }

    internal static string StripTags(string text)
        => System.Net.WebUtility.HtmlDecode(Tag().Replace(text, "")).Trim();

    internal static LogLine? ParseGameLine(string raw)
    {
        var line = EntryLine().Match(raw);
        return line.Success && ParseTime(line.Groups[1].Value) is { } time
            ? ParseGameEntry(time, line.Groups[2].Value) : null;
    }

    private static LogLine ParseGameEntry(DateTime time, string rest)
    {
        var category = GameCategory().Match(rest);
        return category.Success
            ? new LogLine(time, category.Groups[1].Value.ToLowerInvariant(), null, StripTags(category.Groups[2].Value))
            : new LogLine(time, null, null, StripTags(rest));
    }

    internal static DateTime? ParseTime(string text)
        => DateTime.TryParseExact(text.Trim(), "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    [GeneratedRegex(@"^\s*(Listener|Channel Name|Session Started)\s*:\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"^\s*\[\s*(\d{4}\.\d\d\.\d\d \d\d:\d\d:\d\d)\s*\]\s?(.*)$")]
    private static partial Regex EntryLine();

    [GeneratedRegex(@"^\((\w+)\)\s*(.*)$")]
    private static partial Regex GameCategory();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"(?:^|_)\d{8}_\d{6}_(\d{6,})\.txt$")]
    private static partial Regex CharacterIdSuffix();

    [GeneratedRegex(@"^(.+?)-(.+)-(\d{4}\.\d\d\.\d\d \d{6})\.txt$")]
    private static partial Regex MarketFileName();

    internal const int GameFileScanLimit = 1000;

    internal sealed record SourcedLine(LogLine Line, string File, string? Listener);

    internal IEnumerable<SourcedLine> GameLines(string? file, double hours, string? character)
    {
        var files = GameSources(file, hours, character, out var cutoff);
        return files.SelectMany(f => GameLines(f, cutoff));
    }

    internal IEnumerable<LogFileInfo> GameSources(string? file, double hours, string? character, out DateTime? cutoff)
    {
        IEnumerable<LogFileInfo> files;
        cutoff = null;
        if (!string.IsNullOrWhiteSpace(file))
            files = [Describe(Resolve(LogKind.Game, file), LogKind.Game)];
        else
        {
            if (hours <= 0)
                throw new ArgumentException("hours must be positive.", nameof(hours));
            cutoff = DateTime.UtcNow.AddHours(-Math.Min(hours, 24 * 90));
            var since = cutoff.Value;
            files = DescribeFiles(FindFiles([LogKind.Game]).Where(f => f.LastWriteTimeUtc >= since).Take(GameFileScanLimit));
        }

        if (!string.IsNullOrWhiteSpace(character))
            files = files.Where(f => string.Equals(f.Listener, character.Trim(), StringComparison.OrdinalIgnoreCase));

        // Keep file order deterministic when event times tie
        return files.OrderBy(f => f.SessionStarted ?? f.LastWriteUtc).ThenBy(f => f.File, StringComparer.Ordinal);
    }

    internal IEnumerable<SourcedLine> GameLines(LogFileInfo file, DateTime? cutoff)
    {
        // A scanned file may disappear before the entry read. Let the open handle that race.
        var skipMissing = cutoff is not null;
        var source = skipMissing
            ? new FileInfo(System.IO.Path.Combine(_root, Folder(LogKind.Game), file.File))
            : Resolve(LogKind.Game, file.File);
        return ReadEntries(source, LogKind.Game, skipMissing)
            .Where(line => cutoff is null || line.Time >= cutoff)
            .Select(line => new SourcedLine(line, file.File, file.Listener));
    }
}

public sealed record MarketExportRow(
    double Price, long VolumeRemaining, long MinVolume, bool IsBuy, int Range,
    long StationId, long SystemId, int Jumps, long TypeId);
