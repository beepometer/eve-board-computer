namespace EveBoardComputer.Sde;

/// <summary>Jump distances over the SDE stargate graph (no ESI calls).</summary>
public static class Galaxy
{
    /// <summary>EVE's high-sec test uses the true value: ≥ 0.45 displays as 0.5.</summary>
    public static bool IsHighSec(SdeLite sde, long systemId)
        => sde.Systems.TryGetValue(systemId, out var s) && s.Security >= 0.45;

    /// <summary>Jumps from origin to every reachable system within maxJumps. highSecOnly never routes through low/null.</summary>
    public static Dictionary<long, int> Distances(SdeLite sde, long origin, int maxJumps, bool highSecOnly)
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
            foreach (var next in sde.Gates.GetValueOrDefault(cur) ?? [])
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
    /// fewest jumps. Secure: like the client's "safer" preference, any number of high-sec jumps
    /// before one low- or null-sec system (Dijkstra, a low/null system costs 1000 jumps).
    /// Ties are broken by the gate order in the SDE, so a tie may differ from the client's choice.
    /// </summary>
    public static List<long>? Route(SdeLite sde, long origin, long destination, bool secure = false)
    {
        if (origin == destination) return [origin];
        if (!sde.Systems.ContainsKey(origin) || !sde.Systems.ContainsKey(destination)) return null;
        var cost = new Dictionary<long, int> { [origin] = 0 };
        var from = new Dictionary<long, long>();
        var queue = new PriorityQueue<long, int>();
        queue.Enqueue(origin, 0);
        while (queue.TryDequeue(out var cur, out var c))
        {
            if (c > cost[cur]) continue;
            if (cur == destination) break;
            foreach (var next in sde.Gates.GetValueOrDefault(cur) ?? [])
            {
                var step = secure && !IsHighSec(sde, next) ? 1000 : 1;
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
}
