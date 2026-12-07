using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private sealed class RouteHistoryPass
    {
        public TimeSpan Backoff { get; set; }
        public string State { get; set; } = "Waiting";
        public DateTime? CheckedAt { get; set; }
    }

    private readonly RouteHistoryPass _nearRouteHistory = new();
    private readonly RouteHistoryPass _farRouteHistory = new();
    private long _routeHistoryRevision;
    internal long RouteHistoryRevision => Interlocked.Read(ref _routeHistoryRevision);
    internal Func<IEnumerable<long>>? DetourCoverageSystems { get; set; }
    private bool RouteHistoryConfigured => _settings.Current is { EveKillSse: true } or { EveKillPoll: true };

    internal Task<TimeSpan> StepRouteHistoryAsync(CancellationToken stop) => StepRouteHistoryAsync(far: false, stop);

    internal Task<TimeSpan> StepFarRouteHistoryAsync(CancellationToken stop) => StepRouteHistoryAsync(far: true, stop);

    private async Task<TimeSpan> StepRouteHistoryAsync(bool far, CancellationToken stop)
    {
        var interval = TimeSpan.FromSeconds(5);
        if (!Listening || !RouteHistoryConfigured || _eveKill is not IEveKillRouteHistory history) return interval;

        var pass = far ? _farRouteHistory : _nearRouteHistory;
        var now = Now;
        var from = now.AddMinutes(-ThreatField.CampWindowMinutes);
        var watched = (WatchedRouteLegs?.Invoke() ?? []).OrderBy(leg => leg.Jumps).ToArray();
        var nearest = watched.TakeWhile(leg => leg.Jumps <= RouteFeature.ImmediateCoverageCrossings)
            .Select(leg => leg.System).Distinct().ToArray();
        var candidates = far
            ? watched.Select(leg => leg.System).Concat(DetourCoverageSystems?.Invoke() ?? []).Except(nearest).ToArray()
            : nearest;
        long[] systems;
        lock (_coverageGate)
        {
            if (!far)
            {
                foreach (var id in _routeHistoryWindows.Keys.ToArray())
                {
                    var windows = _routeHistoryWindows[id];
                    windows.RemoveAll(window => window.Through < now - ThreatField.Memory);
                    if (windows.Count == 0) _routeHistoryWindows.Remove(id);
                }
            }
            // Let the nearest crossings get their first result before starting wider searches.
            if (far && nearest.Any(system => !Spans(system, from, now - Freshness, includeSequences: true)))
            {
                pass.State = "Waiting for nearby coverage";
                return interval;
            }
            // Refresh shortly before the coverage check would expire.
            var due = candidates.Where(system => !Spans(system, from, now - TimeSpan.FromSeconds(30), includeSequences: true));
            if (far)
                due = due.OrderBy(system => Spans(system, from, now - Freshness, includeSequences: true));
            systems = due.Take(EveKillFeed.SearchSystemsLimit).ToArray();
            pass.State = systems.Length == 0 ? "Ready" : "Checking";
        }
        if (systems.Length == 0) return interval;
        try
        {
            var kills = await history.SearchAsync(systems, from, now, stop);
            RecordHistory(systems, new(from, now), kills, routeOnly: true);
            lock (_coverageGate)
            {
                pass.Backoff = TimeSpan.Zero;
                pass.State = "Ready";
                pass.CheckedAt = Now;
            }
            return interval;
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            var backoff = DelayAfter(ex, pass.Backoff);
            lock (_coverageGate)
            {
                pass.Backoff = backoff;
                pass.State = "Retrying";
                pass.CheckedAt = Now;
            }
            _logger.LogWarning("Killfeed: EVE-KILL route history: {Error}; retry in {Seconds:0}s", ex.Message, backoff.TotalSeconds);
            return backoff;
        }
    }
}
