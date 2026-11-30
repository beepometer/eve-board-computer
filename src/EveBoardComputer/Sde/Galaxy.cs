namespace EveBoardComputer.Sde;

/// <summary>Jump distances over the SDE stargate graph (no ESI calls).</summary>
public static class Galaxy
{
    public const long Zarzakh = 30_100_000;
    private static readonly double SaferPenalty = Math.Exp(0.15 * 50); // CCP's default security penalty
    /// <summary>EVE's high-sec test uses the true value: ≥ 0.45 displays as 0.5.</summary>
    public static bool IsHighSec(SdeLite sde, long systemId)
        => sde.Systems.TryGetValue(systemId, out var s) && s.Security >= 0.45;

    /// <summary>Jumps from origin to every reachable system within maxJumps. highSecOnly never routes through low/null.</summary>
    /// <param name="zarzakhExitSystem">The only allowed gate destination when starting under an active lock.</param>
    public static Dictionary<long, int> Distances(SdeLite sde, long origin, int maxJumps, bool highSecOnly, long? zarzakhExitSystem = null)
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
                if (dist.ContainsKey(next) || (highSecOnly && !IsHighSec(sde, next)))
                    continue;
                dist[next] = d + 1;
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
    public static List<long>? Route(SdeLite sde, long origin, long destination, bool secure = false,
        long? zarzakhExitSystem = null, (long From, long To)? avoidGate = null)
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
                if (avoidGate == (cur, next) || avoidGate == (next, cur)) continue;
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
