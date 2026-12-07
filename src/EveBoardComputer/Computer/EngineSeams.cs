using System.Text;
using EveBoardComputer.Logs;
using EveBoardComputer.Models;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

// Where the engine meets the outside world. Each has one real implementation (below) and fakes in
// the tests, so a recorded fight (game log, chat log, killfeed) can be replayed into alerts.

/// <summary>Where spoken lines go (the <see cref="SpeechService"/> queue in the app).</summary>
public interface ISpeechOutput
{
    bool AlertsMuted => false;
    void Enqueue(SpeechArbiter.Item item);
}

/// <summary>zKillboard's live feed (R2Z2): one kill per sequence number.</summary>
public interface IKillFeed
{
    /// <summary>A recent advertised sequence and any provider-guaranteed kill-time watermark.</summary>
    Task<KillFeedHead> LiveSequenceAsync(CancellationToken ct);

    /// <summary>The numbered kill or a timestamped observation that the file is absent. Throws <see cref="ZkillBusyException"/> when told to back off.</summary>
    Task<KillFeedRead> LiveKillAsync(long sequence, CancellationToken ct);
}

public interface IEveKillFeed
{
    Task<EveKillPage> PollAsync(long after, CancellationToken ct);
}

public interface IEveKillStream
{
    IAsyncEnumerable<EveKillEntry> ReadAsync(long after, Action connected, CancellationToken ct);
    Task<long?> HeadAsync(CancellationToken ct);
}

internal interface IEveKillRouteHistory
{
    Task<IReadOnlyList<LiveKill>> SearchAsync(long[] systems, DateTime from, DateTime through, CancellationToken ct);
}

public interface IKillmailStream
{
    Task<IReadOnlyList<LiveKill>> PollAsync(string queueId, CancellationToken ct);
}

public sealed record KillFeedHead(long Sequence, DateTime? CompleteThrough = null)
{
    // R2Z2 advertises an existing file to consume, before the end of the feed.
    internal long? FirstFile { get; init; }
}
public readonly record struct KillFeedRead(LiveKill? Kill, DateTime? AbsentAt = null);
public sealed record EveKillEntry(long Sequence, LiveKill? Kill);
public sealed record EveKillPage(long Head, IReadOnlyList<EveKillEntry> Entries, DateTime? CompleteThrough = null)
{
    public bool UnsequencedRows { get; init; }
    public DateTime? ObservedAt { get; init; }
}

public interface IKillHistory
{
    /// <summary>Returns an already checked part of the requested window without contacting the provider.</summary>
    KillHistoryWindow? Cached(long constellation, IReadOnlySet<long> systems, DateTime from, DateTime through) => null;

    /// <summary>Returns the whole window for this constellation, or null when it cannot yet be verified.</summary>
    Task<IReadOnlyList<LiveKill>?> FetchAsync(long constellation, IReadOnlySet<long> systems, DateTime from, DateTime through, CancellationToken ct);
}

public sealed record KillHistoryWindow(DateTime From, DateTime Through, IReadOnlyList<LiveKill> Kills);

/// <summary>One log file as a reader sees it (chat logs know their channel from the header).</summary>
public sealed record LogSourceFile(string Name, string? Channel = null, string? Listener = null, long? CharacterId = null);

/// <summary>New complete lines of one file.</summary>
public sealed record LogLines(LogSourceFile File, IReadOnlyList<string> Lines);

/// <summary>A file first seen in this read; <paramref name="FromStart"/>: created just now (a login), read from its first line.</summary>
public sealed record LogOpened(string Name, bool FromStart);

/// <summary>What one look at a log folder found.</summary>
public sealed record LogRead(IReadOnlyList<LogOpened> Opened, IReadOnlyList<LogLines> Lines)
{
    public static readonly LogRead Nothing = new([], []);
    internal IReadOnlySet<string>? Available { get; init; }
}

/// <summary>New lines from a log folder (chat or game logs), each file read on from where the last read stopped.</summary>
public interface ILogSource
{
    /// <param name="wanted">Which files to read now (chat: the intel channels); the others keep their place.</param>
    LogRead Read(DateTime now, Func<LogSourceFile, bool>? wanted = null);
}

/// <summary>Opens the log sources (one per kind, kept for the life of the engine).</summary>
public interface ILogSources
{
    ILogSource Open(LogKind kind);
}

/// <summary>The live feed from zKillboard.</summary>
public sealed class ZkillKillFeed(ZkillClient zkill) : IKillFeed
{
    public async Task<KillFeedHead> LiveSequenceAsync(CancellationToken ct)
    {
        var sequence = await zkill.LiveSequenceAsync(ct);
        return new(sequence) { FirstFile = sequence };
    }

    public Task<KillFeedRead> LiveKillAsync(long sequence, CancellationToken ct) => zkill.LiveKillAsync(sequence, ct);
}

/// <summary>The EVE client's log folders (Chatlogs in UTF-16 with a header naming the channel, Gamelogs in UTF-8).</summary>
public sealed class FolderLogSources(EveLogService logs) : ILogSources
{
    public ILogSource Open(LogKind kind) => kind == LogKind.Chat
        ? new FolderLogSource(System.IO.Path.Combine(logs.Root, "Chatlogs"), Encoding.Unicode, f => logs.Describe(f, LogKind.Chat))
        : new FolderLogSource(System.IO.Path.Combine(logs.Root, "Gamelogs"), Encoding.UTF8, null,
            gameListener: f => logs.Describe(f, LogKind.Game) is { SessionStarted: not null } header ? header.Listener : null);
}

/// <summary>
/// One log folder followed with <see cref="LogFollower"/>: new files start at their end (or their
/// start when created just now), each read returns only new complete lines.
/// </summary>
public sealed class FolderLogSource : ILogSource, IDisposable
{
    private readonly LogFollower _follower;
    private readonly Encoding _encoding;
    private readonly Func<FileInfo, LogFileInfo>? _describe;
    private readonly Func<FileInfo, string?>? _gameListener;
    private readonly Dictionary<string, LogTail> _tails = new(DataPathOptions.PathComparer);
    private readonly List<LogFollower.Tracked> _added = [];
    private readonly List<string> _dropped = [];
    private readonly object _lock = new();

    public FolderLogSource(string folder, Encoding encoding, Func<FileInfo, LogFileInfo>? describe,
        Func<FileInfo, string?>? gameListener = null)
    {
        _follower = new LogFollower(folder);
        _encoding = encoding;
        _describe = describe;
        _gameListener = gameListener;
    }

    public LogRead Read(DateTime now, Func<LogSourceFile, bool>? wanted = null)
    {
        lock (_lock)
        {
            _added.Clear(); _dropped.Clear();
            var files = _follower.Poll(now, _added, _dropped);
            foreach (var path in _dropped) _tails.Remove(path);
            var opened = new List<LogOpened>();
            foreach (var t in _added)
            {
                if (_tails.ContainsKey(t.File.FullName)) continue;
                var length = t.File.Length;
                var info = _describe?.Invoke(t.File);
                // Start at the end: only new lines matter (a file created just now: from its start)
                _tails[t.File.FullName] = new LogTail
                {
                    Offset = t.FromStart ? 0 : length, Channel = info?.Channel, Listener = info?.Listener,
                    CharacterId = info?.CharacterId, DescribedLength = length
                };
                opened.Add(new LogOpened(t.File.Name, t.FromStart));
            }
            var lines = new List<LogLines>();
            var available = _describe is null ? new HashSet<string>(DataPathOptions.PathComparer) : null;
            foreach (var t in files)
            {
                if (!_tails.TryGetValue(t.File.FullName, out var tail))
                    continue;
                if (_describe is not null && tail.Channel is null)
                {
                    // Seen the moment it was created, before EVE wrote the header: read it once it has grown
                    t.File.Refresh();
                    if (!t.File.Exists || t.File.Length == tail.DescribedLength) continue;
                    tail.DescribedLength = t.File.Length;
                    var info = _describe(t.File);
                    (tail.Channel, tail.Listener) = (info.Channel, info.Listener);
                    if (tail.Channel is null) continue;
                }
                try
                {
                    if (_gameListener is not null && tail.Listener is null
                        && EveLogService.GameLogCharacterId(t.File.Name) is not null)
                    {
                        t.File.Refresh();
                        if (t.File.Exists && t.File.Length > tail.Offset) tail.Listener = _gameListener(t.File);
                    }
                    var file = new LogSourceFile(t.File.Name, tail.Channel, tail.Listener, tail.CharacterId);
                    if (wanted is not null && !wanted(file)) continue;
                    var read = LogTail.ReadNew(t.File, tail, _encoding, out var changed, skipRewritten: _describe is null).ToList();
                    if (!changed) available?.Add(file.Name);
                    LogFollower.Grew(t, now);
                    if (read.Count > 0) lines.Add(new LogLines(file, read));
                }
                catch (Exception ex) when (_describe is null && ex is (IOException or UnauthorizedAccessException))
                {
                    // Leave the file out of coverage for this poll. Retry on the next read.
                }
            }
            return new LogRead(opened, lines) { Available = available };
        }
    }

    public void Dispose() => _follower.Dispose();
}
