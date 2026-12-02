using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Decision tools that combine the character's data with CCP's static data
/// (SDE) and kill activity: ship skills, nearby agents, and route danger.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class StrategyTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- ships the character can use ----

    internal static async Task<ToolOutput.PagePayload> ShipEligibilityAsync(SdeService sdeService, CharacterDataService me,
        StoredCharacter who, CharAsset[] ships, ILookup<long, CharAsset> fitItems, CharShip? active,
        bool inventoryComplete, bool shipScanComplete, object coverage, string? detail, ReferencePage page, CancellationToken ct)
    {
        var sde = await sdeService.GetAsync(ct);
        var planner = new SkillPlanner(sde);
        var skills = await CharacterDataService.TryReadAsync(() => me.GetAsync<CharSkills>(who, "skills", ct), ct);
        var levels = skills is null ? null : SkillService.ToLevels(skills);
        var rows = ships.Select(s =>
        {
            var hull = levels is not null && sde.Types.ContainsKey(s.TypeId) ? planner.MissingFor(s.TypeId, levels) : null;
            var fitted = fitItems[s.ItemId].Where(a => a.LocationFlag != "Cargo").Select(a => a.TypeId).Distinct().Order().ToArray();
            var modules = levels is not null && inventoryComplete && fitted.All(sde.Types.ContainsKey)
                ? fitted.Select(t => (Type: t, Missing: planner.MissingFor(t, levels))).Where(x => x.Missing.Count > 0).ToArray()
                : null;
            return (Ship: s, Hull: hull, Modules: modules);
        }).OrderByDescending(r => r.Hull is { Count: 0 }).ThenByDescending(r => r.Ship.ItemId == active?.ShipItemId)
            .ThenBy(r => r.Ship.ItemId).ToArray();

        var summary = new
        {
            coverage,
            skills_available = levels is not null,
            alpha_clone = levels is null ? (bool?)null : SkillService.LooksAlpha(levels),
            observed_stacks = rows.Length,
            flyable = levels is not null && shipScanComplete && rows.All(r => r.Hull is not null)
                ? rows.Where(r => r.Hull is { Count: 0 }).Sum(r => r.Ship.Quantity) : (long?)null,
            total_ships = shipScanComplete ? rows.Sum(r => r.Ship.Quantity) : (long?)null,
            hull_known = detail is null ? (bool?)null : rows.Any(r => r.Hull is not null),
            fitted_eligibility_known = detail is null ? (bool?)null : rows.Any(r => r.Modules is not null)
        };

        if (detail == "blockers")
        {
            var blockers = rows.SelectMany(r => (r.Hull ?? []).Select(b => Blocker("hull", r.Ship.TypeId, b))
                .Concat((r.Modules ?? []).SelectMany(m => m.Missing.Select(b => Blocker("module", m.Type, b))))).ToArray();
            return page.Rows(blockers, summary, totalKnown: shipScanComplete && rows.All(r => r.Hull is not null && r.Modules is not null));
        }

        var names = await me.LookupNamesAsync(who, rows.Skip(page.Offset).Take(page.PageSize(10)).Select(r => r.Ship.LocationId), ct);
        return page.Rows(rows.Select(r => new
        {
            item_id = r.Ship.ItemId,
            type_id = r.Ship.TypeId,
            ship = planner.Name(r.Ship.TypeId),
            location_id = r.Ship.LocationId,
            location = names.DisplayName(r.Ship.LocationId),
            quantity = r.Ship.Quantity,
            packaged = !r.Ship.IsSingleton,
            active = r.Ship.ItemId == active?.ShipItemId,
            can_fly_now = r.Hull is null ? (bool?)null : r.Hull.Count == 0,
            hull_blockers = r.Hull?.Count,
            fitted_eligibility_known = r.Modules is not null,
            unusable_modules = r.Modules?.Length
        }).ToArray(), summary, defaultLimit: 10, untrusted: true, totalKnown: shipScanComplete);

        object Blocker(string source, long typeId, SkillPlanner.Missing b) => new
        {
            source, type_id = typeId, item = planner.Name(typeId),
            skill = $"{b.Skill} {Format.Roman(b.Need)}",
            trained = b.Trained, active = b.Active,
            fix = b.Trained >= b.Need ? "Omega (already trained)" : b.Need <= b.AlphaCap ? "train (Alpha can)" : "train as Omega"
        };
    }

    // ---- agents ----

    private static double RequiredStanding(int level) => 2 * level - 3;

    internal static (double Best, bool Blocked, bool Usable) AgentAccess(int level, double? agent, double? corporation, double? faction)
    {
        var best = Math.Max(agent ?? 0, Math.Max(corporation ?? 0, faction ?? 0));
        var blocked = level > 1 && (agent <= -2 || corporation <= -2 || faction <= -2);
        return (best, blocked, level == 1 || !blocked && best >= RequiredStanding(level));
    }

    [McpServerTool(Name = "eve_find_agents"), Description("Find nearby mission agents by standings and show gaps for the next level.")]
    public static Task<string> FindAgents(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Division: 'Security' (combat, default), 'Distribution' (hauling), 'Mining', or any division name")] string division = "Security",
        [Description("Optional: only this agent level (1-5); default: the highest level the character can use")] int? level = null,
        [Description("Max jumps from the character's current system (default 10, max 30)")] int maxJumps = 10,
        [Description("Only routes through high-sec (default true)")] bool highSecOnly = true,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (level is < 1 or > 5)
                throw new ArgumentOutOfRangeException(nameof(level), "Agent level must be 1–5.");
            var sde = await sdeService.GetAsync(ct);
            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_find_agents", pilot = who.CharacterId, grant = who.GrantId, division, level, maxJumps, highSecOnly, detail }, limit, cursor, ct);
            var location = await me.GetAsync<CharLocation>(who, "location", ct)
                           ?? throw new ArgumentException("Could not read the character's location.");
            var standings = await me.GetAsync<List<Standing>>(who, "standings", ct) ?? [];
            var (levels, _) = await SkillService.LoadSkillsAsync(me, who, ct);

            const long connections = 3359, diplomacy = 3357;
            double Effective(double raw) => raw >= 0
                ? raw + (10 - raw) * 0.04 * levels.Active.GetValueOrDefault(connections)
                : raw + (10 - raw) * 0.04 * levels.Active.GetValueOrDefault(diplomacy);
            var byId = standings.ToDictionary(s => s.FromId, s => Effective(s.Value));
            double? S(long id) => byId.TryGetValue(id, out var v) ? v : null;

            var divisionId = sde.Divisions.FirstOrDefault(d => d.Value.Equals(division.Trim(), StringComparison.OrdinalIgnoreCase)).Key;
            if (divisionId == 0)
                throw new ArgumentException($"Unknown division '{division}'. Known: {string.Join(", ", sde.Divisions.Values.Distinct().Order())}.");

            var dist = Galaxy.Distances(sde, location.SolarSystemId, Math.Clamp(maxJumps, 0, 30), highSecOnly);

            var candidates = sde.Agents
                .Where(a => a.DivisionId == divisionId && a.AgentTypeId == 2) // BasicAgent: regular mission agents
                .Select(a =>
                {
                    var system = sde.StationSystem.GetValueOrDefault(a.LocationId);
                    sde.CorpFaction.TryGetValue(a.CorporationId, out var faction);
                    var access = AgentAccess(a.Level, S(a.Id), S(a.CorporationId), S(faction));
                    return (Agent: a, System: system, Best: access.Best, Blocked: access.Blocked, Usable: access.Usable,
                        Jumps: dist.TryGetValue(system, out var j) ? j : (int?)null);
                })
                .Where(x => x.Jumps is not null && x.System != 0)
                .ToList();

            var usable = candidates.Where(x => x.Usable).ToList();
            var topLevel = level ?? (usable.Count > 0 ? usable.Max(x => x.Agent.Level) : 1);

            object Row((SdeAgent Agent, long System, double Best, bool Blocked, bool Usable, int? Jumps) x) => new
            {
                agent = x.Agent.Name,
                level = x.Agent.Level,
                corporation = sde.CorpNames.GetValueOrDefault(x.Agent.CorporationId),
                system = sde.Systems.TryGetValue(x.System, out var s) ? s.Name : x.System.ToString(),
                security = s is null ? (double?)null : Galaxy.RoundSecurity(s.Security),
                jumps = x.Jumps,
                station_id = x.Agent.LocationId,
                best_standing = Math.Round(x.Best, 2),
                locator = x.Agent.IsLocator ? true : (bool?)null
            };

            var now = usable.Where(x => x.Agent.Level == topLevel).OrderBy(x => x.Jumps).ThenByDescending(x => x.Best).ThenBy(x => x.Agent.Id).ToList();
            var next = candidates.Where(x => x.Agent.Level == topLevel + 1 && !x.Blocked && x.Best < RequiredStanding(x.Agent.Level))
                .OrderByDescending(x => x.Best).ThenBy(x => x.Jumps).ThenBy(x => x.Agent.Id)
                .Select(x => new { gap = Math.Round(RequiredStanding(x.Agent.Level) - x.Best, 2), row = Row(x) }).ToList();

            return ToolProjection.Decision(new
            {
                character = who.Name,
                from = sde.Systems.GetValueOrDefault(location.SolarSystemId)?.Name,
                division = sde.Divisions[divisionId],
                routes = highSecOnly ? "high-sec only" : "any security",
                level_shown = topLevel,
                usable_by_level = usable.GroupBy(x => x.Agent.Level).OrderBy(g => g.Key).ToDictionary(g => $"L{g.Key}", g => g.Count()),
                agents = now.Select(Row).ToList(),
                next_level_closest_to_unlock = next,
                skills_applied = new { connections = levels.Active.GetValueOrDefault(connections), diplomacy = levels.Active.GetValueOrDefault(diplomacy) },
                note = "Standing needed: L2 1.0, L3 3.0, L4 5.0, L5 7.0 (agent, corp or faction). L2–L5 also require each applicable standing above -2."
            }, page, detail, "agents", preview: ["/next_level_closest_to_unlock"]);
        }, cancellationToken: ct);

    // ---- route danger ----

    [JsonConverter(typeof(JsonStringEnumConverter<RouteView>))]
    public enum RouteView
    {
        [JsonStringEnumMemberName("risk")] Risk,
        [JsonStringEnumMemberName("path")] Path
    }

    [McpServerTool(Name = "eve_route_danger"), Description("Plan a gate path or assess gate risk and coverage. Name the pilot in risk view for a checked route.")]
    public static Task<string> RouteDanger(
        SdeService sdeService,
        InfrastructureService infra,
        UniverseService universe,
        SearchService search,
        ZkillClient zkill,
        HazardPriorService hazard,
        CharacterDataService me,
        [Description("Origin system name or ID.")] string origin,
        [Description("System or NPC station name or ID, or structure ID in risk view.")] string destination,
        [Description("shortest (default), secure or insecure.")] string flag = "shortest",
        [Description("Risk: hours of kill history (default 3, max 24).")] int? hours = null,
        [Description("Risk: pilot name or ID for a checked route.")] string? character = null,
        [Description("risk (default) or path.")] RouteView view = RouteView.Risk,
        [Description("Comma-separated system IDs to avoid (max 100).")] string? avoid = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (view is not (RouteView.Path or RouteView.Risk))
                throw new ArgumentException("view must be risk or path.", nameof(view));
            if (view == RouteView.Path && (hours is not null || character is not null))
                throw new ArgumentException("hours and character require view=risk.");
            var avoidIds = ToolRunner.ParseIds(avoid, nameof(avoid), 100);
            flag = flag.Trim().ToLowerInvariant();
            var pilot = character is null ? null : me.ResolveCharacter(character);
            var window = Math.Clamp(hours ?? 3, 1, 24);
            var page = new ReferencePage(new { tool = "eve_route_danger", view, origin, destination, flag, avoidIds,
                window = view == RouteView.Risk ? window : (int?)null,
                pilot_id = pilot?.CharacterId, grant = pilot?.GrantId }, limit, cursor, ct);

            if (view == RouteView.Path && long.TryParse(origin, out var startId) && startId > 0
                && long.TryParse(destination, out var endId) && endId is > 0 and < 60_000_000)
                return await RoutePath(infra, universe, startId, new(endId, endId, endId.ToString()), flag, avoidIds, page, ct);

            var sde = await sdeService.GetAsync(ct);
            var from = sde.ResolveSystem(origin);
            var target = await RouteService.ResolveAsync(destination, sde, search, requireSystem: true, ct, me, pilot);
            if (view == RouteView.Path)
                return await RoutePath(infra, universe, from, target, flag, avoidIds, page, ct);

            var route = await LoadRoute(infra, from, target.SystemId!.Value, flag, avoidIds, ct);
            var hourly = await UniverseService.ActivityAsync(() => universe.GetSystemKillsPageAsync(ct), k => k.SystemId, ct);
            var coverage = await CheckRouteKillsAsync(zkill, sde, route,
                id => !Galaxy.IsHighSec(sde, id) || HasHourlyKills(hourly?.GetValueOrDefault(id)), window, ct);
            // Weekly hour-of-week profiles share the REST cooldown.
            var throttled = coverage.Values.Any(result => result.Coverage == "throttled");
            if (!throttled)
            {
                var checkedIds = coverage.Where(kv => kv.Value.Coverage is "complete" or "partial").Select(kv => kv.Key).ToArray();
                var areas = HazardPriorService.Constellations(sde, checkedIds);
                try { await hazard.EnsureAsync(HazardPriorService.SampleSystems(sde, areas, Math.Min(6, checkedIds.Length)), 6, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or ZkillBusyException or OperationCanceledException) { }
            }
            var now = DateTime.UtcNow;
            var camps = RouteGateCamps(sde, coverage, KillfeedFeature.RouteField(hazard.Store, now));

            var groupIds = coverage.Values.SelectMany(r => r.Page?.Kills ?? []).SelectMany(k => k.Attackers)
                .Select(a => a.AllianceId ?? a.CorporationId ?? 0).Where(id => id > 0);
            var names = await search.TryGetNamesAsync(groupIds.GroupBy(i => i).OrderByDescending(g => g.Count()).Take(50).Select(g => g.Key), ct);

            var systems = RouteWatch.TravelLegs(route, 0, route.Count - 1).Select(leg =>
            {
                var id = leg.System;
                var s = sde.Systems.GetValueOrDefault(id);
                var row = coverage[id];
                var hour = hourly?.GetValueOrDefault(id);
                var hasHourly = s is not null && hourly is not null;
                var pvp = row.PlayerKills;
                var gates = RouteGates(sde, leg, pvp, camps, now);
                var recent = pvp.Count > 0 ? pvp.Max(k => k.KillmailTime) : (DateTime?)null;
                var risk = RouteRisk(pvp.Count, gates, row.Coverage == "complete", hour);
                var prior = hazard.Store.Get(id);
                return new
                {
                    jump = leg.Jumps,
                    system_id = id,
                    system = s?.Name ?? id.ToString(),
                    security = s is null ? (double?)null : Galaxy.RoundSecurity(s.Security),
                    band = s is null ? null : SecurityBand(s.Security),
                    risk,
                    usually = prior?.Usually(now),
                    usual_kills_per_hour = prior is null ? (double?)null : Math.Round(prior.At(now), 2),
                    ship_kills_last_hour = hasHourly ? hour?.ShipKills ?? 0 : (long?)null,
                    pod_kills_last_hour = hasHourly ? hour?.PodKills ?? 0 : (long?)null,
                    window_coverage = row.Coverage,
                    observed_at = row.Page?.CoverageThrough,
                    totals_are_lower_bounds = row.TotalsAreLowerBounds,
                    pvp_kills_window = row.KillCount,
                    kills_on_stargates = row.Page is null ? (int?)null : gates.Sum(gate => gate.Kills),
                    gate_evidence = gates.Length > 0 ? gates : null,
                    last_kill = recent,
                    isk_lost = row.IskLost,
                    attackers = pvp.Count == 0 ? null : pvp.SelectMany(k => k.Attackers)
                        .GroupBy(a => a.AllianceId ?? a.CorporationId ?? 0).Where(g => g.Key > 0)
                        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(3)
                        .Select(g => names.GetValueOrDefault(g.Key, g.Key.ToString())).ToList(),
                    attacker_ships = pvp.Count == 0 ? null : pvp.SelectMany(k => k.Attackers).Select(a => a.ShipTypeId ?? 0)
                        .Where(t => t > 0).GroupBy(t => t).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(4)
                        .Select(g => sde.TypeName(g.Key)).ToList()
                };
            }).ToList();

            var selection = pilot is null ? null : new ActionTools.CheckedRoute(pilot.CharacterId, target.Id, route);
            // Leave room for the route summary and a page of evidence next to an inline handoff.
            var checkedRouteRef = selection is not null && ToolOutput.ByteCount(ToolOutput.Serialize(selection)) > ToolOutput.ByteBudget - 2048
                ? CheckedRouteReferences.GetOrAdd(selection, pilot!.GrantId) : (Guid?)null;
            return page.Rows(systems, new
            {
                from = sde.Systems[from].Name,
                origin_id = from,
                to = target.Name,
                destination_id = target.Id,
                destination_system_id = target.SystemId,
                pilot_id = pilot?.CharacterId,
                flag,
                jumps = route.Count - 1,
                highsec_systems = systems.Count(s => s.band == "high"),
                lowsec_systems = systems.Count(s => s.band == "low"),
                nullsec_systems = systems.Count(s => s.band == "null"),
                unknown_systems = systems.Count(s => s.band is null),
                checked_route = checkedRouteRef is null ? selection : null,
                checked_route_ref = checkedRouteRef,
                window_hours = window,
                observed_at = systems.Min(s => s.observed_at),
                kill_feed = hourly is null ? "unavailable" : "available",
                worst = systems.Where(s => s.risk is "likely gate camp" or "high").OrderBy(s => s.risk == "high")
                    .Take(5).Select(s => $"{s.system} ({s.risk})").ToArray(),
                high_risk_systems = systems.Count(s => s.risk is "likely gate camp" or "high"),
                totals_are_lower_bounds = systems.Any(s => s.totals_are_lower_bounds),
                usually_busy_systems = systems.Count(s => s.usually == "usually busy at this hour"),
                window_coverage = systems.All(s => s.window_coverage == "complete") ? "complete" : "partial",
                coverage_counts = systems.GroupBy(s => s.window_coverage).ToDictionary(group => group.Key, group => group.Count())
            }, defaultLimit: 5);
        });

    private static async Task<object> RoutePath(InfrastructureService infra, UniverseService universe, long from,
        RouteService.Destination target, string flag, List<long> avoid, ReferencePage page, CancellationToken ct)
    {
        var to = target.SystemId!.Value;
        var route = await LoadRoute(infra, from, to, flag, avoid, ct);
        var systems = await Task.WhenAll(route.Select(id => universe.GetSystemAsync(id, ct, details: false)));
        var hops = route.Zip(systems, (id, system) => new
        {
            system_id = id,
            name = system?.Name,
            security = system is null ? (double?)null : Galaxy.RoundSecurity(system.SecurityStatus),
            band = system is null ? null : SecurityBand(system.SecurityStatus)
        }).ToArray();
        return page.Rows(hops, new
        {
            origin_id = from,
            from = hops[0].name,
            destination_id = target.Id,
            destination_system_id = to,
            to = target.Id == to ? hops[^1].name : target.Name,
            flag,
            jumps = hops.Length - 1,
            highsec_systems = hops.Count(h => h.band == "high"),
            lowsec_systems = hops.Count(h => h.band == "low"),
            nullsec_systems = hops.Count(h => h.band == "null"),
            unknown_systems = hops.Count(h => h.band is null)
        });
    }

    private static async Task<List<long>> LoadRoute(InfrastructureService infra, long from, long to, string flag,
        List<long> avoid, CancellationToken ct)
        => await infra.GetRouteAsync(from, to, flag, avoid, ct) is { Count: > 0 } route
            ? route : throw new ToolUserException("Could not calculate route. Check the endpoints, preference and avoid list.");

    internal static string SecurityBand(double security)
        => security >= 0.45 ? "high" : security > 0.0 ? "low" : "null";

    internal sealed record RouteKills(string Coverage, ZkillRecentKills? Page = null)
    {
        public List<ZkillKill> PlayerKills { get; } = (Page?.Kills ?? []).Where(k => !ZkillAttacker.NpcOnly(k.Attackers, k.Zkb)).ToList();
        public bool TotalsAreLowerBounds => Page?.IsPartial == true;
        public int? KillCount => Page is null ? null : PlayerKills.Count;
        public double? IskLost => Page is null ? null : Math.Round(PlayerKills.Sum(k => k.Zkb?.TotalValue ?? 0));
    }

    internal static async Task<Dictionary<long, RouteKills>> CheckRouteKillsAsync(ZkillClient zkill, SdeLite map, IEnumerable<long> route,
        Func<long, bool> eligible, int window, CancellationToken ct)
    {
        var results = new Dictionary<long, RouteKills>();
        var selected = new List<long>();
        foreach (var id in route.Distinct())
        {
            if (!eligible(id)) results[id] = new("skipped");
            else if (selected.Count >= 20) results[id] = new("capped");
            else selected.Add(id);
        }
        var batch = selected.ToArray();
        Random.Shared.Shuffle(batch);
        var throttled = false;
        foreach (var id in batch.GroupBy(id => map.Systems.GetValueOrDefault(id)?.ConstellationId).SelectMany(area => area))
        {
            if (throttled) results[id] = new("throttled");
            else
            {
                try
                {
                    var page = await zkill.RecentSystemKillWindowAsync(map, id, TimeSpan.FromHours(window), ct);
                    results[id] = new(page.IsPartial ? "partial" : "complete", page);
                }
                catch (ZkillBusyException)
                {
                    throttled = true;
                    results[id] = new("throttled");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
                {
                    results[id] = new("failed");
                }
            }
        }
        return results;
    }

    private static bool HasHourlyKills(SystemKills? hour) => hour is { ShipKills: > 0 } or { PodKills: > 0 };

    internal sealed record RouteGate(
        [property: JsonPropertyName("gate_id")] long Id,
        [property: JsonPropertyName("gate")] string Name,
        [property: JsonPropertyName("side")] string? Side,
        [property: JsonPropertyName("kills")] int Kills,
        [property: JsonPropertyName("last_kill")] DateTime? LastKill,
        [property: JsonPropertyName("age_minutes")] int? AgeMinutes,
        [property: JsonPropertyName("kind")] string Kind)
    {
        [JsonPropertyName("on_crossing")] public bool OnCrossing => Side is not null;
    }

    internal static Dictionary<(long System, long Gate), ThreatField.Camp> RouteGateCamps(SdeLite sde,
        IReadOnlyDictionary<long, RouteKills> coverage, ThreatField? field = null)
    {
        var pages = coverage.Where(entry => entry.Value.Page is not null)
            .GroupBy(entry => entry.Value.Page!.CoverageThrough).ToArray();
        var recent = pages.SelectMany(group =>
        {
            var freshSince = group.Key.AddMinutes(-GateReport.KillWindowMinutes);
            return group.SelectMany(entry => entry.Value.PlayerKills
                .Where(kill => kill.KillmailTime >= freshSince && kill.KillmailTime <= group.Key)
                .Select(kill =>
                {
                    var gate = kill.Zkb?.LocationId is { } location && sde.GateDestinations.ContainsKey(location)
                        ? location : (long?)null;
                    return GateReport.Sighting(sde, kill.KillmailId, kill.KillmailTime, entry.Key, gate, kill.Victim,
                        GateReport.Attackers(sde, kill.Attackers), kill.Zkb, group.Key);
                }));
        }).ToList();
        field ??= new ThreatField();
        return pages.SelectMany(group =>
        {
            var freshSince = group.Key.AddMinutes(-GateReport.KillWindowMinutes);
            var systems = group.Select(entry => entry.Key).ToHashSet();
            return field.Camps(recent.Where(kill => kill.Time >= freshSince && kill.Time <= group.Key), group.Key)
                .Where(camp => systems.Contains(camp.SystemId));
        }).ToDictionary(camp => (camp.SystemId, camp.GateId));
    }

    internal static RouteGate[] RouteGates(SdeLite sde, RouteWatch.Leg leg, IReadOnlyList<ZkillKill> kills,
        IReadOnlyDictionary<(long System, long Gate), ThreatField.Camp> camps, DateTime now)
        => kills.Where(kill => kill.Zkb?.LocationId is { } gate && sde.GateDestinations.ContainsKey(gate))
            .GroupBy(kill => kill.Zkb!.LocationId!.Value)
            .Select(group =>
            {
                var last = group.Where(kill => kill.KillmailTime != default && kill.KillmailTime <= now)
                    .Max(kill => (DateTime?)kill.KillmailTime);
                var kind = camps.TryGetValue((leg.System, group.Key), out var camp) ? GateReport.CampKind(camp) : "gate_kill";
                return new RouteGate(group.Key, sde.GateName(group.Key) ?? group.Key.ToString(), leg.Side(sde, group.Key),
                    group.Count(), last, last is { } at ? (int)(now - at).TotalMinutes : null, kind);
            }).OrderByDescending(gate => gate.OnCrossing).ThenByDescending(gate => gate.LastKill).ThenBy(gate => gate.Id).ToArray();

    internal static string RouteRisk(int pvp, IReadOnlyList<RouteGate> gates, bool complete, SystemKills? hour)
    {
        if (gates.Any(gate => gate.OnCrossing && gate.Kind == "likely_camp")) return "likely gate camp";
        if (pvp >= 5) return "high";
        if (pvp > 0 || HasHourlyKills(hour)) return "some activity";
        return complete ? "quiet" : "unknown";
    }

    // ---- helpers ----

    internal static (string Text, int? Level) SplitLevel(string raw)
    {
        var parts = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            var last = parts[^1].ToUpperInvariant();
            int? lvl = last switch { "I" or "1" => 1, "II" or "2" => 2, "III" or "3" => 3, "IV" or "4" => 4, "V" or "5" => 5, _ => null };
            if (lvl is not null)
                return (string.Join(' ', parts[..^1]), lvl);
        }
        return (raw.Trim(), null);
    }


}
