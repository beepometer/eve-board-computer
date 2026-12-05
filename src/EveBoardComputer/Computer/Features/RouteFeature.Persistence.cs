using System.Text.Json;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class RouteFeature
{
    internal sealed class StopSaveException(Exception cause) : InvalidOperationException("Stop not saved. Retry.", cause);

    private sealed partial class PilotRoute
    {
        private bool _restorePending = true;
        private RouteNotice? _restoredWarning;

        private sealed record SavedRoute(Guid Id, long PilotId, string? Destination, RouteWatch.State Watch,
            List<RouteService.Destination>? Waypoints, bool Stopped, RouteNotice? AvoidedCamp, Guid? WaypointGrant);

        private DateTime BeginWaypointWrite()
        {
            var started = Now;
            _writingSince = started;
            // A crash during a batch can leave EVE with only part of the queue.
            if (_managedGrant is not null) SaveRoute(_pilotId);
            return started;
        }

        private void EndWaypointWrite()
        {
            if (_writingSince is null) return;
            _writingSince = null;
            if (_managedGrant is not null) SaveRoute(_pilotId);
        }

        private void SaveRoute(long? pilotId, bool requireSuccess = false)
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
                var grant = _writingSince is null ? _managedGrant : null;
                var saved = new SavedRoute(routeId, id, _destination, watch, _waypoints, _autoStopped, _avoidedCamp, grant);
                Directory.CreateDirectory(_owner._routeFolder);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(saved));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _owner._logger?.LogWarning(ex, "Could not save route watch for {Pilot}", id);
                if (requireSuccess) throw new StopSaveException(ex);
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
                    || now - route.LastMove > RouteWatch.Idle
                    || route.Index < 0 || route.Index >= route.Systems.Count
                    || RouteWatch.WaypointIndices(route.Systems, route.Destinations) is null
                    || !route.WatchOnly && (!route.Pinned || !QueueMatches(route, saved.Waypoints)))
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
                Watch.Restore(route);
                _managedRouteId = route.WatchOnly ? null : saved.Id;
                _autoStopped = _stopSaved = saved.Stopped;
                _avoidedCamp = saved.AvoidedCamp is { } camp && camp.PilotId == pilot.CharacterId && camp.Expires > now ? camp : null;
                _waypoints = waypoints;
                if (index != route.Index)
                {
                    var change = Watch.Moved(fix.SystemId, Plan, now);
                    AlignWaypoints(route, Watch.Current);
                    if (change is RouteWatch.Change.Left or RouteWatch.Change.Arrived)
                        _ended = change == RouteWatch.Change.Left ? "off_route" : "arrived";
                }
                // Resume authority from a confirmed write under this login. Restoring the watch itself sends no POST.
                if (_managedRouteId is not null && saved.WaypointGrant == pilot.GrantId
                    && pilot.Scopes.Contains(CharacterDataService.WaypointScope)
                    && Watch.Current is { Following: true } current && QueueMatches(current, _waypoints)
                    && RouteService.WaypointsForcePath(sde, current.Systems.Skip(current.Index).ToList(),
                        current.Destinations, fix.ZarzakhLock?.ExitSystem))
                    _managedGrant = pilot.GrantId;
                SaveRoute(pilot.CharacterId);
                if (_autoStopped) _restoredWarning = _avoidedCamp;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _owner._logger?.LogWarning(ex, "Could not load route watch for {Pilot}", pilot.CharacterId);
            }
        }

        private string RoutePath(long pilotId) => Path.Combine(_owner._routeFolder!, $"route-watch-{pilotId}.json");
    }
}
