using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>
/// A planned route, tracked against the pilot's jumps. Plans come from a route check or a waypoint
/// set through the board computer. While the pilot's jumps follow the list it stays as it is; a jump off it
/// is explained when possible (the client prefers safer routes: the other preference's plan from
/// the last system went this way) and the rest is planned again from there; three unexplained
/// jumps off it in a row and it is dropped. Pure: fed jumps, asked what lies ahead.
/// </summary>
public sealed class RouteWatch
{
    /// <summary>A system ahead: how many jumps away, the system before it (its arrival gate leads back there) and after it (its departure gate).</summary>
    public sealed record Leg(int Jumps, long? Prev, long System, long? Next)
    {
        internal string? Side(SdeLite sde, long gate)
            => !sde.GateDestinations.TryGetValue(gate, out var to) ? null
                : to == Prev ? "arrival" : to == Next ? "departure" : null;
    }

    /// <param name="Destinations">The destination and waypoints still to reach, in order (the last is the destination).</param>
    /// <param name="Systems">The planned systems, from where the plan was made to the destination.</param>
    /// <param name="Index">Where the pilot is on <paramref name="Systems"/>.</param>
    /// <param name="Secure">Planned with the safer preference (inferred from the pilot's jumps).</param>
    /// <param name="Source">"set" (the system list from setting the destination), "planned" (planned here), "inferred" (re-planned to match the pilot's jumps).</param>
    /// <param name="Following">The pilot's last jump was on the plan (warnings only then).</param>
    public sealed record State(IReadOnlyList<long> Destinations, IReadOnlyList<long> Systems, int Index, bool Secure, string Source,
        bool Following, DateTime SetAt, DateTime LastMove, bool WatchOnly = false, bool Pinned = false)
    {
        public Guid TripId { get; init; }
        public string? SetBy { get; init; }
        public WriteSource AttributionSource { get; init; }
        public IReadOnlyList<long>? WaypointLocations { get; init; }
        public long Here => Systems.Count == 0 ? 0 : Systems[Index];
        public int JumpsLeft => Math.Max(0, Systems.Count - 1 - Index);
    }

    public enum Change { None, OnRoute, Waypoint, Replanned, Left, Arrived, Unreachable }

    /// <summary>A plan is dropped after this long without a jump (the pilot docked up or logged off).</summary>
    public static readonly TimeSpan Idle = TimeSpan.FromHours(3);

    internal static readonly TimeSpan LogArrivalWindow = TimeSpan.FromSeconds(30);

    private readonly object _lock = new();
    private State? _state;
    private int _off;
    private readonly List<PositionEdge> _positionEdges = [];
    private DateTime? _positionArrival;

    private sealed record PositionEdge(long From, long To, int ArrivalIndex, DateTime Observed);

    public State? Current
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>
    /// A new destination (replacing the route), or a waypoint added first or last. <paramref name="systems"/>
    /// is the system list from the destination's route lookup (origin first), when there is one.
    /// </summary>
    /// <param name="plan">From, to, secure → the systems (null: no path).</param>
    public State? Set(long origin, long destination, bool addWaypoint, bool first, IReadOnlyList<long>? systems,
        Func<long, long, bool, List<long>?> plan, DateTime now, bool watchOnly = false, string? setBy = null, WriteSource source = WriteSource.Manual)
    {
        lock (_lock)
        {
            var dests = !watchOnly && addWaypoint && _state is { WatchOnly: false } s ? s.Destinations.ToList() : [];
            if (addWaypoint && first) dests.Insert(0, destination);
            else dests.Add(destination);
            var secure = !watchOnly && addWaypoint && _state is { WatchOnly: false, Secure: true };
            var given = !addWaypoint && systems is { Count: > 0 } && systems[0] == origin && systems[^1] == destination;
            var path = given ? systems!.ToList() : origin == 0 ? [] : Build(origin, dests, secure, plan);
            if (path is null) return null;
            _off = 0;
            _positionEdges.Clear();
            _positionArrival = null;
            return _state = new State(dests, path ?? [], 0, secure, given && !watchOnly ? "set" : "planned", true, now, now, watchOnly)
            {
                TripId = Guid.NewGuid(),
                SetBy = !watchOnly && addWaypoint && first && _state is { WatchOnly: false } existing ? existing.SetBy : setBy,
                AttributionSource = !watchOnly && addWaypoint && first && _state is { WatchOnly: false } prior ? prior.AttributionSource : source
            };
        }
    }

    public void Clear()
    {
        lock (_lock) ClearPlan();
    }

    internal void Restore(State route)
    {
        lock (_lock)
        {
            ClearPlan();
            _off = 0;
            _state = route;
        }
    }

    private void ClearPlan()
    {
        _state = null;
        _positionEdges.Clear();
        _positionArrival = null;
    }

    internal bool PositionPending(long system)
    {
        lock (_lock) return _positionEdges.Any(edge => edge.From == system);
    }

    internal bool WaypointVisitPending()
    {
        lock (_lock)
            return _state is { } route && _positionEdges.Any(edge => edge.ArrivalIndex == NextDestinationIndex(route));
    }

    internal Change Moved(PilotTracker.Movement move, Func<long, long, bool, List<long>?> plan)
    {
        lock (_lock)
        {
            if (_positionArrival is { } arrived && move.Observed - arrived > LogArrivalWindow)
                ClearPlan();

            if (move.At is { } logged && move.From != 0)
            {
                bool FromPositionReport(PositionEdge edge) => logged <= edge.Observed;
                var confirmed = _positionEdges.FindIndex(edge => FromPositionReport(edge)
                    && edge.From == move.From && edge.To == move.To);
                if (confirmed >= 0)
                {
                    var edge = _positionEdges[confirmed];
                    _positionEdges.RemoveAt(confirmed);
                    if (_state is not { } route || edge.ArrivalIndex != NextDestinationIndex(route))
                        return Change.None;

                    // The log can complete a waypoint behind the latest position.
                    var remaining = Reach(route, move.To);
                    if (remaining.Destinations.Count == 0)
                    {
                        ClearPlan();
                        return Change.Arrived;
                    }
                    _state = remaining;
                    return Change.Waypoint;
                }

                if (_state is { WatchOnly: true, Systems.Count: > 0 } watch)
                {
                    // A late entry into the origin predates this watch.
                    if (move.To == watch.Here && logged <= watch.SetAt) return Change.None;
                    if (watch.JumpsLeft == 0 || move.From != watch.Here || move.To != watch.Systems[watch.Index + 1])
                    {
                        ClearPlan();
                        return Change.Left;
                    }
                }
                else if (_positionArrival is not null && _positionEdges.Any(edge => FromPositionReport(edge)
                    && (edge.From == move.From || edge.To == move.To)))
                {
                    ClearPlan();
                    return Change.Left;
                }
            }
            return MoveOnPlan(move.To, plan, move.At ?? move.Observed, positionOnly: move.At is null);
        }
    }

    /// <summary>The pilot is in this system now.</summary>
    public Change Moved(long system, Func<long, long, bool, List<long>?> plan, DateTime now)
    {
        lock (_lock) return MoveOnPlan(system, plan, now, positionOnly: false);
    }

    internal Change Visit(long system, long? dockedAt, DateTime now)
    {
        lock (_lock)
        {
            if (_state is not { WaypointLocations: not null } route || route.Here != system
                || route.Index != NextDestinationIndex(route)) return Change.None;
            var remaining = Reach(route, system, dockedAt);
            if (ReferenceEquals(route, remaining)) return Change.None;
            if (remaining.Destinations.Count == 0)
            {
                ClearPlan();
                return Change.Arrived;
            }
            _state = remaining with { LastMove = now };
            return Change.Waypoint;
        }
    }

    private Change MoveOnPlan(long system, Func<long, long, bool, List<long>?> plan, DateTime now, bool positionOnly)
    {
        if (_state is not { } s || system == 0) return Change.None;
        if (now - s.LastMove > Idle) { ClearPlan(); return Change.Left; }
        if (s.Systems.Count == 0)
        {
            // Set while the position was unknown: plan from the first known system
            if (Build(system, s.Destinations, s.Secure, plan) is not { } fresh)
            {
                ClearPlan();
                return Change.Unreachable;
            }
            _state = s with { Systems = fresh, Index = 0, LastMove = now };
            return Change.Replanned;
        }
        if (system == s.Here) return Change.None;
        var at = IndexOf(s.Systems, system, s.Index + 1);
        var nextStop = NextDestinationIndex(s);
        // A route with an unvisited stop behind this fix no longer describes the queue in EVE.
        if (s.WaypointLocations is not null && at > nextStop)
        {
            ClearPlan();
            return Change.Left;
        }
        var progressed = s.WaypointLocations is null || at == nextStop ? Reach(s, system) : s;
        var dests = progressed.Destinations;
        var reached = !ReferenceEquals(s, progressed);
        if (positionOnly && at > s.Index)
            for (var i = s.Index; i < at; i++)
                _positionEdges.Add(new(s.Systems[i], s.Systems[i + 1], i + 1, now));

        if (dests.Count == 0)
        {
            if (positionOnly && s.WatchOnly && _positionEdges.Count > 0)
            {
                _state = null;
                _positionArrival = now;
            }
            else
                ClearPlan();
            return Change.Arrived;
        }

        if (at > 0)
        {
            _off = 0;
            _state = progressed with { Index = at, Following = true, LastMove = now };
            return reached ? Change.Waypoint : Change.OnRoute;
        }

        if (s.WatchOnly || s.Pinned)
        {
            ClearPlan();
            return Change.Left;
        }

        _positionEdges.Clear();
        // Off the plan. The other route preference from the last system would have come here: that is what the client flies
        var last = s.Here;
        if (plan(last, dests[0], !s.Secure) is { Count: > 1 } other && other[1] == system
            && Build(system, dests, !s.Secure, plan) is { } matched)
        {
            _off = 0;
            _state = s with { Destinations = dests, Systems = matched, Index = 0, Secure = !s.Secure, Source = "inferred", Following = true, LastMove = now };
            return Change.Replanned;
        }
        if (++_off >= 3 || Build(system, dests, s.Secure, plan) is not { } again)
        {
            ClearPlan();
            return Change.Left;
        }
        // Flying by hand for now: plan again from here, warn again once the jumps follow it
        _state = s with { Destinations = dests, Systems = again, Index = 0, Source = "inferred", Following = false, LastMove = now };
        return Change.Replanned;
    }

    internal bool RestrictZarzakhDeparture(long exitSystem, Func<long, long, bool, List<long>?> plan)
    {
        lock (_lock)
        {
            if (_state is not { Here: Galaxy.Zarzakh, JumpsLeft: > 0 } s || s.Systems[s.Index + 1] == exitSystem)
                return false;
            if (s.WatchOnly || s.Pinned)
            {
                ClearPlan();
                return true;
            }
            _positionEdges.Clear();
            var path = Build(Galaxy.Zarzakh, s.Destinations, s.Secure, plan);
            _state = s with { Systems = path ?? [], Index = 0, Following = path is not null, Source = "planned" };
            return true;
        }
    }

    /// <summary>The next systems on the plan (up to <paramref name="count"/>), nearest first.</summary>
    public List<Leg> Ahead(int count) => Ahead(Current, count);

    internal static List<Leg> Ahead(State? state, int count)
    {
        var legs = new List<Leg>();
        if (state is not { } s || s.Systems.Count == 0) return legs;
        for (var k = 1; k <= count && s.Index + k < s.Systems.Count; k++)
        {
            var i = s.Index + k;
            legs.Add(new Leg(k, s.Systems[i - 1], s.Systems[i], i + 1 < s.Systems.Count ? s.Systems[i + 1] : null));
        }
        return legs;
    }

    /// <summary>The gate out of the current system and the arrival and exit gates ahead.</summary>
    internal static IEnumerable<Leg> TravelLegs(IReadOnlyList<long> systems, int index, int ahead)
    {
        for (var i = index; i < systems.Count && i - index <= ahead; i++)
            yield return new(i - index, i > index ? systems[i - 1] : null, systems[i],
                i + 1 < systems.Count ? systems[i + 1] : null);
    }

    private static int NextDestinationIndex(State route)
    {
        // Walk back from the endpoint to identify the intended visit on routes that revisit a system.
        var at = route.Systems.Count - 1;
        foreach (var destination in route.Destinations.Reverse())
            while (at >= 0 && route.Systems[at] != destination)
                at--;
        return at;
    }

    internal static int[]? WaypointIndices(IReadOnlyList<long> path, IReadOnlyList<long> destinations)
    {
        if (path.Count == 0 || destinations.Count == 0 || path[^1] != destinations[^1]) return null;
        var stops = new int[destinations.Count];
        var at = path.Count - 1;
        for (var i = stops.Length - 1; i >= 0; i--)
        {
            while (at >= 0 && path[at] != destinations[i]) at--;
            if (at < 0) return null;
            stops[i] = at;
        }
        return stops;
    }

    private static State Reach(State route, long system, long? dockedAt = null)
    {
        var destinations = route.Destinations;
        var locations = route.WaypointLocations;
        var count = 0;
        while (count < destinations.Count && destinations[count] == system
            && (locations is null || locations[count] == system || locations[count] == dockedAt)) count++;
        return count == 0 ? route : route with { Destinations = destinations.Skip(count).ToArray(),
            WaypointLocations = locations?.Skip(count).ToArray() };
    }

    private static int IndexOf(IReadOnlyList<long> list, long value, int from)
    {
        for (var i = from; i < list.Count; i++)
            if (list[i] == value) return i;
        return -1;
    }

    /// <summary>The systems from origin through every destination in turn (null when one is unreachable).</summary>
    internal static List<long>? Build(long origin, IReadOnlyList<long> destinations, bool secure, Func<long, long, bool, List<long>?> plan)
    {
        var path = new List<long> { origin };
        foreach (var d in destinations)
        {
            if (d == path[^1]) continue;
            if (path.Count > 1 && path[^1] == Galaxy.Zarzakh) return null;
            if (plan(path[^1], d, secure) is not { Count: > 0 } leg) return null;
            path.AddRange(leg.Skip(1));
        }
        return path;
    }
}
