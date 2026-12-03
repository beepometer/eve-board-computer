using System.ComponentModel;
using System.Text.Json.Serialization;
using EveBoardComputer.Dogma;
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

    internal static string ClassName(int c) => c switch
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

    [JsonConverter(typeof(JsonStringEnumConverter<ExplorationKind>))]
    public enum ExplorationKind
    {
        [JsonStringEnumMemberName("wormhole")] Wormhole,
        [JsonStringEnumMemberName("signature")] Signature
    }

    [McpServerTool(Name = "eve_exploration"), ToolSafety(ToolSafety.ReadOnly, OpenWorld = false),
        Description("Look up a wormhole code, J-space system, site name, or probe scan.")]
    public static Task<string> Exploration(
        SdeService sdeService,
        WormholeStore wormholes,
        DogmaService dogmaService,
        [Description("wormhole or signature.")] ExplorationKind kind,
        [Description("Wormhole code or J-space name, or site name or probe scanner paste.")] string query,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (string.IsNullOrWhiteSpace(query))
                throw new ArgumentException("Give an exploration query.", nameof(query));
            var page = new ReferencePage(new { tool = "eve_exploration", kind, query }, limit, cursor, ct);
            return kind switch
            {
                ExplorationKind.Wormhole => page.Record(await Wormhole(sdeService, wormholes, dogmaService, query, ct)),
                ExplorationKind.Signature => Signatures(wormholes, query, page, ct),
                _ => throw new ArgumentException("kind must be wormhole or signature.", nameof(kind))
            };
        });

    private static async Task<object> Wormhole(SdeService sdeService, WormholeStore wormholes, DogmaService dogmaService,
        string query, CancellationToken ct)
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
        if (wh is not null && wh.Holes.TryGetValue(q, out var info))
            return new { wormhole = WsHole(wh, info) };
        if (wh is not null && wh.SystemsByName.TryGetValue(q, out var js))
        {
            var dogma = wh.NeedsDogma(js.Effect, js.Class) ? await dogmaService.GetAsync(sde, ct) : null;
            return new
            {
                system = js.Name,
                @class = wh.Area(js.Class),
                region = sde.Systems.TryGetValue(js.Id, out var ks) ? sde.RegionNames.GetValueOrDefault(ks.RegionId) : null,
                effect = js.Effect,
                effect_strength = wh.EffectFor(js.Effect, js.Class, sde, dogma),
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
    }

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

    internal static List<WormholeData.Site> SignatureSites(WormholeData? wh)
    {
        var downloaded = wh?.Sites ?? [];
        var curated = CurrentSignatureSites.All.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        var existingNames = downloaded.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return downloaded.Select(s => curated.TryGetValue(s.Name, out var entry) ? s with { Aliases = entry.Aliases } : s)
            .Concat(curated.Values.Where(s => !existingNames.Contains(s.Name))).ToList();
    }

    private static object Signatures(WormholeStore wormholes, string query, ReferencePage page, CancellationToken ct)
    {
        var wh = wormholes.Data;
        var sites = SignatureSites(wh);
        string Area(int id) => wh?.AreaNames.GetValueOrDefault(id.ToString()) ?? ClassName(id);
        // A probe-scanner paste is tab-separated: ID, group, category, name, signal %, distance
        var lines = query.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var names = lines.Length > 1 || query.Contains('\t')
            ? lines.Select(l => l.Split('\t')).Select(c => (id: c.ElementAtOrDefault(0), name: c.Length > 3 ? c[3] : c.Last(), group: c.ElementAtOrDefault(2))).ToList()
            : [(id: (string?)null, name: query.Trim(), group: (string?)null)];
        var results = names.Select(n =>
        {
            ct.ThrowIfCancellationRequested();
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
        return page.Rows(results, new { source = wh is null ? null : "WormholeSystems signature data (MIT)" },
            defaultLimit: 10, untrusted: true);
    }

    [McpServerTool(Name = "eve_danger"), Description("Compare hourly ship and pod kills with the monthly baseline for named systems.")]
    public static Task<string> Danger(
        SdeService sdeService,
        UniverseService universe,
        DangerBaselineStore dangerBaseline,
        [Description("Comma-separated system names (max 30).")] string systems,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var baseline = dangerBaseline.Current;
            var live = await UniverseService.ActivityAsync(() => universe.GetSystemKillsPageAsync(ct), k => k.SystemId, ct);
            var hour = DateTime.UtcNow.Hour;
            var names = systems.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length is < 1 or > 30)
                throw new ArgumentException("Give 1 to 30 system names.", nameof(systems));
            var page = new ReferencePage(new { tool = "eve_danger", names }, limit, cursor, ct);
            var rows = names.Select(n =>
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
                    security = Galaxy.RoundSecurity(sys.Security),
                    ship_kills_last_hour = kills,
                    pod_kills_last_hour = live is null ? (long?)null : k?.PodKills ?? 0,
                    usual_for_this_hour = baseline is null ? (double?)null : Math.Round(baseline.Expected(id, hour), 2),
                    verdict = kills is { } observed ? baseline?.Compare(id, observed, hour) ?? (observed >= 3 ? "active" : "normal") : null,
                    losses_last_month = baseline?.MonthTotal(id),
                    quietest_hours_utc = hours is { } h ? $"{h.Quietest:00}:00-{(h.Quietest + 2) % 24:00}:00" : null,
                    busiest_hours_utc = hours is { } b ? $"{b.Busiest:00}:00-{(b.Busiest + 2) % 24:00}:00" : null
                };
            }).ToArray();
            return page.Rows(rows, new
            {
                baseline_month = baseline?.Month,
                kill_feed = live is null ? "unavailable" : "available",
                hour_utc = hour,
                note = baseline is null ? "No baseline yet (it downloads in the background from CCP's monthly economic report)." : "ESI's hourly ship kills include ships killed by NPCs and CONCORD."
            }, field: "systems");
        }, cancellationToken: ct);

    // ---- multi-stop route ----

    [McpServerTool(Name = "eve_route_multi"), Description("Order up to 20 stops by gate distance, optionally high-sec only or returning to the start.")]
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

    [JsonConverter(typeof(JsonStringEnumConverter<ActivityScope>))]
    public enum ActivityScope
    {
        [JsonStringEnumMemberName("nearby")] Nearby,
        [JsonStringEnumMemberName("global")] Global,
        [JsonStringEnumMemberName("systems")] Systems
    }

    [McpServerTool(Name = "eve_hot_systems"), Description("Rank nearby or global systems by hourly jumps or kills, or read counts for specified IDs.")]
    public static Task<string> HotSystems(
        SdeService sdeService,
        UniverseService universe,
        SearchService search,
        CharacterDataService me,
        [Description("nearby (default), global or systems.")] ActivityScope scope = ActivityScope.Nearby,
        [Description("Rank by ship (default), pod, npc or jumps.")] string? metric = null,
        [Description("Nearby: jump radius (default 10, max 30).")] int? radius = null,
        [Description("Nearby: centre system. Defaults to pilot location.")] string? near = null,
        [Description("Nearby: pilot name or ID.")] string? character = null,
        [Description("Systems: comma-separated solar system IDs (max 200).")] string? systemIds = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (scope is not (ActivityScope.Nearby or ActivityScope.Global or ActivityScope.Systems))
                throw new ArgumentException("scope must be nearby, global or systems.", nameof(scope));
            if (scope != ActivityScope.Nearby && (near is not null || radius is not null || character is not null))
                throw new ArgumentException("near, radius and character require scope=nearby.");
            if (scope != ActivityScope.Systems && systemIds is not null)
                throw new ArgumentException("systemIds requires scope=systems.", nameof(systemIds));
            if (scope == ActivityScope.Systems && metric is not null)
                throw new ArgumentException("metric applies to rankings.", nameof(metric));

            var rank = scope == ActivityScope.Systems ? null : metric?.Trim().ToLowerInvariant() ?? "ship";
            if (rank is not (null or "ship" or "pod" or "npc" or "jumps"))
                throw new ArgumentException("metric must be ship, pod, npc or jumps.", nameof(metric));
            var ids = ToolRunner.ParseIds(systemIds, nameof(systemIds), 200);
            if (scope == ActivityScope.Systems && ids.Count == 0)
                throw new ArgumentException("Give at least one system ID.", nameof(systemIds));
            var range = scope == ActivityScope.Nearby ? Math.Clamp(radius ?? 10, 1, 30) : (int?)null;
            var pilot = scope == ActivityScope.Nearby && near is null ? me.ResolveCharacter(character) : null;
            var page = new ReferencePage(new { tool = "eve_hot_systems", scope, rank, range, near,
                pilot_id = pilot?.CharacterId, grant = pilot?.GrantId, ids }, limit, cursor, ct);

            var sde = scope == ActivityScope.Global ? null : await sdeService.GetAsync(ct);
            long? centre = null;
            Dictionary<long, int>? dist = null;
            if (range is { } maxJumps)
            {
                centre = near is not null ? sde!.ResolveSystem(near)
                    : (await me.GetAsync<CharLocation>(pilot!, "location", ct))?.SolarSystemId
                        ?? throw new ArgumentException("Give a centre system.", nameof(near));
                if (!sde!.Systems.ContainsKey(centre.Value))
                    throw new ArgumentException("Unknown centre system.", nameof(near));
                dist = Galaxy.Distances(sde, centre.Value, maxJumps, false);
            }

            var killTask = UniverseService.ActivityAsync(() => universe.GetSystemKillsPageAsync(ct), k => k.SystemId, ct);
            var jumpTask = UniverseService.ActivityAsync(() => universe.GetSystemJumpsPageAsync(ct), j => j.SystemId, ct);
            await Task.WhenAll(killTask, jumpTask);
            var kills = await killTask;
            var jumps = await jumpTask;
            long? KillCount(long system, Func<Models.SystemKills, long> get) => kills is null ? null
                : kills.TryGetValue(system, out var row) ? get(row) : 0;
            long? Jumps(long system) => jumps is null ? null : jumps.GetValueOrDefault(system)?.ShipJumps ?? 0;
            long? Score(long system) => rank switch
            {
                "pod" => KillCount(system, k => k.PodKills),
                "npc" => KillCount(system, k => k.NpcKills),
                "jumps" => Jumps(system),
                _ => KillCount(system, k => k.ShipKills)
            };

            IEnumerable<long> candidates = rank == "jumps" ? jumps?.Keys ?? Enumerable.Empty<long>()
                : kills?.Keys ?? Enumerable.Empty<long>();
            if (dist is not null) candidates = dist.Keys;
            var selected = scope == ActivityScope.Systems ? ids : candidates.Where(id => Score(id) > 0)
                .OrderByDescending(Score).ThenBy(id => dist?.GetValueOrDefault(id)).ThenBy(id => id).ToList();
            var defaultLimit = scope == ActivityScope.Nearby ? 10 : 20;
            var names = scope == ActivityScope.Global
                ? await search.TryGetNamesAsync(selected.Skip(page.Offset).Take(page.PageSize(defaultLimit)), ct) : [];
            var rows = selected.Select(id =>
            {
                var system = sde?.Systems.GetValueOrDefault(id);
                var known = sde is null || system is not null;
                return new
                {
                    system_id = id,
                    name = system?.Name ?? names.GetValueOrDefault(id),
                    status = known ? null : "unknown_system",
                    jumps_away = dist?.GetValueOrDefault(id),
                    security = system is null ? (double?)null : Galaxy.RoundSecurity(system.Security),
                    ship_kills = known ? KillCount(id, k => k.ShipKills) : null,
                    pod_kills = known ? KillCount(id, k => k.PodKills) : null,
                    npc_kills = known ? KillCount(id, k => k.NpcKills) : null,
                    ship_jumps = known ? Jumps(id) : null
                };
            }).ToArray();
            return page.Rows(rows, new
            {
                scope,
                centre = centre is { } id ? sde!.Systems[id].Name : null,
                radius = range,
                metric = rank,
                systems_in_range = dist?.Count,
                checked_at = DateTime.UtcNow,
                kill_feed = kills is null ? "unavailable" : "available",
                jump_feed = jumps is null ? "unavailable" : "available",
                note = "ESI hourly counts. Ship losses can include NPC and CONCORD kills."
            }, defaultLimit, totalKnown: scope == ActivityScope.Systems || (rank == "jumps" ? jumps is not null : kills is not null));
        });
}
