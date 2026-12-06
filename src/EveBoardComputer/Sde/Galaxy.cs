using System.Globalization;

namespace EveBoardComputer.Sde;

/// <summary>Jump distances over the SDE stargate graph (no ESI calls).</summary>
public static class Galaxy
{
    public const long Zarzakh = 30_100_000;
    /// <summary>EVE's high-sec test uses the true value: ≥ 0.45 displays as 0.5.</summary>
    public static bool IsHighSec(SdeLite sde, long systemId)
        => sde.Systems.TryGetValue(systemId, out var s) && s.Security >= 0.45;

    internal static double RoundSecurity(double security)
        => security is > 0 and < 0.05 ? 0.1 : Math.Round(security, 1, MidpointRounding.AwayFromZero);

    internal static string DisplaySecurity(double security)
        => (RoundSecurity(security) + 0d).ToString("0.0", CultureInfo.InvariantCulture);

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
        IReadOnlySet<(long, long)> avoidJumps, SecurityCounts limit, Func<long, bool>? canEnter = null)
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
                if (!counts.FitsWithin(limit) || canEnter?.Invoke(next) == false) continue;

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
                if (dist.ContainsKey(next) || (highSecOnly && !IsHighSec(sde, next))) continue;
                dist[next] = d + 1;
                queue.Enqueue(next);
            }
        }
        return dist;
    }

    internal enum RoutePreference { Shortest, Safer, LessSecure }

    /// <summary>
    /// The systems from origin to destination, both included (null: no stargate path).
    /// Secure uses CCP's default Safer cost. Zarzakh can be an endpoint.
    /// </summary>
    public static List<long>? Route(SdeLite sde, long origin, long destination, bool secure = false, long? zarzakhExitSystem = null,
        IReadOnlySet<(long, long)>? avoidJumps = null)
        => Route(sde, origin, destination, secure ? RoutePreference.Safer : RoutePreference.Shortest,
            zarzakhExitSystem: zarzakhExitSystem, avoidJumps: avoidJumps);

    internal static List<long>? Route(SdeLite sde, long origin, long destination, RoutePreference preference,
        int securityPenalty = 50, long? zarzakhExitSystem = null, IReadOnlySet<(long, long)>? avoidJumps = null)
    {
        if (origin == destination) return [origin];
        if (!sde.Systems.ContainsKey(origin) || !sde.Systems.ContainsKey(destination)) return null;
        var from = Search(sde, origin, Costs(preference, securityPenalty), zarzakhExitSystem, destination, avoidJumps);
        if (!from.ContainsKey(destination)) return null;
        var path = new List<long> { destination };
        while (path[^1] != origin) path.Add(from[path[^1]]);
        path.Reverse();
        return path;
    }

    private readonly record struct RouteCosts(double High, double Low, double Null)
    {
        internal double Enter(double security) => security switch
        {
            <= 0 => Null,
            < 0.45 => Low,
            _ => High
        };
    }

    // https://developers.eveonline.com/docs/guides/route-calculation/#cost-function
    private static RouteCosts Costs(RoutePreference preference, int securityPenalty)
    {
        var penalty = Math.Exp(0.15 * securityPenalty);
        return preference switch
        {
            RoutePreference.Safer => new(0.9, penalty, 2 * penalty),
            RoutePreference.LessSecure => new(penalty, 0.9, 2 * penalty),
            _ => new(1, 1, 1)
        };
    }

    private static readonly RouteCosts[] PinCosts =
    [
        Costs(RoutePreference.Shortest, 0),
        Costs(RoutePreference.Safer, 0), Costs(RoutePreference.Safer, 100),
        Costs(RoutePreference.LessSecure, 0), Costs(RoutePreference.LessSecure, 100)
    ];

    /// <summary>Which ends have the given path as their unique cheapest route in every preference.</summary>
    internal static bool[] ForcedSegments(SdeLite sde, IReadOnlyList<long> path, int start, int end, long? exit)
    {
        var forced = new bool[end - start + 1];
        Array.Fill(forced, true);
        var costs = new double[forced.Length];
        var last = end - start;
        foreach (var weights in PinCosts)
        {
            // Each weighted path cost is affine in exp(0.15 * penalty). A strict lead at
            // both ends of the 0–100 setting range remains strict between them.
            if (last <= 1) break;
            for (var hop = 1; hop <= last; hop++)
                costs[hop] = costs[hop - 1] + weights.Enter(sde.Systems[path[start + hop]].Security);
            var ties = new HashSet<long>();
            var from = Search(sde, path[start], weights, exit, maxCost: costs[last] + Tolerance(costs[last]), ties: ties);
            var matches = true;
            for (var hop = 1; hop <= last; hop++)
            {
                var target = path[start + hop];
                matches &= from.GetValueOrDefault(target) == path[start + hop - 1] && !ties.Contains(target);
                if (hop > 1) forced[hop] &= matches;
            }
            while (last > 1 && !forced[last]) last--;
        }
        // A direct gate is uniquely cheapest: every alternative still pays the arrival cost
        // and incurs at least one additional positive cost.
        return forced;
    }

    private static double Tolerance(double cost) => Math.Max(1e-9, cost * 1e-12);

    private static Dictionary<long, long> Search(
        SdeLite sde, long origin, RouteCosts weights, long? zarzakhExitSystem, long? destination = null,
        IReadOnlySet<(long, long)>? avoidJumps = null, double maxCost = double.PositiveInfinity, HashSet<long>? ties = null)
    {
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
                var arrival = c + weights.Enter(sde.Systems.GetValueOrDefault(next)?.Security ?? 0);
                if (arrival > maxCost) continue;
                if (cost.TryGetValue(next, out var known))
                {
                    if (ties is not null && Math.Abs(known - arrival) <= Tolerance(arrival))
                    {
                        ties.Add(next);
                        continue;
                    }
                    if (known <= arrival) continue;
                }
                cost[next] = arrival;
                from[next] = cur;
                if (ties is not null)
                {
                    if (ties.Contains(cur)) ties.Add(next);
                    else ties.Remove(next);
                }
                queue.Enqueue(next, arrival);
            }
        }
        return from;
    }

    /// <summary>Zarzakh may be a destination. An active emanation lock permits only the gate back to the entry system.</summary>
    private static IEnumerable<long> Exits(SdeLite sde, long origin, long system, long? zarzakhExitSystem)
    {
        var gates = sde.Gates.GetValueOrDefault(system) ?? [];
        if (system != Zarzakh) return gates;
        if (system != origin) return [];
        return zarzakhExitSystem is { } exit ? gates.Where(next => next == exit) : gates;
    }
}
