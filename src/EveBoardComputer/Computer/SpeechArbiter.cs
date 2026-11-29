namespace EveBoardComputer.Computer;

/// <summary>
/// Decides what the board computer says and when, so it speaks only when it matters
/// (the top complaint about Elite Dangerous voice companions is chatter and a backed-up queue):
/// <list type="bullet">
/// <item>Urgent (2): spoken at once and may cut off a lesser line; expires after 30 s.</item>
/// <item>Notable (1): waits for a quiet moment (no urgent line for a few seconds, not in combat),
/// expires after 2 minutes, and a pile of them becomes one summary sentence.</item>
/// <item>Info (0): never spoken; kept for the next briefing.</item>
/// <item>Test phrases ("say") are spoken as written and never expire.</item>
/// </list>
/// Pure logic (no audio, no clock of its own) so it can be tested.
/// </summary>
public sealed class SpeechArbiter
{
    public sealed record Item(string Text, int Priority, string Kind, DateTime At);

    public static readonly TimeSpan UrgentLife = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan NotableLife = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan BurstWindow = TimeSpan.FromMilliseconds(400);
    /// <summary>Urgent lines of one event arrive together (one combat-log pass): a short window keeps them fast.</summary>
    public static readonly TimeSpan UrgentBurstWindow = TimeSpan.FromMilliseconds(60);
    public static readonly TimeSpan QuietAfterUrgent = TimeSpan.FromSeconds(6);
    /// <summary>A "say" line (Claude, the phone, tests) that could not be spoken within this is dropped.</summary>
    public static readonly TimeSpan SayLife = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Too old to speak, judged by when it was raised (not when it reached the speech loop):
    /// an urgent line after 30 s, a notable one after 2 minutes, a "say" line after a minute.
    /// Info lines are never spoken, so they still go to the briefing digest.
    /// </summary>
    public static bool Stale(Item item, DateTime now)
    {
        if (item.Priority <= 0 && item.Kind != "say") return false;
        var life = item.Kind == "say" ? SayLife : item.Priority >= 2 ? UrgentLife : NotableLife;
        return now - item.At > life;
    }

    private readonly List<Item> _queue = [];
    private readonly List<Item> _digest = [];
    private readonly object _lock = new();
    private DateTime _lastUrgent = DateTime.MinValue;

    /// <summary>Queue a line. Returns true when it should interrupt whatever is playing.</summary>
    public bool Add(Item item, int playingPriority)
    {
        lock (_lock)
        {
            if (item.Priority <= 0 && item.Kind != "say")
            {
                _digest.Add(item);
                if (_digest.Count > 200) _digest.RemoveAt(0);
                return false;
            }
            _queue.Add(item);
            return item.Priority >= 2 && playingPriority is >= 0 and < 2;
        }
    }

    /// <summary>Lines to speak now, in order (empty when nothing is due).</summary>
    public List<(string Text, int Priority)> Take(DateTime now, bool inCombat)
    {
        lock (_lock)
        {
            _queue.RemoveAll(i => i.Kind != "say" && now - i.At > (i.Priority >= 2 ? UrgentLife : NotableLife));
            // Let a burst finish arriving, then speak it as a whole
            if (_queue.Count == 0 || now - _queue.Max(i => i.At) < Window())
                return [];

            var urgent = _queue.Where(i => i.Priority >= 2 || i.Kind == "say").ToList();
            var quiet = !inCombat && now - _lastUrgent >= QuietAfterUrgent && urgent.Count == 0;
            var notable = quiet ? _queue.Where(i => i.Priority == 1 && i.Kind != "say").ToList() : [];
            var due = urgent.Concat(notable).ToList();
            if (due.Count == 0)
                return [];
            foreach (var i in due) _queue.Remove(i);
            if (urgent.Any(i => i.Priority >= 2))
                _lastUrgent = now;
            return Compose(due);
        }
    }

    /// <summary>How long the speaker should wait before asking again: until the current burst settles, else a second.</summary>
    public TimeSpan WaitHint(DateTime now)
    {
        lock (_lock)
        {
            if (_queue.Count == 0) return TimeSpan.FromSeconds(1);
            var left = _queue.Max(i => i.At) + Window() - now;
            return left > TimeSpan.Zero ? left + TimeSpan.FromMilliseconds(5) : TimeSpan.FromSeconds(1);
        }
    }

    private TimeSpan Window() => _queue.Any(i => i.Priority >= 2) ? UrgentBurstWindow : BurstWindow;

    /// <summary>Info-level items since <paramref name="since"/>, for briefings.</summary>
    public List<Item> Digest(DateTime since)
    {
        lock (_lock)
            return _digest.Where(i => i.At >= since).ToList();
    }

    public int Pending
    {
        get { lock (_lock) return _queue.Count; }
    }

    /// <summary>
    /// Urgent lines one by one (up to three); a pile of lesser alerts becomes one short
    /// summary sentence. Test phrases are always spoken individually.
    /// </summary>
    internal static List<(string Text, int Priority)> Compose(List<Item> batch)
    {
        var lines = new List<(string, int)>();
        lines.AddRange(batch.Where(b => b.Kind == "say").Select(b => (b.Text, b.Priority)));
        var alerts = batch.Where(b => b.Kind != "say").ToList();
        var urgent = alerts.Where(b => b.Priority >= 2).ToList();
        lines.AddRange(urgent.Take(3).Select(u => (u.Text, u.Priority)));
        var rest = alerts.Where(b => b.Priority < 2).Concat(urgent.Skip(3)).ToList();
        if (rest.Count <= 2)
            lines.AddRange(rest.Select(r => (r.Text, r.Priority)));
        else
        {
            var parts = rest.GroupBy(r => r.Kind).Select(g => g.Count() == 1 ? g.First().Text.TrimEnd('.')
                : $"{g.Count()} {Plural(g.Key)}").ToList();
            lines.Add((string.Join(". ", parts) + ".", rest.Max(r => r.Priority)));
        }
        return lines;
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
