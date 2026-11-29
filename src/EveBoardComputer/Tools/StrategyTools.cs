using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Decision tools that combine the character's data with CCP's static data
/// (SDE) and kill activity: skill plans with Alpha/Omega timing, which
/// agents the character can use nearby, and how dangerous a route is.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class StrategyTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- skill plan ----

    [McpServerTool(Name = "eve_skill_plan"), Description("Skill plan to use ships, modules or reach skill levels: every missing level in training order (prerequisites first) with SP and time at the character's attributes, for Omega and for Alpha (half speed), marking levels Alpha cannot train and skills already trained but capped by the Alpha clone. Targets by name: 'Gnosis', 'Heavy Pulse Laser II', 'Drones 5', 'Amarr Cruiser IV'.")]
    public static Task<string> SkillPlan(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Comma-separated targets: ship/module/drone names, or skill names with a level ('Drones 5', 'Gunnery IV')")] string targets,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var planner = new SkillPlanner(sde);
            var who = me.ResolveCharacter(character);
            var (levels, attrs) = await SkillService.LoadSkillsAsync(me, who, ct);
            var isAlpha = SkillService.LooksAlpha(levels);

            var needed = new Dictionary<long, int>();
            var resolved = new List<object>();
            var unknown = new List<string>();
            foreach (var raw in targets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var (text, level) = SplitLevel(raw);
                var hit = sde.TryResolveType(text, fuzzy: true);
                if (hit is null)
                {
                    unknown.Add(raw);
                    continue;
                }
                var isSkill = sde.Skills.ContainsKey(hit.Value.Id);
                var req = planner.RequiredSkills(hit.Value.Id, isSkill ? level ?? 5 : null);
                foreach (var (skill, lvl) in req)
                    needed[skill] = Math.Max(lvl, needed.GetValueOrDefault(skill));

                var missing = req.Where(kv => levels.Active.GetValueOrDefault(kv.Key) < kv.Value).ToList();
                var cappedOnly = missing.All(kv => levels.Trained.GetValueOrDefault(kv.Key) >= kv.Value);
                var alphaPossible = req.All(kv => planner.AlphaCap(kv.Key) >= kv.Value);
                resolved.Add(new
                {
                    target = isSkill ? $"{hit.Value.Name} {Format.Roman(level ?? 5)}" : hit.Value.Name,
                    can_use_now = missing.Count == 0,
                    usable_as_alpha = alphaPossible,
                    blocked_only_by_alpha_cap = missing.Count > 0 && cappedOnly ? true : (bool?)null,
                    missing = missing.Count == 0 ? null : missing.Select(kv =>
                        $"{planner.Name(kv.Key)} {Format.Roman(kv.Value)} (trained {levels.Trained.GetValueOrDefault(kv.Key)}, active {levels.Active.GetValueOrDefault(kv.Key)}, Alpha max {planner.AlphaCap(kv.Key)})").ToList()
                });
            }

            var steps = planner.Plan(needed, levels, attrs);
            var omega = steps.Sum(s => s.OmegaMinutes);
            // Past 5M total SP an Alpha clone does not train at all (only injectors add SP)
            var alphaCanTrain = levels.TotalSp < SkillLevels.AlphaFreeTrainingLimit;
            var alphaSteps = alphaCanTrain ? steps.Where(s => !s.OmegaOnly).ToList() : [];
            return new
            {
                character = who.Name,
                clone = isAlpha ? "Alpha (detected: some skills are capped)" : "Omega, or Alpha with nothing capped",
                attributes = attrs,
                targets = resolved,
                unknown = unknown.Count > 0 ? unknown : null,
                training = new
                {
                    steps = steps.Count,
                    sp = steps.Sum(s => s.Sp),
                    omega_time = Format.Duration(omega),
                    alpha_time_for_alpha_trainable_steps = alphaSteps.Count > 0 ? Format.Duration(alphaSteps.Sum(s => s.AlphaMinutes ?? 0)) : null,
                    alpha_training = alphaCanTrain
                        ? "free Alpha training available (below 5M total SP)"
                        : $"none: {Format.Number(levels.TotalSp)} SP is past the 5,000,000 SP Alpha training limit — only Omega or skill injectors add skills",
                    omega_only_steps = steps.Count(s => s.OmegaOnly)
                },
                steps = steps.Select(s => new
                {
                    skill = $"{s.Skill} {Format.Roman(s.Level)}",
                    sp = s.Sp,
                    omega = Format.Duration(s.OmegaMinutes),
                    alpha = !alphaCanTrain ? "no Alpha training (over 5M SP)" : s.AlphaMinutes is { } m ? Format.Duration(m) : "Omega only",
                    attributes = s.Attributes
                }).ToList(),
                note = "Times use the attributes ESI reports; +attribute implants and boosters in the game may shorten them."
            };
        });

    // ---- ships the character can use ----

    [McpServerTool(Name = "eve_me_can_fly"), Description("For every ship the character owns: can they fly it right now, and can they use every fitted module? Lists what blocks each one and whether that is an Alpha-clone cap (trained but inactive) or untrained skills.")]
    public static Task<string> CanFly(
        SdeService sdeService,
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var planner = new SkillPlanner(sde);
            var who = me.ResolveCharacter(character);
            var (levels, _) = await SkillService.LoadSkillsAsync(me, who, ct);
            var assets = await me.GetAllPagesAsync<CharAsset>(who, "assets", 20, ct);

            bool IsShip(long typeId) => sde.Types.TryGetValue(typeId, out var t) && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId == 6;
            var ships = assets.Where(a => IsShip(a.TypeId)).ToList();
            var names = await me.GetLocationNamesAsync(who, ships.Select(s => s.LocationId), ct);

            object Blockers(List<SkillPlanner.Missing> m) => m.Select(x => new
            {
                skill = $"{x.Skill} {Format.Roman(x.Need)}",
                trained = x.Trained,
                active = x.Active,
                fix = x.Trained >= x.Need ? "Omega (already trained)" : x.Need <= x.AlphaCap ? "train (Alpha can)" : "train as Omega"
            }).ToList();

            var rows = ships.Select(s =>
            {
                var shipMissing = planner.MissingFor(s.TypeId, levels);
                var modules = assets.Where(a => a.LocationId == s.ItemId && Eft.IsFitFlag(a.LocationFlag) && a.LocationFlag != "Cargo")
                    .Select(a => a.TypeId).Distinct()
                    .Select(t => (Type: t, Missing: planner.MissingFor(t, levels)))
                    .Where(x => x.Missing.Count > 0)
                    .ToList();
                return new
                {
                    ship = planner.Name(s.TypeId),
                    location = names.GetValueOrDefault(s.LocationId, s.LocationId.ToString()),
                    can_fly_now = shipMissing.Count == 0,
                    ship_blockers = shipMissing.Count > 0 ? Blockers(shipMissing) : null,
                    unusable_modules = modules.Count > 0
                        ? modules.Select(m => new { module = planner.Name(m.Type), blockers = Blockers(m.Missing) }).ToList()
                        : null
                };
            }).OrderByDescending(r => r.can_fly_now).ToList();

            return new
            {
                character = who.Name,
                alpha_clone = SkillService.LooksAlpha(levels),
                flyable = rows.Count(r => r.can_fly_now),
                total = rows.Count,
                ships = rows
            };
        });

    // ---- agents ----

    [McpServerTool(Name = "eve_find_agents"), Description("Mission agents the character can use now, nearest first, using their standings (agent, corporation or faction; Connections/Diplomacy applied) and jump distance from where they are (optionally high-sec-only routes). Also lists the closest agents one level up and the standing still needed.")]
    public static Task<string> FindAgents(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Division: 'Security' (combat, default), 'Distribution' (hauling), 'Mining', or any division name")] string division = "Security",
        [Description("Optional: only this agent level (1-5); default: the highest level the character can use")] int? level = null,
        [Description("Max jumps from the character's current system (default 10, max 30)")] int maxJumps = 10,
        [Description("Only routes through high-sec (default true)")] bool highSecOnly = true,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var who = me.ResolveCharacter(character);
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
            static double Required(int lvl) => lvl switch { 1 => -2.0, 2 => 1.0, 3 => 3.0, 4 => 5.0, _ => 7.0 };

            var candidates = sde.Agents
                .Where(a => a.DivisionId == divisionId && a.AgentTypeId == 2) // BasicAgent: regular mission agents
                .Select(a =>
                {
                    var system = sde.StationSystem.GetValueOrDefault(a.LocationId);
                    sde.CorpFaction.TryGetValue(a.CorporationId, out var faction);
                    var best = new[] { S(a.Id), S(a.CorporationId), faction > 0 ? S(faction) : null }.OfType<double>().DefaultIfEmpty(0).Max();
                    var blockedByNegative = (S(a.CorporationId) ?? 0) <= -2 || (faction > 0 && (S(faction) ?? 0) <= -2);
                    return (Agent: a, System: system, Faction: faction, Best: best, Blocked: blockedByNegative,
                        Jumps: dist.TryGetValue(system, out var j) ? j : (int?)null);
                })
                .Where(x => x.Jumps is not null && x.System != 0)
                .ToList();

            var usable = candidates.Where(x => !x.Blocked && x.Best >= Required(x.Agent.Level)).ToList();
            var topLevel = level ?? (usable.Count > 0 ? usable.Max(x => x.Agent.Level) : 1);

            object Row((SdeAgent Agent, long System, long Faction, double Best, bool Blocked, int? Jumps) x) => new
            {
                agent = x.Agent.Name,
                level = x.Agent.Level,
                corporation = sde.CorpNames.GetValueOrDefault(x.Agent.CorporationId),
                system = sde.Systems.TryGetValue(x.System, out var s) ? s.Name : x.System.ToString(),
                security = s is null ? (double?)null : Math.Round(s.Security, 1, MidpointRounding.AwayFromZero),
                jumps = x.Jumps,
                station_id = x.Agent.LocationId,
                best_standing = Math.Round(x.Best, 2),
                locator = x.Agent.IsLocator ? true : (bool?)null
            };

            var now = usable.Where(x => x.Agent.Level == topLevel).OrderBy(x => x.Jumps).ThenByDescending(x => x.Best).Take(15).ToList();
            var next = candidates.Where(x => x.Agent.Level == topLevel + 1 && !x.Blocked && x.Best < Required(x.Agent.Level))
                .OrderByDescending(x => x.Best).ThenBy(x => x.Jumps).Take(8)
                .Select(x => new { gap = Math.Round(Required(x.Agent.Level) - x.Best, 2), row = Row(x) }).ToList();

            return new
            {
                character = who.Name,
                from = sde.Systems.GetValueOrDefault(location.SolarSystemId)?.Name,
                division = sde.Divisions[divisionId],
                routes = highSecOnly ? "high-sec only" : "any security",
                level_shown = topLevel,
                usable_by_level = usable.GroupBy(x => x.Agent.Level).OrderBy(g => g.Key).ToDictionary(g => $"L{g.Key}", g => g.Count()),
                agents = now.Select(Row).ToList(),
                next_level_closest_to_unlock = next.Count > 0 ? next : null,
                skills_applied = new { connections = levels.Active.GetValueOrDefault(connections), diplomacy = levels.Active.GetValueOrDefault(diplomacy) },
                note = "Standing needed: L2 1.0, L3 3.0, L4 5.0, L5 7.0 (agent, corp or faction). L4+ Security missions want a cruiser/battlecruiser or better."
            };
        });

    // ---- route danger ----

    [McpServerTool(Name = "eve_route_danger"), Description("How dangerous a route is right now: plans it (shortest/secure/insecure), then checks recent PvP kills per system from zKillboard and ESI — kills, pod kills, kills on stargates (likely gate camps), attacker groups and ship types, total ISK lost — and rates each system. Also says which systems are usually busy (or quiet) at this hour of the week, from zKillboard's kill heatmap (cached weekly). Origin/destination by name or ID.")]
    public static Task<string> RouteDanger(
        SdeService sdeService,
        InfrastructureService infra,
        UniverseService universe,
        SearchService search,
        ZkillClient zkill,
        HazardPriorService hazard,
        [Description("Origin system name or ID")] string origin,
        [Description("Destination system name or ID")] string destination,
        [Description("'shortest' (default), 'secure' or 'insecure'")] string flag = "shortest",
        [Description("Hours of kill history to check (1-24, default 3)")] int hours = 3,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var from = sde.ResolveSystem(origin);
            var to = sde.ResolveSystem(destination);
            var route = await infra.GetRouteAsync(from, to, flag, null, ct)
                        ?? throw new ArgumentException("No route between those systems.");
            var window = Math.Clamp(hours, 1, 24);

            var hourly = (await universe.GetSystemKillsAsync(ct) ?? []).ToDictionary(k => k.SystemId);
            var coverage = await CheckRouteKillsAsync(zkill, route,
                id => !Galaxy.IsHighSec(sde, id) || HasHourlyKills(hourly.GetValueOrDefault(id)), window, ct);
            // Weekly hour-of-week profiles share the REST cooldown.
            var throttled = coverage.Values.Any(result => result.Coverage == "throttled");
            if (!throttled)
            {
                var checkedIds = coverage.Where(kv => kv.Value.Coverage is "complete" or "partial").Select(kv => kv.Key);
                try { await hazard.EnsureAsync(checkedIds, 6, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or ZkillBusyException or OperationCanceledException) { }
            }
            var now = DateTime.UtcNow;

            var groupIds = coverage.Values.SelectMany(r => r.Page?.Kills ?? []).SelectMany(k => k.Attackers)
                .Select(a => a.AllianceId ?? a.CorporationId ?? 0).Where(id => id > 0);
            var names = await search.TryGetNamesAsync(groupIds.GroupBy(i => i).OrderByDescending(g => g.Count()).Take(50).Select(g => g.Key), ct);

            var systems = route.Select((id, i) =>
            {
                var s = sde.Systems.GetValueOrDefault(id);
                var row = coverage[id];
                var hour = hourly.GetValueOrDefault(id);
                var pvp = row.PlayerKills;
                var onGates = pvp.Where(k => k.Zkb?.LocationId is >= 50_000_000 and < 60_000_000).ToList();
                var recent = pvp.Count > 0 ? pvp.Max(k => k.KillmailTime) : (DateTime?)null;
                var risk = RouteRisk(pvp.Count, onGates, row.Coverage == "complete", hour, now);
                var prior = hazard.Store.Get(id);
                return new
                {
                    jump = i,
                    system = s?.Name ?? id.ToString(),
                    security = s is null ? (double?)null : Math.Round(s.Security, 1, MidpointRounding.AwayFromZero),
                    risk,
                    usually = prior?.Usually(now),
                    usual_kills_per_hour = prior is null ? (double?)null : Math.Round(prior.At(now), 2),
                    ship_kills_last_hour = hour?.ShipKills,
                    pod_kills_last_hour = hour?.PodKills,
                    window_coverage = row.Coverage,
                    totals_are_lower_bounds = row.TotalsAreLowerBounds,
                    pvp_kills_window = row.KillCount,
                    kills_on_stargates = row.Page is null ? (int?)null : onGates.Count,
                    last_kill = recent,
                    isk_lost = row.IskLost,
                    attackers = pvp.Count == 0 ? null : pvp.SelectMany(k => k.Attackers)
                        .GroupBy(a => a.AllianceId ?? a.CorporationId ?? 0).Where(g => g.Key > 0)
                        .OrderByDescending(g => g.Count()).Take(3)
                        .Select(g => names.GetValueOrDefault(g.Key, g.Key.ToString())).ToList(),
                    attacker_ships = pvp.Count == 0 ? null : pvp.SelectMany(k => k.Attackers).Select(a => a.ShipTypeId ?? 0)
                        .Where(t => t > 0).GroupBy(t => t).OrderByDescending(g => g.Count()).Take(4)
                        .Select(g => sde.TypeName(g.Key)).ToList()
                };
            }).ToList();

            return new
            {
                from = sde.Systems[from].Name,
                to = sde.Systems[to].Name,
                flag,
                jumps = route.Count - 1,
                window_hours = window,
                worst = systems.Where(s => s.risk is "likely gate camp" or "high").Select(s => $"{s.system} ({s.risk})").ToList(),
                usually_busy_now = systems.Where(s => s.usually == "usually busy at this hour").Select(s => $"{s.system} (about {s.usual_kills_per_hour:0.#} kills an hour)").ToList(),
                systems,
                window_coverage = systems.All(s => s.window_coverage == "complete") ? "complete" : "partial"
            };
        });

    internal sealed record RouteKills(string Coverage, ZkillRecentKills? Page = null)
    {
        public List<ZkillKill> PlayerKills { get; } = (Page?.Kills ?? []).Where(k => k.Zkb?.Npc != true).ToList();
        public bool TotalsAreLowerBounds => Page?.IsPartial == true;
        public int? KillCount => Page is null ? null : PlayerKills.Count;
        public double? IskLost => Page is null ? null : Math.Round(PlayerKills.Sum(k => k.Zkb?.TotalValue ?? 0));
    }

    internal static async Task<Dictionary<long, RouteKills>> CheckRouteKillsAsync(ZkillClient zkill, IEnumerable<long> route,
        Func<long, bool> eligible, int window, CancellationToken ct)
    {
        var results = new Dictionary<long, RouteKills>();
        var selected = 0;
        var throttled = false;
        foreach (var id in route.Distinct())
        {
            if (!eligible(id)) results[id] = new("skipped");
            else if (selected++ >= 20) results[id] = new("capped");
            else if (throttled) results[id] = new("throttled");
            else
            {
                try
                {
                    var page = await zkill.RecentKillsAsync(id, window * 3600, ct);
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

    internal static string RouteRisk(int pvp, IReadOnlyList<ZkillKill> onGates, bool complete, SystemKills? hour, DateTime now)
    {
        var freshSince = now.AddHours(-1);
        if (onGates.GroupBy(k => k.Zkb!.LocationId).Any(g => g.Count() >= 2 && g.Any(k => k.KillmailTime >= freshSince)))
            return "likely gate camp";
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

    public sealed class Standing
    {
        [JsonPropertyName("from_id")] public long FromId { get; set; }
        [JsonPropertyName("from_type")] public string FromType { get; set; } = "";
        [JsonPropertyName("standing")] public double Value { get; set; }
    }
}
