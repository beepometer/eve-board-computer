using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private const string CynoReason = "EVE-CYNO reports camp";
    private readonly IEveCynoCamps? _eveCyno;
    internal Func<IEnumerable<RouteWatch.Leg>>? WatchedRouteLegs { get; set; }

    internal bool CynoFallbackAvailable => Listening && _settings.Current.EveCynoCamps && FeedsDown();

    internal async Task<TimeSpan> StepEveCynoAsync(CancellationToken stop)
    {
        if (!Listening || !_settings.Current.EveCynoCamps || _eveCyno is null || _pilot.Now.Sde is not { } sde)
            return TimeSpan.FromSeconds(10);
        var legs = (WatchedRouteLegs?.Invoke() ?? []).ToLookup(leg => leg.System);
        if (legs.Count == 0) return TimeSpan.FromSeconds(5);
        if (FeedsDown() || Threats.Camps(Now).Any(camp => camp.Probability >= 0.5
                && legs[camp.SystemId].Any(leg => leg.Side(sde, camp.GateId) is not null)))
        {
            var regions = legs.Select(group => sde.Systems.GetValueOrDefault(group.Key)?.RegionId ?? 0).Distinct()
                .Select(id => sde.RegionNames.GetValueOrDefault(id)).OfType<string>().ToArray();
            if (regions.Length > 0)
                try { await _eveCyno.RefreshAsync(regions, stop); }
                catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
                { _logger.LogWarning("Killfeed: EVE-CYNO: {Error}", ex.Message); }
        }
        return TimeSpan.FromSeconds(5);
    }

    internal List<ThreatField.Camp> RouteCamps(IEnumerable<RouteWatch.Leg> legs, SdeLite sde, DateTime now,
        bool forActions = false)
    {
        var camps = Threats.CampsForRoute(now);
        if (!Listening || !_settings.Current.EveCynoCamps || _eveCyno is null) return camps;

        var route = legs.ToLookup(leg => leg.System);
        var allowFallback = FeedsDown();
        foreach (var report in _eveCyno.Current)
        {
            if (now - report.LastKill >= TimeSpan.FromMinutes(20)
                || !route[report.System].Any(leg => report.Other == leg.Prev || report.Other == leg.Next)
                || !sde.GatePositions.TryGetValue(report.System, out var gates)) continue;
            var gate = gates.Find(gate => sde.GateDestinations.GetValueOrDefault(gate.Id) == report.Other);
            if (gate is null) continue;

            var index = camps.FindIndex(camp => camp.SystemId == report.System && camp.GateId == gate.Id);
            if (index >= 0 && camps[index].Probability >= 0.5)
            {
                var local = camps[index];
                camps[index] = local with
                {
                    // Keep the existing local threshold for automation even when the displayed score rises.
                    Probability = forActions ? local.Probability : Math.Min(1, local.Probability + 0.05),
                    Reasons = $"{local.Reasons} · {CynoReason}",
                    Cyno = report.Attribution
                };
                if (!allowFallback || local.Probability >= 0.7
                    && (now - local.LastKill < (local.Established ? ThreatField.EstablishedCampFreshness : RouteFeature.CampFreshness) || local.LastKill >= report.LastKill)) continue;
            }
            if (allowFallback)
            {
                var fallback = new ThreatField.Camp(report.System, gate.Id, 0.7, report.Kills, report.Pods, 0, false,
                    [], report.LastKill, CynoReason, report.Observed, report.Kills + report.Pods, null, null)
                    { Cyno = report.Attribution, CynoOnly = true };
                if (index >= 0) camps[index] = fallback;
                else camps.Add(fallback);
            }
        }
        return camps;
    }
}
