using System.ComponentModel;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Navigation intel: wormhole classes and statics, multi-stop route optimization, hottest systems nearby.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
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

    [McpServerTool(Name = "eve_wormhole"), Description("Wormhole intel from CCP's static data and Pathfinder's statics table: for a J-space system name (e.g. 'J123450', 'Thera') its class and static connections (destination class, lifetime, total and per-jump mass); or for a wormhole code (e.g. 'H296', 'K162') where it leads and its mass/lifetime limits.")]
    public static Task<string> Wormhole(
        SdeService sdeService,
        WormholeStore wormholes,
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

            // WormholeSystems' table (MIT): class, effect and statics of every J-space system
            var wh = wormholes.Data;
            if (wh is not null && wh.Holes.TryGetValue(q, out var info) && hole is null)
                return new { wormhole = WsHole(wh, info) };
            if (wh is not null && wh.SystemsByName.TryGetValue(q, out var js))
            {
                return new
                {
                    system = js.Name,
                    @class = wh.Area(js.Class),
                    region = sde.Systems.TryGetValue(js.Id, out var ks) ? sde.RegionNames.GetValueOrDefault(ks.RegionId) : null,
                    effect = js.Effect,
                    effect_strength = wh.EffectFor(js.Effect, js.Class),
                    shattered = js.Shattered ? "Shattered: no moons, no structures to anchor" + (js.Class == 13 ? "; frigate-size hulls only" : "") : null,
                    statics = js.Statics.Select(code => wh.Holes.TryGetValue(code, out var h) ? WsHole(wh, h) : new { code }).ToList(),
                    source = "WormholeSystems data (MIT); CCP static data"
                };
            }

            if (!sde.SystemByName.TryGetValue(q, out var systemId))
                throw new ArgumentException($"'{query}' is neither a known system nor a wormhole code.");
            var sys = sde.Systems[systemId];
            var wclass = sde.ConstellationWormholeClass.TryGetValue(sys.ConstellationId, out var cc) ? cc
                : sde.RegionWormholeClass.GetValueOrDefault(sys.RegionId);
            var statics = wormholes.Statics.GetValueOrDefault(systemId) ?? [];
            return new
            {
                system = sys.Name,
                @class = wclass > 0 ? ClassName(wclass) : null,
                region = sde.RegionNames.GetValueOrDefault(sys.RegionId),
                statics = statics.Select(t => sde.Wormholes.TryGetValue(t, out var w) ? Hole(w) : (object)new { type_id = t }).ToList(),
                note = statics.Count == 0 ? "No statics listed (k-space, or not in the statics table)." : "Statics from Pathfinder's table (MIT); wormhole properties from CCP's SDE."
            };
        });

    private static object WsHole(WormholeData wh, WormholeData.Hole h) => new
    {
        code = h.Code,
        leads_to = wh.Area(h.Destination),
        appears_in = h.Sources.Select(wh.Area).Distinct().ToList(),
        lifetime_hours = h.LifetimeHours,
        total_mass = h.TotalMass > 0 ? Mass(h.TotalMass) : null,
        max_ship_mass_per_jump = h.JumpMass > 0 ? Mass(h.JumpMass) : null,
        fits = h.JumpMass >= 1_000_000_000 ? "capitals" : h.JumpMass >= 300_000_000 ? "battleships" : h.JumpMass >= 62_000_000 ? "battlecruisers and smaller" : h.JumpMass >= 5_000_000 ? "frigates and destroyers" : h.JumpMass > 0 ? "small ships only" : null,
        regenerates = h.MassRegen > 0 ? true : (bool?)null,
        signature_strength_pct = h.SignatureStrength,
        @static = h.Static
    };

    [McpServerTool(Name = "eve_signature"), Description("Look up a cosmic signature or site by full or partial name, or paste a probe scanner list. Returns the site category, spawn areas, and wormhole destination. Covers WormholeSystems data and sourced Fractured Skies sites.")]
    public static Task<string> Signature(
        WormholeStore wormholes,
        [Description("Site name (or part), or a probe scanner paste")] string query,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(() =>
        {
            var wh = wormholes.Data;
            var downloaded = wh?.Sites ?? [];
            var curated = CurrentSignatureSites.All.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            var existingNames = downloaded.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sites = downloaded.Select(s => curated.TryGetValue(s.Name, out var entry) ? s with { Aliases = entry.Aliases } : s)
                .Concat(curated.Values.Where(s => !existingNames.Contains(s.Name))).ToList();
            string Area(int id) => wh?.AreaNames.GetValueOrDefault(id.ToString()) ?? ClassName(id);
            // A probe-scanner paste is tab-separated: ID, group, category, name, signal %, distance
            var lines = query.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var names = lines.Length > 1 || query.Contains('\t')
                ? lines.Select(l => l.Split('\t')).Select(c => (id: c.ElementAtOrDefault(0), name: c.Length > 3 ? c[3] : c.Last(), group: c.ElementAtOrDefault(2))).ToList()
                : [(id: (string?)null, name: query.Trim(), group: (string?)null)];
            var results = names.Select(n =>
            {
                if (string.IsNullOrWhiteSpace(n.name))
                    return (object)new { signature = n.id, group = n.group, note = "Not scanned down yet: probe it to 25%+ to see the name." };
                var hits = sites.Where(s => s.Name.Equals(n.name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 0)
                    hits = sites.Where(s => s.Aliases?.Contains(n.name, StringComparer.OrdinalIgnoreCase) == true).ToList();
                if (hits.Count == 0)
                    hits = sites.Where(s => s.Name.Contains(n.name, StringComparison.OrdinalIgnoreCase)
                        || s.Aliases?.Any(alias => alias.Contains(n.name, StringComparison.OrdinalIgnoreCase)) == true).Take(8).ToList();
                var missing = hits.Count == 0;
                return new
                {
                    signature = n.id,
                    query = n.name,
                    matches = hits.Select(h => new
                    {
                        name = h.Name,
                        category = h.Category,
                        wormhole = h.WormholeCode,
                        leads_to = h.TargetClass is { } tc ? Area(tc) : null,
                        spawns_in = h.SpawnAreas.Select(Area).Distinct().ToList(),
                        source = h.Source
                    }).ToList(),
                    note = !missing ? null : wh is null
                        ? "Not in signature data. Update static data for more sites." : "Not in signature data.",
                    wiki = missing ? "https://wiki.eveuniversity.org/Special:Search?search=" + Uri.EscapeDataString(n.name) : null
                };
            }).ToList();
            return Task.FromResult<object?>(new { results, source = wh is null ? null : "WormholeSystems signature data (MIT)" });
        });

    [McpServerTool(Name = "eve_danger"), Description("How dangerous systems are right now compared with their normal level: for each system, ship kills in the last hour (ESI) against what is usual for this UTC hour (from CCP's monthly economic report kill dump), plus last month's total and the quietest and busiest hours of the day. Use before a trip, a ratting session or picking where to run sites.")]
    public static Task<string> Danger(
        SdeService sdeService,
        UniverseService universe,
        DangerBaselineStore dangerBaseline,
        [Description("Comma-separated system names")] string systems,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var baseline = dangerBaseline.Current;
            var live = await UniverseService.ActivityAsync(() => universe.GetSystemKillsPageAsync(ct), k => k.SystemId, ct);
            var hour = DateTime.UtcNow.Hour;
            var names = systems.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList();
            if (names.Count == 0) throw new ArgumentException("Give at least one system name.");
            return new
            {
                baseline_month = baseline?.Month,
                kill_feed = live is null ? "unavailable" : "available",
                hour_utc = hour,
                systems = names.Select(n =>
                {
                    if (sde.TryResolveSystem(n) is not { } id)
                        return (object)new { system = n, error = "unknown system" };
                    var sys = sde.Systems[id];
                    var k = live?.GetValueOrDefault(id);
                    long? kills = live is null ? null : k?.ShipKills ?? 0;
                    var hours = baseline?.Hours(id);
                    return new
                    {
                        system = sys.Name,
                        security = Math.Round(sys.Security, 1, MidpointRounding.AwayFromZero),
                        ship_kills_last_hour = kills,
                        pod_kills_last_hour = live is null ? (long?)null : k?.PodKills ?? 0,
                        usual_for_this_hour = baseline is null ? (double?)null : Math.Round(baseline.Expected(id, hour), 2),
                        verdict = kills is { } observed ? baseline?.Compare(id, observed, hour) ?? (observed >= 3 ? "active" : "normal") : null,
                        losses_last_month = baseline?.MonthTotal(id),
                        quietest_hours_utc = hours is { } h ? $"{h.Quietest:00}:00-{(h.Quietest + 2) % 24:00}:00" : null,
                        busiest_hours_utc = hours is { } b ? $"{b.Busiest:00}:00-{(b.Busiest + 2) % 24:00}:00" : null
                    };
                }).ToList(),
                note = baseline is null ? "No baseline yet (it downloads in the background from CCP's monthly economic report)." : "ESI's hourly ship kills include ships killed by NPCs and CONCORD."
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
            long Sys(string n) => sde.ResolveSystem(n);
            long origin;
            if (start is not null) origin = Sys(start);
            else origin = (await me.GetAsync<CharLocation>(me.ResolveCharacter(character), "location", ct))?.SolarSystemId
                          ?? throw new ArgumentException("Give a start system.");
            var targets = stops.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Sys).Distinct().Where(t => t != origin).ToList();
            if (targets.Count == 0) throw new ArgumentException("Give at least one stop.");
            if (targets.Count > 20) throw new ArgumentException("At most 20 stops.");

            return PlanMultiRoute(sde, origin, targets, returnToStart, highSecOnly);
        });

    private const int Unreachable = int.MaxValue;

    internal static object PlanMultiRoute(SdeLite sde, long origin, List<long> targets, bool returnToStart, bool highSecOnly)
    {
        var nodes = new List<long> { origin };
        nodes.AddRange(targets);
        var dist = new int[nodes.Count, nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            var d = Galaxy.Distances(sde, nodes[i], 200, highSecOnly);
            for (var j = 0; j < nodes.Count; j++)
                dist[i, j] = d.TryGetValue(nodes[j], out var v) ? v : Unreachable;
        }
        var unreachable = targets.Where((t, i) => dist[0, i + 1] == Unreachable).Select(t => sde.Systems[t].Name).ToList();
        if (unreachable.Count > 0)
            throw new ArgumentException($"Not reachable{(highSecOnly ? " through high-sec" : "")}: {string.Join(", ", unreachable)}.");

        if (returnToStart && Enumerable.Range(1, targets.Count).All(i => dist[i, 0] == Unreachable))
            throw new ArgumentException($"Return to {sde.Systems[origin].Name} is unreachable{(highSecOnly ? " through high-sec" : "")}.");

        var (best, cost, givenOrderCost) = OptimizeStops(dist, returnToStart);
        if (cost == Unreachable)
            throw new ArgumentException("No route visits every stop with the selected routing policy.");

        var legs = new List<object>();
        var from = 0;
        foreach (var o in best.Append(returnToStart ? 0 : -1).Where(o => o >= 0))
        {
            legs.Add(new { from = sde.Systems[nodes[from]].Name, to = sde.Systems[nodes[o]].Name, jumps = dist[from, o] });
            from = o;
        }
        return new
        {
            start = sde.Systems[origin].Name,
            routes = highSecOnly ? "high-sec only" : "any security",
            total_jumps = cost,
            saved_vs_given_order = givenOrderCost == Unreachable ? (int?)null : givenOrderCost - cost,
            order = best.Select(o => sde.Systems[nodes[o]].Name).ToList(),
            legs,
            note = "Jump counts from CCP's stargate map. Use eve_set_destination for each leg, and eve_route_danger to check them."
        };
    }

    internal static (List<int> Order, int Cost, int GivenOrderCost) OptimizeStops(int[,] dist, bool returnToStart)
    {
        int Cost(IReadOnlyList<int> order)
        {
            var c = 0;
            var prev = 0;
            foreach (var o in order)
            {
                if (dist[prev, o] == Unreachable) return int.MaxValue;
                c += dist[prev, o];
                prev = o;
            }
            if (!returnToStart) return c;
            return dist[prev, 0] == Unreachable ? int.MaxValue : c + dist[prev, 0];
        }

        var idx = Enumerable.Range(1, dist.GetLength(0) - 1).ToList();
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

        return (best, Cost(best), Cost(idx));
    }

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
                centre = sde.ResolveSystem(near);
            else
                centre = (await me.GetAsync<CharLocation>(me.ResolveCharacter(character), "location", ct))?.SolarSystemId
                         ?? throw new ArgumentException("Give a centre system.");
            if (!sde.Systems.ContainsKey(centre)) throw new ArgumentException("Unknown centre system.");
            var dist = Galaxy.Distances(sde, centre, Math.Clamp(radius, 1, 30), false);
            var kills = await UniverseService.ActivityAsync(() => universe.GetSystemKillsPageAsync(ct), k => k.SystemId, ct);
            var jumps = await UniverseService.ActivityAsync(() => universe.GetSystemJumpsPageAsync(ct), j => j.SystemId, ct);
            long? KillCount(long system, Func<Models.SystemKills, long> get) => kills is null ? null
                : kills.TryGetValue(system, out var row) ? get(row) : 0;
            long? Jumps(long system) => jumps is null ? null : jumps.GetValueOrDefault(system)?.ShipJumps ?? 0;
            Func<long, long?> key = metric.Trim().ToLowerInvariant() switch
            {
                "pod" => s => KillCount(s, k => k.PodKills),
                "npc" => s => KillCount(s, k => k.NpcKills),
                "jumps" => Jumps,
                "ship" => s => KillCount(s, k => k.ShipKills),
                _ => throw new ArgumentException("metric must be ship, pod, npc or jumps.", nameof(metric))
            };
            var rows = dist.Keys.Where(s => key(s) > 0).OrderByDescending(key).ThenBy(s => dist[s]).Take(Math.Clamp(top, 1, 50))
                .Select(s => new
                {
                    system = sde.Systems[s].Name,
                    jumps_away = dist[s],
                    security = Math.Round(sde.Systems[s].Security, 1, MidpointRounding.AwayFromZero),
                    ship_kills = KillCount(s, k => k.ShipKills),
                    pod_kills = KillCount(s, k => k.PodKills),
                    npc_kills = KillCount(s, k => k.NpcKills),
                    jumps_last_hour = Jumps(s)
                }).ToList();
            return new
            {
                centre = sde.Systems[centre].Name,
                radius,
                metric,
                systems_in_range = dist.Count,
                kill_feed = kills is null ? "unavailable" : "available",
                jump_feed = jumps is null ? "unavailable" : "available",
                hottest = rows,
                note = "ESI hourly statistics (updated about once an hour). For live kills use eve_computer or eve_route_danger."
            };
        });
}
