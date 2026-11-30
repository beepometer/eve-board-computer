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
        bool Following, DateTime SetAt, DateTime LastMove, bool WatchOnly = false)
    {
        public long Here => Systems.Count == 0 ? 0 : Systems[Index];
        public int JumpsLeft => Math.Max(0, Systems.Count - 1 - Index);
    }

    public enum Change { None, OnRoute, Waypoint, Replanned, Left, Arrived, Unreachable }

    /// <summary>A plan is dropped after this long without a jump (the pilot docked up or logged off).</summary>
    public static readonly TimeSpan Idle = TimeSpan.FromHours(3);

    private readonly object _lock = new();
    private State? _state;
    private int _off;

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
        Func<long, long, bool, List<long>?> plan, DateTime now, bool watchOnly = false)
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
            return _state = new State(dests, path ?? [], 0, secure, given && !watchOnly ? "set" : "planned", true, now, now, watchOnly);
        }
    }

    public void Clear()
    {
        lock (_lock) _state = null;
    }

    /// <summary>The pilot is in this system now.</summary>
    public Change Moved(long system, Func<long, long, bool, List<long>?> plan, DateTime now)
    {
        lock (_lock)
        {
            if (_state is not { } s || system == 0) return Change.None;
            if (now - s.LastMove > Idle) { _state = null; return Change.Left; }
            if (s.Systems.Count == 0)
            {
                // Set while the position was unknown: plan from the first known system
                if (Build(system, s.Destinations, s.Secure, plan) is not { } fresh)
                {
                    _state = null;
                    return Change.Unreachable;
                }
                _state = s with { Systems = fresh, Index = 0, LastMove = now };
                return Change.Replanned;
            }
            if (system == s.Here) return Change.None;
            var dests = s.Destinations.ToList();
            var reached = false;
            while (dests.Count > 0 && dests[0] == system) { dests.RemoveAt(0); reached = true; }
            if (dests.Count == 0) { _state = null; return Change.Arrived; }

            var at = IndexOf(s.Systems, system, s.Index + 1);
            if (at > 0)
            {
                _off = 0;
                _state = s with { Destinations = dests, Index = at, Following = true, LastMove = now };
                return reached ? Change.Waypoint : Change.OnRoute;
            }

            if (s.WatchOnly)
            {
                _state = null;
                return Change.Left;
            }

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
                _state = null;
                return Change.Left;
            }
            // Flying by hand for now: plan again from here, warn again once the jumps follow it
            _state = s with { Destinations = dests, Systems = again, Index = 0, Source = "inferred", Following = false, LastMove = now };
            return Change.Replanned;
        }
    }

    internal bool RestrictZarzakhDeparture(long exitSystem, Func<long, long, bool, List<long>?> plan)
    {
        lock (_lock)
        {
            if (_state is not { Here: Galaxy.Zarzakh, JumpsLeft: > 0 } s || s.Systems[s.Index + 1] == exitSystem)
                return false;
            if (s.WatchOnly)
            {
                _state = null;
                return true;
            }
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

    private static int IndexOf(IReadOnlyList<long> list, long value, int from)
    {
        for (var i = from; i < list.Count; i++)
            if (list[i] == value) return i;
        return -1;
    }

    /// <summary>The systems from origin through every destination in turn (null when one is unreachable).</summary>
    private static List<long>? Build(long origin, IReadOnlyList<long> destinations, bool secure, Func<long, long, bool, List<long>?> plan)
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
