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
}
