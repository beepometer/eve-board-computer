using System.ComponentModel;
using eve_mcp_server.Sde;
using eve_mcp_server.Services;
using ModelContextProtocol.Server;

namespace eve_mcp_server.Tools;

/// <summary>Navigation intel: wormhole classes and statics, multi-stop route optimization, hottest systems nearby.</summary>
[McpServerToolType]
public static class NavTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- wormholes ----

    private static string ClassName(int c) => c switch
    {
        >= 1 and <= 6 => $"C{c}",
        7 => "High-sec",
        8 => "Low-sec",
        9 => "Null-sec",
        12 => "Thera",
        13 => "Shattered (frigate)",
        >= 14 and <= 18 => "Drifter",
        25 => "Pochven",
        0 => "unknown (scan the other side)",
        _ => $"class {c}"
    };

    private static string Mass(double kg) => kg >= 1e9 ? $"{kg / 1e9:0.##} bn kg" : $"{kg / 1e6:0.#} M kg";

    private static Dictionary<long, List<long>>? _statics;

    /// <summary>Pathfinder's MIT-licensed export (system → static wormhole types), in a "wormholes" folder next to the SDE folder.</summary>
    private static Dictionary<long, List<long>> Statics(SdeService sdeService)
    {
        if (_statics is not null) return _statics;
        var dataRoot = Path.GetDirectoryName(Path.GetDirectoryName(sdeService.ZipPath)!)!;
        var path = Path.Combine(dataRoot, "wormholes", "system_static.csv");
        var map = new Dictionary<long, List<long>>();
        if (!File.Exists(path)) return map;
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            var p = line.Split(';');
            if (p.Length >= 3 && long.TryParse(p[1], out var sys) && long.TryParse(p[2], out var type))
            {
                if (!map.TryGetValue(sys, out var l)) map[sys] = l = [];
                l.Add(type);
            }
        }
        return _statics = map;
    }

    [McpServerTool(Name = "eve_wormhole"), Description("Wormhole intel from CCP's static data and Pathfinder's statics table: for a J-space system name (e.g. 'J123450', 'Thera') its class and static connections (destination class, lifetime, total and per-jump mass); or for a wormhole code (e.g. 'H296', 'K162') where it leads and its mass/lifetime limits.")]
    public static Task<string> Wormhole(
        SdeService sdeService,
        [Description("J-space system name or wormhole code")] string query,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var q = query.Trim();
            object Hole(SdeWormhole w) => new
            {
                code = w.Code,
                leads_to = ClassName(w.TargetClass),
                lifetime_hours = Math.Round(w.LifetimeHours, 1),
                total_mass = Mass(w.TotalMass),
                max_ship_mass_per_jump = Mass(w.JumpMass),
                fits = w.JumpMass >= 1_000_000_000 ? "capitals" : w.JumpMass >= 300_000_000 ? "battleships" : w.JumpMass >= 62_000_000 ? "battlecruisers and smaller" : w.JumpMass >= 5_000_000 ? "frigates and destroyers" : "small ships only",
                regenerates = w.MassRegen > 0 ? true : (bool?)null
            };

            var hole = sde.Wormholes.Values.FirstOrDefault(w => w.Code.Equals(q, StringComparison.OrdinalIgnoreCase));
            if (hole is not null)
                return new { wormhole = Hole(hole), note = q.Equals("K162", StringComparison.OrdinalIgnoreCase) ? "K162 is the exit side of a wormhole opened from elsewhere; its real class is unknown until scanned from the other side." : null };

            if (!sde.SystemByName.TryGetValue(q, out var systemId))
                throw new ArgumentException($"'{query}' is neither a known system nor a wormhole code.");
            var sys = sde.Systems[systemId];
            var wclass = sde.ConstellationWormholeClass.TryGetValue(sys.ConstellationId, out var cc) ? cc
                : sde.RegionWormholeClass.GetValueOrDefault(sys.RegionId);
            var statics = Statics(sdeService).GetValueOrDefault(systemId) ?? [];
            return new
            {
                system = sys.Name,
                @class = wclass > 0 ? ClassName(wclass) : null,
                region = sde.RegionNames.GetValueOrDefault(sys.RegionId),
                statics = statics.Select(t => sde.Wormholes.TryGetValue(t, out var w) ? Hole(w) : (object)new { type_id = t }).ToList(),
                note = statics.Count == 0 ? "No statics listed (k-space, or not in the statics table)." : "Statics from Pathfinder's table (MIT); wormhole properties from CCP's SDE."
            };
        });

    // ---- multi-stop route ----

    [McpServerTool(Name = "eve_route_multi"), Description("Best order to visit several systems (shopping run, pickups, agent hops): computes jump distances over the stargate map and finds the shortest visiting order (exact up to 9 stops, heuristic beyond), optionally high-sec only and returning to the start. Start defaults to the character's location.")]
    public static Task<string> RouteMulti(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Comma-separated system names to visit")] string stops,
        [Description("Optional start system (default: current location)")] string? start = null,
        [Description("Return to the start at the end (default false)")] bool returnToStart = false,
        [Description("Only use high-sec systems (default true)")] bool highSecOnly = true,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            long Sys(string n) => sde.SystemByName.TryGetValue(n.Trim(), out var id) ? id : throw new ArgumentException($"Unknown system '{n}'.");
            long origin;
            if (start is not null) origin = Sys(start);
            else origin = (await me.GetAsync<CharLocation>(me.ResolveCharacter(character), "location", ct))?.SolarSystemId
                          ?? throw new ArgumentException("Give a start system.");
            var targets = stops.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Sys).Distinct().Where(t => t != origin).ToList();
            if (targets.Count == 0) throw new ArgumentException("Give at least one stop.");
            if (targets.Count > 20) throw new ArgumentException("At most 20 stops.");

            var nodes = new List<long> { origin };
            nodes.AddRange(targets);
            var dist = new int[nodes.Count, nodes.Count];
            for (var i = 0; i < nodes.Count; i++)
            {
                var d = Galaxy.Distances(sde, nodes[i], 200, highSecOnly);
                for (var j = 0; j < nodes.Count; j++)
                    dist[i, j] = d.TryGetValue(nodes[j], out var v) ? v : 9999;
            }
            var unreachable = targets.Where((t, i) => dist[0, i + 1] >= 9999).Select(t => sde.Systems[t].Name).ToList();
            if (unreachable.Count > 0)
                throw new ArgumentException($"Not reachable{(highSecOnly ? " through high-sec" : "")}: {string.Join(", ", unreachable)}.");

            int Cost(IReadOnlyList<int> order)
            {
                var c = 0;
                var prev = 0;
                foreach (var o in order) { c += dist[prev, o]; prev = o; }
                return c + (returnToStart ? dist[prev, 0] : 0);
            }

            var idx = Enumerable.Range(1, targets.Count).ToList();
            List<int> best;
            if (idx.Count <= 9)
            {
                best = idx;
                var bestCost = int.MaxValue;
                foreach (var perm in Permutations(idx))
                {
                    var c = Cost(perm);
                    if (c < bestCost) { bestCost = c; best = perm.ToList(); }
                }
            }
            else
            {
                // Nearest neighbour, then 2-opt improvement
                best = [];
                var left = new HashSet<int>(idx);
                var cur = 0;
                while (left.Count > 0)
                {
                    var next = left.MinBy(n => dist[cur, n]);
                    best.Add(next);
                    left.Remove(next);
                    cur = next;
                }
                for (var improved = true; improved;)
                {
                    improved = false;
                    for (var i = 0; i < best.Count - 1; i++)
                        for (var k = i + 1; k < best.Count; k++)
                        {
                            var candidate = best.Take(i).Concat(best.Skip(i).Take(k - i + 1).Reverse()).Concat(best.Skip(k + 1)).ToList();
                            if (Cost(candidate) < Cost(best)) { best = candidate; improved = true; }
                        }
                }
            }

            var legs = new List<object>();
            var from = 0;
            foreach (var o in best.Append(returnToStart ? 0 : -1).Where(o => o >= 0))
            {
                legs.Add(new { from = sde.Systems[nodes[from]].Name, to = sde.Systems[nodes[o]].Name, jumps = dist[from, o] });
                from = o;
            }
            var naive = Cost(idx);
            return new
            {
                start = sde.Systems[origin].Name,
                routes = highSecOnly ? "high-sec only" : "any security",
                total_jumps = Cost(best),
                saved_vs_given_order = naive - Cost(best),
                order = best.Select(o => sde.Systems[nodes[o]].Name).ToList(),
                legs,
                note = "Jump counts from CCP's stargate map. Use eve_set_destination for each leg, and eve_route_danger to check them."
            };
        });

    private static IEnumerable<IReadOnlyList<int>> Permutations(List<int> items)
    {
        var a = items.ToArray();
        var c = new int[a.Length];
        yield return a.ToArray();
        var i = 0;
        while (i < a.Length)
        {
            if (c[i] < i)
            {
                var j = i % 2 == 0 ? 0 : c[i];
                (a[j], a[i]) = (a[i], a[j]);
                yield return a.ToArray();
                c[i]++;
                i = 0;
            }
            else
            {
                c[i] = 0;
                i++;
            }
        }
    }

    // ---- hottest systems ----

    [McpServerTool(Name = "eve_hot_systems"), Description("Hottest systems near the character (or a given system) in the last hour: ranked by player ship kills (PvP danger), pod kills (gate camps/gank), NPC kills (ratting, often prey), or jumps (traffic). Good for picking where to hunt, rat in peace, or what to avoid.")]
    public static Task<string> HotSystems(
        SdeService sdeService,
        UniverseService universe,
        CharacterDataService me,
        [Description("'ship' (default), 'pod', 'npc' or 'jumps'")] string metric = "ship",
        [Description("Jumps around the centre (default 10, max 30)")] int radius = 10,
        [Description("Optional centre system (default: current location)")] string? near = null,
        [Description("Results (default 10)")] int top = 10,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            long centre;
            if (near is not null)
                centre = sde.SystemByName.TryGetValue(near.Trim(), out var id) ? id : throw new ArgumentException($"Unknown system '{near}'.");
            else
                centre = (await me.GetAsync<CharLocation>(me.ResolveCharacter(character), "location", ct))?.SolarSystemId
                         ?? throw new ArgumentException("Give a centre system.");
            var dist = Galaxy.Distances(sde, centre, Math.Clamp(radius, 1, 30), false);
            var kills = (await universe.GetSystemKillsAsync(ct) ?? []).ToDictionary(k => k.SystemId);
            var jumps = (await universe.GetSystemJumpsAsync(ct) ?? []).ToDictionary(j => j.SystemId, j => j.ShipJumps);
            Func<long, long> key = metric.Trim().ToLowerInvariant() switch
            {
                "pod" => s => kills.GetValueOrDefault(s)?.PodKills ?? 0,
                "npc" => s => kills.GetValueOrDefault(s)?.NpcKills ?? 0,
                "jumps" => s => jumps.GetValueOrDefault(s),
                "ship" => s => kills.GetValueOrDefault(s)?.ShipKills ?? 0,
                _ => throw new ArgumentException("metric must be ship, pod, npc or jumps.", nameof(metric))
            };
            var rows = dist.Keys.Where(s => key(s) > 0).OrderByDescending(key).ThenBy(s => dist[s]).Take(Math.Clamp(top, 1, 50))
                .Select(s => new
                {
                    system = sde.Systems[s].Name,
                    jumps_away = dist[s],
                    security = Math.Round(sde.Systems[s].Security, 1, MidpointRounding.AwayFromZero),
                    ship_kills = kills.GetValueOrDefault(s)?.ShipKills ?? 0,
                    pod_kills = kills.GetValueOrDefault(s)?.PodKills ?? 0,
                    npc_kills = kills.GetValueOrDefault(s)?.NpcKills ?? 0,
                    jumps_last_hour = jumps.GetValueOrDefault(s)
                }).ToList();
            return new
            {
                centre = sde.Systems[centre].Name,
                radius,
                metric,
                systems_in_range = dist.Count,
                hottest = rows,
                note = "ESI hourly statistics (updated about once an hour). For live kills use eve_computer or eve_route_danger."
            };
        });
}
