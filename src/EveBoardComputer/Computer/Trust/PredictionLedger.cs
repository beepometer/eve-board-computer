using System.Text;
using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>
/// The prediction ledger: open predictions in memory, settled ones as one JSON line each in
/// predictions.jsonl in the data folder (read back at start, so the Trust page keeps its history).
/// Open predictions are short-lived (minutes) and are not kept across a restart.
/// </summary>
public sealed class PredictionLedger
{
    public const string FileName = "predictions.jsonl";

    /// <summary>Settled predictions kept in memory (and read back from the file).</summary>
    public const int Keep = 5000;

    /// <summary>Open at once: more means something is raising far too much; the oldest are dropped.</summary>
    public const int MaxOpen = 200;

    private readonly string? _folder;
    private readonly object _lock = new();
    private readonly List<Prediction> _open = [];
    private readonly List<PredictionOutcome> _settled = [];
    private bool _loaded;

    /// <param name="folder">The data folder; null keeps everything in memory (tests, demo).</param>
    public PredictionLedger(string? folder) => _folder = folder;

    public string? Path => _folder is null ? null : System.IO.Path.Combine(_folder, FileName);

    /// <summary>Raised for each prediction once settled (outside the ledger's lock).</summary>
    public event Action<PredictionOutcome>? Settled;

    /// <summary>Evidence of the last minutes, offered to each new prediction: the killfeed often brings the kill before the intel report about it.</summary>
    public static readonly TimeSpan Recall = TimeSpan.FromMinutes(10);

    private readonly List<Evidence> _recent = [];

    /// <summary>Start following a prediction; evidence seen in the last <see cref="Recall"/> is offered to it first.</summary>
    public void Open(Prediction p)
    {
        PredictionOutcome? done = null;
        lock (_lock)
        {
            EnsureLoaded();
            if (_open.Any(o => o.Id == p.Id)) return;
            foreach (var e in _recent)
            {
                var step = PredictionRules.Resolve(p, e);
                if (step.Done is { } d) { done = d; break; }
                if (step.Updated is { } u) p = u;
            }
            if (done is null)
            {
                _open.Add(p);
                if (_open.Count > MaxOpen) _open.RemoveAt(0);
            }
            else
            {
                // Settled at once, but at the time it was made, not by an old clock
                done = done with { ResolvedAt = p.At > done.ResolvedAt ? p.At : done.ResolvedAt };
                Remember(done);
                Write(done);
            }
        }
        if (done is not null) Settled?.Invoke(done);
    }

    /// <summary>Offer one piece of evidence to every open prediction; returns those it settled (already written).</summary>
    public List<PredictionOutcome> Feed(Evidence e)
    {
        var done = new List<PredictionOutcome>();
        lock (_lock)
        {
            EnsureLoaded();
            if (e is not Evidence.Clock)
            {
                _recent.Add(e);
                _recent.RemoveAll(r => e.Time - r.Time > Recall);
            }
            for (var i = 0; i < _open.Count; i++)
            {
                var step = PredictionRules.Resolve(_open[i], e);
                if (step.Done is { } outcome)
                {
                    done.Add(outcome);
                    _open.RemoveAt(i--);
                }
                else if (step.Updated is { } updated)
                    _open[i] = updated;
            }
            foreach (var o in done)
            {
                Remember(o);
                Write(o);
            }
        }
        foreach (var o in done) Settled?.Invoke(o);
        return done;
    }

    public List<Prediction> Pending()
    {
        lock (_lock) return _open.ToList();
    }

    internal (Dictionary<string, PredictionOutcome> Settled, HashSet<string> Open)? CallStatus()
    {
        lock (_lock)
        {
            EnsureLoaded();
            if (!_loaded) return null;
            return (_settled.GroupBy(o => o.Prediction.Id).ToDictionary(g => g.Key, g => g.Last()),
                _open.Select(p => p.Id).ToHashSet());
        }
    }

    /// <summary>Settled predictions, oldest first.</summary>
    public List<PredictionOutcome> Outcomes(DateTime? since = null)
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _settled.Where(o => since is null || o.Prediction.At >= since).ToList();
        }
    }

    /// <summary>Screenshots and tests: replace the history (nothing written).</summary>
    internal void ReplaceOutcomes(IEnumerable<PredictionOutcome> outcomes)
    {
        lock (_lock)
        {
            _loaded = true;
            _settled.Clear();
            _settled.AddRange(outcomes);
        }
    }

    public static string ToLine(PredictionOutcome o) => JsonSerializer.Serialize(o, AlertJournal.LineJson);

    public static PredictionOutcome? FromLine(string line)
    {
        try { return JsonSerializer.Deserialize<PredictionOutcome>(line, AlertJournal.LineJson); }
        catch (JsonException) { return null; }
    }

    private void Remember(PredictionOutcome o)
    {
        _settled.Add(o);
        if (_settled.Count > Keep) _settled.RemoveRange(0, _settled.Count - Keep);
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        if (Path is not { } path)
        {
            _loaded = true;
            return;
        }
        var loaded = new Queue<PredictionOutcome>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
                if (line.Length > 0 && FromLine(line) is { Prediction: not null } o)
                {
                    loaded.Enqueue(o);
                    if (loaded.Count > Keep) loaded.Dequeue();
                }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var recorded = loaded.Select(o => o.Prediction.Id).ToHashSet();
        _settled.InsertRange(0, loaded);
        // Some outcomes may have been appended while the initial read was unavailable.
        for (var i = _settled.Count - 1; i >= loaded.Count; i--)
            if (recorded.Contains(_settled[i].Prediction.Id)) _settled.RemoveAt(i);
        if (_settled.Count > Keep) _settled.RemoveRange(0, _settled.Count - Keep);
        _loaded = true;
    }

    private void Write(PredictionOutcome o)
    {
        if (_folder is null || Path is not { } path) return;
        try
        {
            Directory.CreateDirectory(_folder);
            JsonLineAppend.Write(path, ToLine(o));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort, like the journal */ }
    }
}
