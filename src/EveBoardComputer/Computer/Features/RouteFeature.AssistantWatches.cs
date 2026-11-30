namespace EveBoardComputer.Computer;

public sealed partial class RouteFeature
{
    internal sealed record WatchTrip(Guid Id, string Destination, RouteWatch.State Route, bool Tracking);

    internal T ForWatchTrip<T>(long? pilotId, bool refresh, Func<PilotFix, WatchTrip?, T> action)
        => _pilot.ForCharacter(pilotId, fix =>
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
        });
}
