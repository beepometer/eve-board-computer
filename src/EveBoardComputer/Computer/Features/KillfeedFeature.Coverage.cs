using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    internal static readonly TimeSpan Freshness = TimeSpan.FromSeconds(45);
    private readonly object _coverageGate = new();
    private sealed record Window(DateTime From, DateTime Through);
    private DateTime? _coverageStarted;
    private List<Window> _liveWindows = [];
    private List<Window> _sequenceWindows = [];
    private Dictionary<long, List<Window>> _systemWindows = [];
    private readonly Dictionary<long, DateTime> _historyRetry = [];
    private TimeSpan _historyBackoff;
    private string _historyState = "Ready";

    // Watched route first, then nearby systems. This callback takes the route lock, so call it outside the coverage lock.
    internal Func<IEnumerable<long>>? BackfillRouteSystems { get; set; }

    internal sealed record SourceHealth(string State, DateTime? Through);
    internal sealed record FeedHealth(SourceHealth R2z2, SourceHealth EveKill, string Backfill);

    internal FeedHealth Diagnostics()
    {
        lock (_coverageGate)
            return new(Health(_r2z2), Health(_eveKillSource), Listening ? _historyState : "Off");

        SourceHealth Health(Source source)
        {
            var state = !_settings.Current.Enabled || !_settings.Current.Killfeed ? "Off"
                : !Listening ? "Waiting"
                : source.State == "Live" && source.LastHeadAt < Now - Freshness ? "Catching up" : source.State;
            return new(state, source.Through);
        }
    }

    private void AddWindow(List<Window> windows, Window window)
    {
        var cutoff = Now - ThreatField.Memory;
        for (var i = windows.Count - 1; i >= 0; i--)
        {
            var previous = windows[i];
            if (previous.Through < cutoff)
                windows.RemoveAt(i);
            else if (previous.Through >= window.From && previous.From <= window.Through)
            {
                window = Join(previous, window);
                windows.RemoveAt(i);
            }
        }
        windows.Add(window);
    }

    private static Window Join(Window a, Window b) => new(
        a.From < b.From ? a.From : b.From, a.Through > b.Through ? a.Through : b.Through);

    private IEnumerable<Window> Coverage(long system, bool includeSequences = false)
    {
        IEnumerable<Window> windows = _liveWindows;
        if (includeSequences) windows = windows.Concat(_sequenceWindows);
        if (_systemWindows.TryGetValue(system, out var history)) windows = windows.Concat(history);
        Window? current = null;
        foreach (var window in windows.OrderBy(w => w.From))
        {
            if (current is not null && current.Through < window.From)
            {
                yield return current;
                current = null;
            }
            current = current is null ? window : Join(current, window);
        }
        if (current is not null) yield return current;
    }

    // Outcome checks still require evidence about kill times.
    internal DateTime? CoveredThrough(long system, DateTime from) => CoveredThrough(system, from, includeSequences: false);

    internal DateTime? RouteCoveredThrough(long system, DateTime from) => CoveredThrough(system, from, includeSequences: true);

    private DateTime? CoveredThrough(long system, DateTime from, bool includeSequences)
    {
        if (!Listening) return null;
        lock (_coverageGate)
            return Coverage(system, includeSequences).FirstOrDefault(window => window.From <= from && window.Through >= from)?.Through;
    }

    internal bool Covers(IEnumerable<long> systems, DateTime from, DateTime through, bool requireLiveSource = true)
        => Covers(systems, from, through, requireLiveSource, includeSequences: false);

    internal bool CoversRoute(IEnumerable<long> systems, DateTime from, DateTime through, bool requireLiveSource = true)
        => Covers(systems, from, through, requireLiveSource, includeSequences: true);

    private bool Covers(IEnumerable<long> systems, DateTime from, DateTime through, bool requireLiveSource, bool includeSequences)
    {
        if (!Listening) return false;
        lock (_coverageGate)
            return (!requireLiveSource || Current(_r2z2) || Current(_eveKillSource))
                && systems.All(system => Coverage(system, includeSequences).Any(window => window.From <= from && window.Through >= through));

        bool Current(Source source) => source.State == "Live" && source.LastHeadAt >= Now - Freshness;
    }

    private Window? MissingWindow(long system, DateTime now)
    {
        if (_coverageStarted is not { } started) return null;
        var cursor = started > now - ThreatField.Memory ? started : now - ThreatField.Memory;
        // Give upstream caches time to age past the history endpoint's publication delay.
        var eligibleThrough = now - ZkillClient.HistoryDelay - TimeSpan.FromMinutes(1);
        foreach (var window in Coverage(system))
        {
            if (window.Through < cursor) continue;
            if (window.From > cursor)
                return window.From <= now - ZkillClient.HistoryDelay ? new(cursor, window.From) : null;
            if (window.Through > cursor) cursor = window.Through;
        }
        return eligibleThrough - cursor >= TimeSpan.FromMinutes(1) ? new(cursor, eligibleThrough) : null;
    }

    internal async Task<TimeSpan> StepBackfillAsync(CancellationToken stop)
    {
        if (_history is null || !Listening) return TimeSpan.FromSeconds(10);
        RestoreCheckpoint();
        var nearby = _pilot.Now.Near.OrderBy(pair => pair.Value).Select(pair => pair.Key);
        var systems = (BackfillRouteSystems?.Invoke() ?? []).Concat(nearby).Distinct().ToArray();
        var now = Now;
        long system = 0;
        Window? missing = null;
        lock (_coverageGate)
        {

            foreach (var id in _historyRetry.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                _historyRetry.Remove(id);
            _historyState = "Ready";
            foreach (var id in systems)
            {
                var gap = MissingWindow(id, now);
                if (gap is null) continue;
                _historyState = "Pending";
                if (_historyRetry.ContainsKey(id) || now - gap.Through < ZkillClient.HistoryDelay) continue;
                (system, missing) = (id, gap);
                break;
            }
            if (missing is not null) _historyState = "Checking";
        }
        if (missing is null) return TimeSpan.FromSeconds(10);

        try
        {
            var kills = await _history.FetchAsync(system, missing.From, missing.Through, stop);
            if (kills is not null)
                foreach (var kill in kills)
                    ProcessKill(kill, notify: false);
            lock (_coverageGate)
            {
                _historyBackoff = TimeSpan.Zero;
                if (kills is null)
                    _historyRetry[system] = Now.AddMinutes(1);
                else
                {
                    if (!_systemWindows.TryGetValue(system, out var windows))
                        _systemWindows[system] = windows = [];
                    AddWindow(windows, missing);
                    _checkpointRevision++;
                }
            }
            return TimeSpan.FromSeconds(1);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            lock (_coverageGate)
            {
                _historyState = "Retrying";
                _historyBackoff = DelayAfter(ex, _historyBackoff);
                _logger.LogWarning("Killfeed: zKillboard backfill: {Error}; retry in {Seconds:0}s", ex.Message, _historyBackoff.TotalSeconds);
                return _historyBackoff;
            }
        }
    }
}
