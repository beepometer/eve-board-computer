namespace EveBoardComputer.Sde;

/// <summary>Jump distances over the SDE stargate graph (no ESI calls).</summary>
public static class Galaxy
{
    public const long Zarzakh = 30_100_000;
    private static readonly double SaferPenalty = Math.Exp(0.15 * 50); // CCP's default security penalty
    /// <summary>EVE's high-sec test uses the true value: ≥ 0.45 displays as 0.5.</summary>
    public static bool IsHighSec(SdeLite sde, long systemId)
        => sde.Systems.TryGetValue(systemId, out var s) && s.Security >= 0.45;

    internal readonly record struct SecurityCounts(int Low, int Null)
    {
        internal SecurityCounts Enter(double security) => security switch
        {
            <= 0 => this with { Null = Null + 1 },
            < 0.45 => this with { Low = Low + 1 },
            _ => this
        };

        internal bool FitsWithin(SecurityCounts limit) => Low <= limit.Low && Null <= limit.Null;

        public static SecurityCounts operator -(SecurityCounts left, SecurityCounts right)
            => new(left.Low - right.Low, left.Null - right.Null);
    }

    internal static SecurityCounts CountSecurity(SdeLite sde, IEnumerable<long> arrivals)
        => arrivals.Aggregate(new SecurityCounts(), (counts, system) => counts.Enter(sde.Systems[system].Security));

    private sealed record SecurityStep(long System, SecurityCounts Counts, SecurityStep? Previous);

    /// <summary>The fewest jumps that stay within separate low-sec and null-sec limits.</summary>
    internal static List<long>? RouteWithinSecurity(SdeLite sde, long origin, long destination, long? zarzakhExitSystem,
        IReadOnlySet<(long, long)> avoidJumps, SecurityCounts limit)
    {
        var queue = new Queue<SecurityStep>();
        queue.Enqueue(new(origin, default, null));
        var visits = new Dictionary<long, List<SecurityCounts>> { [origin] = [default] };
        while (queue.TryDequeue(out var step))
        {
            if (step.System == destination)
            {
                var path = new List<long>();
                for (SecurityStep? entry = step; entry is not null; entry = entry.Previous)
                    path.Add(entry.System);
                path.Reverse();
                return path;
            }

            foreach (var next in Exits(sde, origin, step.System, zarzakhExitSystem))
            {
                if (avoidJumps.Contains((step.System, next)) || !sde.Systems.TryGetValue(next, out var system)) continue;
                var counts = step.Counts.Enter(system.Security);
                if (!counts.FitsWithin(limit)) continue;

                // An earlier visit took at most as many jumps. Keep this one only if it
                // leaves more room in at least one security band.
                if (!visits.TryGetValue(next, out var prior)) visits[next] = prior = [];
                else if (prior.Any(seen => seen.FitsWithin(counts))) continue;
                prior.Add(counts);
                queue.Enqueue(new(next, counts, step));
            }
        }
        return null;
    }

    /// <summary>Jumps from origin to every reachable system within maxJumps. highSecOnly never routes through low/null.</summary>
    /// <param name="zarzakhExitSystem">The only allowed gate destination when starting under an active lock.</param>
    public static Dictionary<long, int> Distances(SdeLite sde, long origin, int maxJumps, bool highSecOnly, long? zarzakhExitSystem = null)
        => Distances(sde, origin, maxJumps, highSecOnly, zarzakhExitSystem, ties: null);

    internal static Dictionary<long, int> UniqueShortestDistances(SdeLite sde, long origin, int maxJumps, long? zarzakhExitSystem)
    {
        var ties = new HashSet<long>();
        var distances = Distances(sde, origin, maxJumps, false, zarzakhExitSystem, ties);
        foreach (var system in ties) distances.Remove(system);
        return distances;
    }

    private static Dictionary<long, int> Distances(SdeLite sde, long origin, int maxJumps, bool highSecOnly,
        long? zarzakhExitSystem, HashSet<long>? ties)
    {
        var dist = new Dictionary<long, int> { [origin] = 0 };
        var queue = new Queue<long>();
        queue.Enqueue(origin);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            var d = dist[cur];
            if (d >= maxJumps)
                continue;
            foreach (var next in Exits(sde, origin, cur, zarzakhExitSystem))
            {
                if (highSecOnly && !IsHighSec(sde, next)) continue;
                if (dist.TryGetValue(next, out var known))
                {
                    if (known == d + 1) ties?.Add(next);
                    continue;
                }
                dist[next] = d + 1;
                if (ties?.Contains(cur) == true) ties.Add(next);
                queue.Enqueue(next);
            }
        }
        return dist;
    }

    /// <summary>
    /// The systems from origin to destination, both included (null: no stargate path). Shortest:
    /// fewest jumps. Secure uses CCP's safer costs for high-, low-, and null-sec.
    /// https://developers.eveonline.com/docs/guides/route-calculation/#safer
    /// Zarzakh can be an endpoint.
    /// Equal-cost routes may differ from the client's choice.
    /// </summary>
    public static List<long>? Route(SdeLite sde, long origin, long destination, bool secure = false, long? zarzakhExitSystem = null,
        IReadOnlySet<(long, long)>? avoidJumps = null)
    {
        if (origin == destination) return [origin];
        if (!sde.Systems.ContainsKey(origin) || !sde.Systems.ContainsKey(destination)) return null;
        var cost = new Dictionary<long, double> { [origin] = 0 };
        var from = new Dictionary<long, long>();
        var queue = new PriorityQueue<long, double>();
        queue.Enqueue(origin, 0);
        while (queue.TryDequeue(out var cur, out var c))
        {
            if (c > cost[cur]) continue;
            if (cur == destination) break;
            foreach (var next in Exits(sde, origin, cur, zarzakhExitSystem))
            {
                if (avoidJumps?.Contains((cur, next)) == true) continue;
                var security = sde.Systems.GetValueOrDefault(next)?.Security ?? 0;
                var step = secure ? SaferCost(security) : 1;
                if (cost.TryGetValue(next, out var known) && known <= c + step) continue;
                cost[next] = c + step;
                from[next] = cur;
                queue.Enqueue(next, c + step);
            }
        }
        if (!from.ContainsKey(destination)) return null;
        var path = new List<long> { destination };
        while (path[^1] != origin) path.Add(from[path[^1]]);
        path.Reverse();
        return path;
    }
    private static double SaferCost(double security) => security switch
    {
        <= 0 => 2 * SaferPenalty,
        < 0.45 => SaferPenalty,
        _ => 0.90
    };

    /// <summary>Zarzakh may be a destination. An active emanation lock permits only the gate back to the entry system.</summary>
    private static IEnumerable<long> Exits(SdeLite sde, long origin, long system, long? zarzakhExitSystem)
    {
        var gates = sde.Gates.GetValueOrDefault(system) ?? [];
        if (system != Zarzakh) return gates;
        if (system != origin) return [];
        return zarzakhExitSystem is { } exit ? gates.Where(next => next == exit) : gates;
    }
}
