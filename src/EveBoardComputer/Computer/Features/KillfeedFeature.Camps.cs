using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private const string CynoReason = "EVE-CYNO reports camp";
    private readonly IEveCynoCamps? _eveCyno;
    internal Func<IEnumerable<RouteWatch.Leg>>? WatchedRouteLegs { get; set; }

    internal async Task<TimeSpan> StepEveCynoAsync(CancellationToken stop)
    {
        if (!Listening || !_settings.Current.EveCynoCamps || _eveCyno is null || _pilot.Now.Sde is not { } sde)
            return TimeSpan.FromSeconds(10);
        var legs = (WatchedRouteLegs?.Invoke() ?? []).ToLookup(leg => leg.System);
        if (legs.Count == 0) return TimeSpan.FromSeconds(5);
        if (FeedsDown() || LocalCamps(Now).Any(camp => camp.IsCamp
                && legs[camp.Evidence.SystemId].Any(leg => leg.Side(sde, camp.Evidence.GateId) is not null)))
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

    private IEnumerable<RouteCamp> LocalCamps(DateTime now) => Threats.CampsForRoute(now).Select(camp => RouteCamp.Assess(camp, now));

    internal List<RouteCamp> RouteCamps(IEnumerable<RouteWatch.Leg> legs, SdeLite sde, DateTime now)
    {
        var camps = LocalCamps(now).ToList();
        if (!Listening || !_settings.Current.EveCynoCamps || _eveCyno is null) return camps;

        var route = legs.ToLookup(leg => leg.System);
        var allowFallback = FeedsDown();
        foreach (var report in _eveCyno.Current)
        {
            if (report.LastKill > now || now - report.LastKill >= RouteCamp.CynoLifetime
                || !route[report.System].Any(leg => report.Other == leg.Prev || report.Other == leg.Next)
                || !sde.GatePositions.TryGetValue(report.System, out var gates)) continue;
            var gate = gates.Find(gate => sde.GateDestinations.GetValueOrDefault(gate.Id) == report.Other);
            if (gate is null) continue;

            var index = camps.FindIndex(camp => camp.Evidence.SystemId == report.System && camp.Evidence.GateId == gate.Id);
            if (index >= 0 && camps[index].Evidence.ElsewhereAt >= report.LastKill) continue;
            if (index >= 0 && camps[index].IsCamp)
            {
                var local = camps[index];
                camps[index] = local with
                {
                    Evidence = local.Evidence with
                    {
                        Reasons = $"{local.Evidence.Reasons} · {CynoReason}",
                        Cyno = report.Attribution
                    }
                };
                if (local.Actionable) continue;
            }
            if (allowFallback)
            {
                var fallback = new ThreatField.Camp(report.System, gate.Id, 0.7, report.Kills, report.Pods, 0, false,
                    [], report.LastKill, CynoReason, report.Observed, report.Kills + report.Pods, null, null)
                    { Cyno = report.Attribution, CynoOnly = true };
                var verdict = RouteCamp.Assess(fallback, now);
                if (index >= 0) camps[index] = verdict;
                else camps.Add(verdict);
            }
        }
        return camps;
    }
}
