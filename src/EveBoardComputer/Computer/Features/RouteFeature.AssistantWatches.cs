namespace EveBoardComputer.Computer;

public sealed partial class RouteFeature
{
    internal sealed record WatchTrip(Guid Id, string Destination, RouteWatch.State Route, bool Tracking);

    private readonly object _tripGate = new();

    internal T ForWatchTrip<T>(long pilotId, bool refresh, Func<PilotFix, WatchTrip?, T> action)
    {
        lock (_tripGate)
        {
            var fix = _pilot.FixFor(pilotId);
            return fix.Who?.CharacterId == pilotId ? RouteFor(fix).ForWatchTrip(fix, refresh, action) : action(fix, null);
        }
    }

    internal void ForWatchTrips(Action<PilotFix, WatchTrip?> action)
    {
        lock (_tripGate)
            foreach (var fix in _pilot.Pilots())
                RouteFor(fix).ForWatchTrip(fix, refresh: true, (position, trip) => { action(position, trip); return true; });
    }

    private sealed partial class PilotRoute
    {
        internal T ForWatchTrip<T>(PilotFix fix, bool refresh, Func<PilotFix, WatchTrip?, T> action)
        {
            lock (_routeGate)
            {
                if (refresh) FollowMoves(Now, fix);
                if (Watch.Current is not { JumpsLeft: > 0 } route || route.TripId == Guid.Empty)
                    return action(fix, null);
                var tracking = _failure is null && route.Following && route.Here == fix.SystemId && fix.Sde is not null;
                return action(fix, new(route.TripId,
                    _destination ?? SystemName(fix, route.Destinations[^1]), route, tracking));
            }
        }
    }
}
