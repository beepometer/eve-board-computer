namespace EveBoardComputer.Computer;

/// <summary>
/// Batches urgent alerts and explicit "say" lines for playback. Priority 2 or higher can
/// interrupt lower-priority speech. Alerts normally expire after 30 seconds.
/// </summary>
public sealed class SpeechArbiter
{
    public sealed record Item(string Text, int Priority, string Kind, DateTime At)
    {
        internal DateTime? Expires { get; init; }
        internal Func<bool>? IsCurrent { get; init; }
        // Playback runs this outside the queue lock.
        internal Func<bool>? IsCurrentAtPlayback { get; init; }
    }

    internal sealed record Line(string Text, int Priority, Func<bool>? IsCurrent = null);

    public static readonly TimeSpan UrgentLife = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan BurstWindow = TimeSpan.FromMilliseconds(400);
    /// <summary>Urgent lines of one event arrive together (one combat-log pass): a short window keeps them fast.</summary>
    public static readonly TimeSpan UrgentBurstWindow = TimeSpan.FromMilliseconds(60);
    /// <summary>A "say" line (MCP or tests) that could not be spoken within this is dropped.</summary>
    public static readonly TimeSpan SayLife = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Expiry is measured from when a line was raised. Alerts get 30 seconds by default,
    /// and "say" lines have one minute to reach the queue.
    /// </summary>
    public static bool Stale(Item item, DateTime now)
    {
        if (item.Expires is { } expires) return now >= expires || item.IsCurrent?.Invoke() == false;
        var life = item.Kind == "say" ? SayLife : UrgentLife;
        return now - item.At > life;
    }

    private readonly List<Item> _queue = [];
    private readonly object _lock = new();
    private long _headVersion;

    /// <summary>Queue a line. Returns true when it should interrupt whatever is playing.</summary>
    public bool Add(Item item, int playingPriority)
    {
        if (item.Priority < 2 && item.Kind != "say") return false;
        lock (_lock)
        {
            _queue.Add(item);
            return item.Priority >= 2 && playingPriority is >= 0 and < 2;
        }
    }

    /// <summary>Lines to speak now, in order (empty when nothing is due).</summary>
    public List<(string Text, int Priority)> Take(DateTime now)
        => TakeForPlayback(now).Select(line => (line.Text, line.Priority)).ToList();

    internal List<Line> TakeForPlayback(DateTime now)
    {
        List<Item> pending;
        long version;
        lock (_lock)
        {
            if (_queue.Count == 0) return [];
            pending = [.. _queue];
            version = _headVersion;
        }

        // Validate this burst outside the lock. Intake appends the next burst while we check.
        var snapshotCount = pending.Count;
        pending.RemoveAll(i => i.Kind != "say" && Stale(i, now));
        List<Item> due = [];
        lock (_lock)
        {
            if (version != _headVersion) return []; // Cleared or consumed by another Take.
            if (pending.Count > 0 && now - pending.Max(i => i.At) >= Window(pending))
            {
                due = pending;
                pending = [];
            }

            if (pending.Count != snapshotCount)
            {
                _queue.RemoveRange(0, snapshotCount);
                _queue.InsertRange(0, pending);
                _headVersion++;
            }
        }
        return Compose(due);
    }

    /// <summary>How long the speaker should wait before asking again: until the current burst settles, else a second.</summary>
    public TimeSpan WaitHint(DateTime now)
    {
        lock (_lock)
        {
            if (_queue.Count == 0) return TimeSpan.FromSeconds(1);
            var left = _queue.Max(i => i.At) + Window(_queue) - now;
            return left > TimeSpan.Zero ? left + TimeSpan.FromMilliseconds(5) : TimeSpan.FromSeconds(1);
        }
    }

    private static TimeSpan Window(List<Item> burst) => burst.Any(i => i.Priority >= 2) ? UrgentBurstWindow : BurstWindow;

    public int Pending
    {
        get { lock (_lock) return _queue.Count; }
    }

    internal void Clear()
    {
        lock (_lock)
        {
            _queue.Clear();
            _headVersion++;
        }
    }

    /// <summary>
    /// Combat calls, test phrases and the first three other urgent lines are spoken individually.
    /// A pile of remaining alerts becomes one short summary sentence.
    /// </summary>
    internal static List<Line> Compose(List<Item> batch)
    {
        var lines = new List<Line>();
        lines.AddRange(batch.Where(b => b.Kind == "say").Select(ToLine));
        lines.AddRange(batch.Where(b => b.Kind == "combat").Select(ToLine));
        var alerts = batch.Where(b => b.Kind is not ("say" or "combat")).ToList();
        lines.AddRange(alerts.Take(3).Select(ToLine));
        var rest = alerts.Skip(3).ToList();
        if (rest.Count <= 2)
            lines.AddRange(rest.Select(ToLine));
        else
        {
            var parts = rest.GroupBy(r => r.Kind).Select(g => g.Count() == 1 ? g.First().Text.TrimEnd('.')
                : $"{g.Count()} {Plural(g.Key)}").ToList();
            lines.Add(new(string.Join(". ", parts) + ".", rest.Max(r => r.Priority),
                rest.Any(item => CheckAtPlayback(item) is not null) ? () => rest.All(item => CheckAtPlayback(item)?.Invoke() != false) : null));
        }
        return lines;

        static Line ToLine(Item item) => new(item.Text, item.Priority, CheckAtPlayback(item));
        static Func<bool>? CheckAtPlayback(Item item) => item.IsCurrentAtPlayback ?? item.IsCurrent;
    }

    private static string Plural(string kind) => kind switch
    {
        "kill" => "kills nearby",
        "intel" => "intel reports",
        "market" => "market alerts",
        "industry" => "industry jobs ready",
        _ => "alerts"
    };
}
