using System.Text.Json;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class RouteFeature
{
    private sealed partial class PilotRoute
    {
        private bool _restorePending = true;

        private sealed record SavedRoute(Guid Id, long PilotId, string? Destination, RouteWatch.State Watch,
            List<RouteService.Destination>? Waypoints, bool Stopped, RouteNotice? AvoidedCamp, RouteNotice? Change);

        private void SaveRoute(long? pilotId)
        {
            if (_owner._routeFolder is null || pilotId is not { } id) return;
            _restorePending = false;
            var path = RoutePath(id);
            try
            {
                if (Watch.Current is not { } watch || (_managedRouteId is null && !watch.WatchOnly))
                {
                    File.Delete(path);
                    return;
                }

                var routeId = _managedRouteId ?? watch.TripId;
                var change = _managedRouteId is not null && _routeChange?.StopRouteId == routeId ? _routeChange : null;
                var saved = new SavedRoute(routeId, id, _destination, watch, _waypoints, _autoStopped, _avoidedCamp, change);
                Directory.CreateDirectory(_owner._routeFolder);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(saved));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _owner._logger?.LogWarning(ex, "Could not save route watch for {Pilot}", id);
            }
        }

        private void RestoreRoute(PilotFix fix, DateTime now)
        {
            if (!_restorePending || _owner._routeFolder is null || fix.Who is not { } pilot || fix.SystemId == 0 || fix.Sde is not { } sde)
                return;

            _restorePending = false;
            if (Watch.Current is not null) return;
            var path = RoutePath(pilot.CharacterId);
            try
            {
                if (!File.Exists(path)) return;
                var saved = JsonSerializer.Deserialize<SavedRoute>(File.ReadAllText(path));
                if (saved is null || saved.Id == Guid.Empty || saved.PilotId != pilot.CharacterId
                    || saved.Watch is not { Following: true, Systems.Count: > 0, Destinations.Count: > 0 } route
                    || (route.WatchOnly && now - route.LastMove > RouteWatch.Idle)
                    || route.Index < 0 || route.Index >= route.Systems.Count
                    || RouteWatch.WaypointIndices(route.Systems, route.Destinations) is not { } stops)
                {
                    File.Delete(path);
                    return;
                }

                var index = route.Index;
                while (index < route.Systems.Count && route.Systems[index] != fix.SystemId) index++;
                if (index == route.Systems.Count || route.Systems.Skip(index).Zip(route.Systems.Skip(index + 1))
                    .Any(edge => sde.Gates.GetValueOrDefault(edge.First)?.Contains(edge.Second) != true))
                {
                    File.Delete(path);
                    return;
                }

                var waypoints = QueueMatches(route, saved.Waypoints) ? saved.Waypoints!.Select(point => point with
                {
                    Name = RouteService.DestinationLabel(point.Id, point.SystemId, point.Name, sde, _owner._universe)
                }).ToList() : null;
                var finalSystem = route.Destinations[^1];
                var finalWaypoint = waypoints?.LastOrDefault();
                var finalId = long.TryParse(saved.Destination, out var legacyId) ? legacyId
                    : finalWaypoint?.Id ?? finalSystem;
                _destination = RouteService.DestinationLabel(finalId, finalSystem,
                    RouteService.DisplayName(saved.Destination) ?? (finalWaypoint?.Id == finalId ? finalWaypoint.Name : null),
                    sde, _owner._universe);
                _watchOnly = route.WatchOnly;
                if (index == route.Systems.Count - 1)
                {
                    _ended = "arrived";
                    File.Delete(path);
                    return;
                }

                if (!route.WatchOnly && !route.Pinned && (!QueueMatches(route, saved.Waypoints)
                    || !RouteService.WaypointsForcePath(sde, route.Systems.Skip(route.Index).ToList(), route.Destinations,
                        route.Here == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null)))
                {
                    _ended = "off_route";
                    File.Delete(path);
                    return;
                }

                // Keep the same route and resume at the pilot's observed position. Retire only
                // system waypoints whose visit the new position establishes.
                var reached = index > route.Index ? stops.TakeWhile(stop => stop <= index).Count() : 0;
                var remaining = route with { Index = index, Destinations = route.Destinations.Skip(reached).ToArray(),
                    LastMove = route.WatchOnly && index == route.Index ? route.LastMove : now,
                    Pinned = !route.WatchOnly };
                Watch.Restore(remaining);
                _managedRouteId = route.WatchOnly ? null : saved.Id;
                _autoStopped = saved.Stopped;
                _avoidedCamp = saved.AvoidedCamp is { } camp && camp.PilotId == pilot.CharacterId && camp.Expires > now ? camp : null;
                _routeChange = !_autoStopped && saved.Change is { } change && change.StopRouteId == saved.Id
                    && change.PilotId == pilot.CharacterId ? change : null;
                _waypoints = waypoints is not null && stops[reached] >= index
                    && waypoints.Take(reached).All(point => point.Id == point.SystemId)
                    ? waypoints.Skip(reached).ToList() : null;
                SaveRoute(pilot.CharacterId);
                if (_autoStopped && _avoidedCamp is { } warning)
                    Announce(warning, RerouteWarning);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _owner._logger?.LogWarning(ex, "Could not load route watch for {Pilot}", pilot.CharacterId);
            }
        }

        private string RoutePath(long pilotId) => Path.Combine(_owner._routeFolder!, $"route-watch-{pilotId}.json");
    }
}
