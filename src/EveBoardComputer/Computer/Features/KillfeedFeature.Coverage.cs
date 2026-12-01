using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    internal static readonly TimeSpan Freshness = TimeSpan.FromSeconds(45);
    private const int HistoryBatchSize = 8;
    private readonly object _coverageGate = new();
    private sealed record Window(DateTime From, DateTime Through);
    private sealed record HistoryRequest(long Constellation, HashSet<long> Systems, Window Gap);
    private DateTime? _coverageStarted;
    private List<Window> _liveWindows = [];
    private List<Window> _sequenceWindows = [];
    private Dictionary<long, List<Window>> _systemWindows = [];
    private readonly Dictionary<long, DateTime> _historyRetry = [];
    private readonly Queue<HistoryRequest> _historyBatch = new();
    private SdeLite? _historyMap;
    private TimeSpan _historyBackoff;
    private string _historyState = "Ready";

    // This callback takes the route lock, so call it outside the coverage lock.
    internal Func<IEnumerable<long>>? BackfillRouteSystems { get; set; }

    internal sealed record SourceHealth(string State, DateTime? Through, ArrivalStats? Arrivals = null);
    internal sealed record FeedHealth(SourceHealth R2z2, SourceHealth EveKill, string Backfill,
        SourceHealth? EveKillSse = null, SourceHealth? KillmailStream = null);

    internal FeedHealth Diagnostics()
    {
        lock (_receiptsGate)
        lock (_coverageGate)
            return new(Health(_r2z2, ArrivalSource.R2z2, _settings.Current.ZkillR2z2, Freshness),
                Health(_eveKillSource, ArrivalSource.EveKillPoll, PollEnabled, Freshness),
                Listening && _settings.Current.ZkillR2z2 ? _historyState : "Off",
                Health(_eveKillPush, ArrivalSource.EveKillSse, SseEnabled, Freshness),
                Health(_killmailStreamSource, ArrivalSource.KillmailStream, KillmailStreamEnabled, LongPollFreshness));

        SourceHealth Health(Source source, ArrivalSource transport, bool enabled, TimeSpan fresh)
        {
            var state = !enabled || !_settings.Current.Enabled || !_settings.Current.Killfeed ? "Off"
                : !Listening ? "Waiting"
                : source.State == "Live" && !Current(source, fresh) ? "Catching up" : source.State;
            return new(state, source.Through, Arrivals(transport));
        }
    }

    internal bool FeedsDown()
    {
        lock (_coverageGate)
            return !((_settings.Current.ZkillR2z2 && Current(_r2z2, Freshness))
                || (PollEnabled && Current(_eveKillSource, Freshness))
                || (SseEnabled && Current(_eveKillPush, Freshness))
                || (KillmailStreamEnabled && Current(_killmailStreamSource, LongPollFreshness)));
    }

    private bool Current(Source source, TimeSpan fresh) => source.State == "Live"
        && (source == _eveKillPush ? _sseContactAt : source.LastHeadAt) >= Now - fresh;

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
            return (!requireLiveSource || (_settings.Current.ZkillR2z2 && Current(_r2z2, Freshness))
                    || (PollEnabled && Current(_eveKillSource, Freshness))
                    || (includeSequences && SseEnabled && Current(_eveKillPush, Freshness) && _eveKillPush.LastHeadAt >= Now - Freshness))
                && systems.All(system => Coverage(system, includeSequences).Any(window => window.From <= from && window.Through >= through));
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
        var fix = _pilot.Now;
        if (_history is null || !_settings.Current.ZkillR2z2 || !Listening || fix.Sde is not { } map)
        {
            _historyBatch.Clear();
            return TimeSpan.FromSeconds(10);
        }
        if (!ReferenceEquals(_historyMap, map))
        {
            _historyMap = map;
            _historyBatch.Clear();
        }
        RestoreCheckpoint();
        var now = Now;
        if (_historyBatch.Count == 0)
        {
            lock (_coverageGate)
            {
                if (MissingWindow(0, now) is null)
                {
                    _historyState = "Ready";
                    return TimeSpan.FromSeconds(10);
                }
            }
            var route = (BackfillRouteSystems?.Invoke() ?? []).Distinct().ToArray();
            QueueHistoryBatch(map, route, fix.Near.Keys, now);
        }
        if (!_historyBatch.TryDequeue(out var request)) return TimeSpan.FromSeconds(10);
        lock (_coverageGate) _historyState = "Checking";

        try
        {
            var (constellation, systems, gap) = request;
            var kills = await _history.FetchAsync(constellation, systems, gap.From, gap.Through, stop);
            if (kills is not null)
                foreach (var kill in kills)
                    ProcessKill(kill, notify: false);
            lock (_coverageGate)
            {
                _historyBackoff = TimeSpan.Zero;
                if (kills is null)
                    _historyRetry[constellation] = Now.AddMinutes(1);
                else
                {
                    foreach (var system in systems)
                    {
                        if (!_systemWindows.TryGetValue(system, out var windows))
                            _systemWindows[system] = windows = [];
                        AddWindow(windows, gap);
                    }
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

    private void QueueHistoryBatch(SdeLite map, long[] route, IEnumerable<long> nearby, DateTime now)
    {
        lock (_coverageGate)
        {
            foreach (var id in _historyRetry.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                _historyRetry.Remove(id);
            _historyState = "Ready";
            var gaps = new Dictionary<long, Window>();
            var systemRequests = 0;
            foreach (var system in route.Concat(nearby).Distinct())
            {
                if (map.Systems.GetValueOrDefault(system)?.ConstellationId is not (> 0 and var area)
                    || MissingWindow(system, now) is not { } gap) continue;
                _historyState = "Pending";
                if (_historyRetry.ContainsKey(area)) continue;
                gaps[area] = gaps.TryGetValue(area, out var existing) ? Join(existing, gap) : gap;
                systemRequests++;
            }

            // Spend at most one saved lookup on a random neighbouring constellation.
            if (gaps.Count > 0 && gaps.Count < Math.Min(systemRequests, HistoryBatchSize))
            {
                var neighbours = route.SelectMany(id => Galaxy.Distances(map, id, 2, highSecOnly: false).Keys)
                    .Select(id => map.Systems.GetValueOrDefault(id)?.ConstellationId ?? 0)
                    .Where(area => area > 0 && !gaps.ContainsKey(area) && !_historyRetry.ContainsKey(area))
                    .Distinct().ToArray();
                Random.Shared.Shuffle(neighbours);
                foreach (var area in neighbours)
                {
                    var missing = map.SystemsByConstellation[area].Select(id => MissingWindow(id, now)).OfType<Window>().ToArray();
                    if (missing.Length == 0) continue;
                    gaps.Add(area, missing.Aggregate(Join));
                    break;
                }
            }

            var batch = gaps.ToArray();
            Random.Shared.Shuffle(batch);
            foreach (var (area, gap) in batch.Take(HistoryBatchSize))
                _historyBatch.Enqueue(new(area, map.SystemsByConstellation[area].ToHashSet(), gap));
        }
    }
}
