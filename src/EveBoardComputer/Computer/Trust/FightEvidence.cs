namespace EveBoardComputer.Computer;

public sealed record FightDamage(DateTime At, long In, long Out);

public sealed record FightMarker(DateTime At, string Kind, DateTime? Until = null)
{
    internal const string Contact = "contact", Tackle = "tackle", Exit = "exit", Loss = "loss",
        LogGap = "log-gap", ShieldDepleted = "shield-depleted";

    internal string Label => Kind switch
    {
        Contact => "Contact", Tackle => "Tackle attempt", Exit => "Exit", Loss => "Ship destroyed",
        LogGap => "Log gap", ShieldDepleted => "Shield depleted (estimate)", _ => Kind
    };
}

public sealed record FightEvidence(DateTime Start, DateTime End, IReadOnlyList<FightDamage> Damage, IReadOnlyList<FightMarker> Markers)
{
    internal bool HasLogGap => Markers.Any(m => m.Kind == FightMarker.LogGap);
    internal long? DamageIn => HasLogGap || Damage.Count == 0 ? null : Damage.Sum(d => d.In);
    internal long? DamageOut => HasLogGap || Damage.Count == 0 ? null : Damage.Sum(d => d.Out);

    internal FightEvidence Through(DateTime end, string? ending)
    {
        var markers = Markers.Where(m => m.At <= end && m.Kind is not (FightMarker.Exit or FightMarker.Loss))
            .Select(m => m.Until > end ? m with { Until = end } : m).ToList();
        if (ending is not null) markers.Add(new(end, ending));
        return new(Start, end, Damage.Where(d => d.At <= end).ToList(), markers);
    }
}

// The parser writes to this under the FightState lock. Trust keeps the encounter's recording
// even if the parser has already moved on to another fight when it closes the review.
internal sealed class FightRecording
{
    private const int MaxSeconds = 3600;
    private sealed record Frame(long In = 0, long Out = 0, bool Contact = false, bool Tackle = false, bool ShieldDepleted = false);

    private readonly SortedDictionary<DateTime, Frame> _frames = [];
    private DateTime? _discardedThrough;

    internal PilotFix? Site { get; init; }
    internal DateTime Start { get; init; }
    internal DateTime? AbyssEntry { get; init; }
    internal AbyssExit? AbyssExit { get; set; }
    internal string? Ship { get; set; }
    internal DateTime? DockedAt { get; set; }
    internal readonly FightGaps LogGaps = new();
    internal DateTime LastCombat { get; private set; }

    internal void ObserveCombat(DateTime at)
    {
        if (at > LastCombat) LastCombat = at;
    }

    internal void Hit(DateTime at, long amount, bool incoming)
    {
        var frame = _frames.GetValueOrDefault(at) ?? new Frame();
        Put(at, incoming ? frame with { In = frame.In + amount } : frame with { Out = frame.Out + amount });
    }

    internal void Mark(DateTime at, string kind)
    {
        var frame = _frames.GetValueOrDefault(at) ?? new Frame();
        Put(at, kind switch
        {
            FightMarker.Contact => frame with { Contact = true },
            FightMarker.ShieldDepleted => frame with { ShieldDepleted = true },
            _ => frame with { Tackle = true }
        });
    }

    private void Put(DateTime at, Frame frame)
    {
        if (at <= _discardedThrough) return;
        _frames[at] = frame;
        if (_frames.Count <= MaxSeconds) return;
        _discardedThrough = _frames.First().Key;
        _frames.Remove(_discardedThrough.Value);
    }

    internal FightEvidence At(DateTime start, DateTime end, string? ending = null, DateTime? loggedThrough = null)
    {
        var damage = new List<FightDamage>();
        var marks = new List<FightMarker>();
        foreach (var (at, frame) in _frames)
        {
            if (at < start || at > end || at > loggedThrough) continue;
            if (frame.In > 0 || frame.Out > 0) damage.Add(new(at, frame.In, frame.Out));
            if (frame.Contact) marks.Add(new(at, FightMarker.Contact));
            if (frame.Tackle) marks.Add(new(at, FightMarker.Tackle));
            if (frame.ShieldDepleted) marks.Add(new(at, FightMarker.ShieldDepleted));
        }
        if (_discardedThrough is null && !marks.Any(m => m.Kind == FightMarker.Contact)) marks.Add(new(start, FightMarker.Contact));
        marks.AddRange(LogGaps.Between(start, end, FightMarker.LogGap));
        if (_discardedThrough is { } cut && cut >= start) marks.Add(new(start, FightMarker.LogGap, cut < end ? cut : end));
        if (ending is not null) marks.Add(new(end, ending));
        return new(start, end, damage, marks.OrderBy(m => m.At).ToList());
    }
}

internal enum AbyssOutcome { Left, LikelyLost, Lost }

internal sealed record AbyssExit(DateTime At, AbyssOutcome Outcome, Task<bool>? ShipSurvived)
{
    internal static readonly TimeSpan LossWindow = TimeSpan.FromMinutes(15);
    internal const string LikelyLost = "likely lost", Left = "left the Abyss";
}

internal sealed class FightGaps
{
    private readonly List<(DateTime Start, DateTime End)> _closed = [];
    internal DateTime? Open { get; private set; }

    internal DateTime Extend(DateTime last, DateTime now)
    {
        if (Open is not null) return now;
        var end = _closed.LastOrDefault().End;
        return end > last ? end : last;
    }

    internal void Observe(DateTime at, bool gap)
    {
        if (gap) Open ??= at;
        else if (Open is { } start)
        {
            _closed.Add((start, at < start ? start : at));
            Open = null;
        }
    }

    internal IEnumerable<FightMarker> Between(DateTime start, DateTime end, string kind)
    {
        foreach (var (from, through) in _closed)
            if (through >= start && from <= end)
                yield return new(from < start ? start : from, kind, through > end ? end : through);
        if (Open is { } at && at <= end) yield return new(at < start ? start : at, kind, end);
    }
}
