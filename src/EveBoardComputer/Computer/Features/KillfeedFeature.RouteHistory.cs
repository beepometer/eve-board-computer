using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private TimeSpan _routeHistoryBackoff;
    private long _routeHistoryRevision;
    internal long RouteHistoryRevision => Interlocked.Read(ref _routeHistoryRevision);
    internal Func<IEnumerable<long>>? DetourCoverageSystems { get; set; }

    internal async Task<TimeSpan> StepRouteHistoryAsync(CancellationToken stop)
    {
        var interval = TimeSpan.FromSeconds(5);
        if (!Listening || !(_settings.Current.EveKillSse || _settings.Current.EveKillPoll)
            || _eveKill is not IEveKillRouteHistory history) return interval;

        var now = Now;
        var from = now.AddMinutes(-ThreatField.CampWindowMinutes);
        var watched = (WatchedRouteLegs?.Invoke() ?? []).OrderBy(leg => leg.Jumps).Select(leg => leg.System);
        var candidates = watched.Concat(DetourCoverageSystems?.Invoke() ?? []).Distinct().ToArray();
        long[] systems;
        lock (_coverageGate)
        {
            foreach (var id in _routeHistoryWindows.Keys.ToArray())
            {
                var windows = _routeHistoryWindows[id];
                windows.RemoveAll(window => window.Through < now - ThreatField.Memory);
                if (windows.Count == 0) _routeHistoryWindows.Remove(id);
            }
            // Refresh shortly before the coverage check would expire.
            systems = candidates.Where(system => !Spans(system, from, now - TimeSpan.FromSeconds(30), includeSequences: true))
                .Take(EveKillFeed.SearchSystemsLimit).ToArray();
        }
        if (systems.Length == 0) return interval;
        try
        {
            var kills = await history.SearchAsync(systems, from, now, stop);
            RecordHistory(systems, new(from, now), kills, routeOnly: true);
            _routeHistoryBackoff = TimeSpan.Zero;
            return interval;
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            _routeHistoryBackoff = DelayAfter(ex, _routeHistoryBackoff);
            _logger.LogWarning("Killfeed: EVE-KILL route history: {Error}; retry in {Seconds:0}s", ex.Message, _routeHistoryBackoff.TotalSeconds);
            return _routeHistoryBackoff;
        }
    }
}
