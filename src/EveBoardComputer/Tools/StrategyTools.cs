using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Auth;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Decision tools that combine the character's data with CCP's static data
/// (SDE) and kill activity: skill plans with Alpha/Omega timing, which
/// agents the character can use nearby, and how dangerous a route is.
/// </summary>
[McpServerToolType]
public static class StrategyTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- shared: the character's skills as levels ----

    internal static async Task<(SkillLevels Levels, TrainingAttributes Attrs)> LoadSkillsAsync(
        CharacterDataService me, StoredCharacter who, CancellationToken ct)
    {
        var skills = await me.GetAsync<CharSkills>(who, "skills", ct) ?? new CharSkills();
        var a = await me.GetAsync<CharAttributes>(who, "attributes", ct) ?? new CharAttributes
        {
            Charisma = 17, Intelligence = 17, Memory = 17, Perception = 17, Willpower = 17
        };
        var levels = new SkillLevels(
            skills.Skills.ToDictionary(s => s.SkillId, s => s.TrainedLevel),
            skills.Skills.ToDictionary(s => s.SkillId, s => s.ActiveLevel),
            skills.Skills.ToDictionary(s => s.SkillId, s => s.Skillpoints),
            skills.TotalSp + (skills.UnallocatedSp ?? 0));
        return (levels, new TrainingAttributes(a.Charisma, a.Intelligence, a.Memory, a.Perception, a.Willpower));
    }

    /// <summary>True when the character's active levels sit below trained ones, i.e. an Alpha clone.</summary>
    internal static bool LooksAlpha(SkillLevels l) => l.Trained.Any(kv => l.Active.GetValueOrDefault(kv.Key) < kv.Value);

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
            var (levels, attrs) = await LoadSkillsAsync(me, who, ct);
            var isAlpha = LooksAlpha(levels);

            var needed = new Dictionary<long, int>();
            var resolved = new List<object>();
            var unknown = new List<string>();
            foreach (var raw in targets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var (text, level) = SplitLevel(raw);
                var hit = planner.FindType(text);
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
                    target = isSkill ? $"{hit.Value.Name} {Roman(level ?? 5)}" : hit.Value.Name,
                    can_use_now = missing.Count == 0,
                    usable_as_alpha = alphaPossible,
                    blocked_only_by_alpha_cap = missing.Count > 0 && cappedOnly ? true : (bool?)null,
                    missing = missing.Count == 0 ? null : missing.Select(kv =>
                        $"{planner.Name(kv.Key)} {Roman(kv.Value)} (trained {levels.Trained.GetValueOrDefault(kv.Key)}, active {levels.Active.GetValueOrDefault(kv.Key)}, Alpha max {planner.AlphaCap(kv.Key)})").ToList()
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
                    omega_time = Duration(omega),
                    alpha_time_for_alpha_trainable_steps = alphaSteps.Count > 0 ? Duration(alphaSteps.Sum(s => s.AlphaMinutes ?? 0)) : null,
                    alpha_training = alphaCanTrain
                        ? "free Alpha training available (below 5M total SP)"
                        : $"none: {levels.TotalSp:N0} SP is past the 5,000,000 SP Alpha training limit — only Omega or skill injectors add skills",
                    omega_only_steps = steps.Count(s => s.OmegaOnly)
                },
                steps = steps.Select(s => new
                {
                    skill = $"{s.Skill} {Roman(s.Level)}",
                    sp = s.Sp,
                    omega = Duration(s.OmegaMinutes),
                    alpha = !alphaCanTrain ? "no Alpha training (over 5M SP)" : s.AlphaMinutes is { } m ? Duration(m) : "Omega only",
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
            var (levels, _) = await LoadSkillsAsync(me, who, ct);
            var assets = await me.GetAllPagesAsync<CharAsset>(who, "assets", 20, ct);

            bool IsShip(long typeId) => sde.Types.TryGetValue(typeId, out var t) && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId == 6;
            var ships = assets.Where(a => IsShip(a.TypeId)).ToList();
            var names = await me.GetLocationNamesAsync(who, ships.Select(s => s.LocationId), ct);

            object Blockers(List<SkillPlanner.Missing> m) => m.Select(x => new
            {
                skill = $"{x.Skill} {Roman(x.Need)}",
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
                alpha_clone = LooksAlpha(levels),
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
            var (levels, _) = await LoadSkillsAsync(me, who, ct);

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

    [McpServerTool(Name = "eve_route_danger"), Description("How dangerous a route is right now: plans it (shortest/secure/insecure), then checks recent PvP kills per system from zKillboard and ESI — kills, pod kills, kills on stargates (likely gate camps), attacker groups and ship types, total ISK lost — and rates each system. Origin/destination by name or ID.")]
    public static Task<string> RouteDanger(
        SdeService sdeService,
        InfrastructureService infra,
        UniverseService universe,
        SearchService search,
        ZkillClient zkill,
        [Description("Origin system name or ID")] string origin,
        [Description("Destination system name or ID")] string destination,
        [Description("'shortest' (default), 'secure' or 'insecure'")] string flag = "shortest",
        [Description("Hours of kill history to check (1-24, default 3)")] int hours = 3,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            long System(string text, string param)
            {
                var t = text.Trim();
                if (long.TryParse(t, out var id) && sde.Systems.ContainsKey(id)) return id;
                if (sde.SystemByName.TryGetValue(t, out id)) return id;
                throw new ArgumentException($"Unknown solar system '{text}'.", param);
            }
            var from = System(origin, nameof(origin));
            var to = System(destination, nameof(destination));
            var route = await infra.GetRouteAsync(from, to, flag, null, ct)
                        ?? throw new ArgumentException("No route between those systems.");
            var window = Math.Clamp(hours, 1, 24);

            var hourly = (await universe.GetSystemKillsAsync(ct) ?? []).ToDictionary(k => k.SystemId);
            // zKillboard is a community service: query only systems worth checking, one at a time
            var toCheck = route.Where(id => !Galaxy.IsHighSec(sde, id) || hourly.GetValueOrDefault(id)?.ShipKills > 0)
                .Distinct().Take(20).ToList();
            var kills = new Dictionary<long, List<ZkillKill>>();
            var zkillErrors = 0;
            foreach (var id in toCheck)
            {
                try { kills[id] = await zkill.RecentKillsAsync(id, window * 3600, ct); }
                catch (HttpRequestException) { zkillErrors++; }
            }

            var shipTypes = kills.Values.SelectMany(k => k).SelectMany(k => k.Attackers.Select(a => a.ShipTypeId ?? 0))
                .Where(t => t > 0).ToList();
            var groupIds = kills.Values.SelectMany(k => k).SelectMany(k => k.Attackers.Select(a => a.AllianceId ?? a.CorporationId ?? 0))
                .Where(i => i > 0).ToList();
            var names = await search.TryGetNamesAsync(groupIds.GroupBy(i => i).OrderByDescending(g => g.Count()).Take(50).Select(g => g.Key), ct);

            var systems = route.Select((id, i) =>
            {
                var s = sde.Systems.GetValueOrDefault(id);
                var list = kills.GetValueOrDefault(id) ?? [];
                var pvp = list.Where(k => k.Zkb?.Npc != true).ToList();
                var onGates = pvp.Where(k => k.Zkb?.LocationId is >= 50_000_000 and < 60_000_000).ToList();
                var campGate = onGates.GroupBy(k => k.Zkb!.LocationId).OrderByDescending(g => g.Count()).FirstOrDefault();
                var recent = pvp.Count > 0 ? pvp.Max(k => k.KillmailTime) : (DateTime?)null;
                var risk = pvp.Count == 0 && (hourly.GetValueOrDefault(id)?.ShipKills ?? 0) == 0 ? "quiet"
                    : campGate is { } g && g.Count() >= 2 && recent > DateTime.UtcNow.AddMinutes(-60) ? "likely gate camp"
                    : pvp.Count >= 5 ? "high"
                    : "some activity";
                return new
                {
                    jump = i,
                    system = s?.Name ?? id.ToString(),
                    security = s is null ? (double?)null : Math.Round(s.Security, 1, MidpointRounding.AwayFromZero),
                    risk,
                    ship_kills_last_hour = hourly.GetValueOrDefault(id)?.ShipKills,
                    pod_kills_last_hour = hourly.GetValueOrDefault(id)?.PodKills,
                    pvp_kills_window = kills.ContainsKey(id) ? pvp.Count : (int?)null,
                    kills_on_stargates = onGates.Count > 0 ? onGates.Count : (int?)null,
                    last_kill = recent,
                    isk_lost = pvp.Count > 0 ? Math.Round(pvp.Sum(k => k.Zkb?.TotalValue ?? 0)) : (double?)null,
                    attackers = pvp.Count == 0 ? null : pvp.SelectMany(k => k.Attackers)
                        .GroupBy(a => a.AllianceId ?? a.CorporationId ?? 0).Where(g => g.Key > 0)
                        .OrderByDescending(g => g.Count()).Take(3)
                        .Select(g => names.GetValueOrDefault(g.Key, g.Key.ToString())).ToList(),
                    attacker_ships = pvp.Count == 0 ? null : pvp.SelectMany(k => k.Attackers).Select(a => a.ShipTypeId ?? 0)
                        .Where(t => t > 0).GroupBy(t => t).OrderByDescending(g => g.Count()).Take(4)
                        .Select(g => sde.Types.GetValueOrDefault(g.Key)?.Name ?? g.Key.ToString()).ToList()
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
                systems,
                note = (zkillErrors > 0 ? $"{zkillErrors} zKillboard lookups failed. " : "")
                       + "High-sec systems are only checked on zKillboard when ESI saw ship kills there in the last hour. Data is recent history, not a guarantee."
            };
        });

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

    internal static string Roman(int level) => level switch { 1 => "I", 2 => "II", 3 => "III", 4 => "IV", 5 => "V", _ => level.ToString(CultureInfo.InvariantCulture) };

    internal static string Duration(double minutes)
    {
        if (minutes <= 0)
            return "0m";
        var t = TimeSpan.FromMinutes(minutes);
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))}m";
    }

    public sealed class Standing
    {
        [JsonPropertyName("from_id")] public long FromId { get; set; }
        [JsonPropertyName("from_type")] public string FromType { get; set; } = "";
        [JsonPropertyName("standing")] public double Value { get; set; }
    }
}

// ---- zKillboard ----

public sealed class LiveKill
{
    [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
    [JsonPropertyName("esi")] public LiveKillEsi? Esi { get; set; }
    [JsonPropertyName("zkb")] public ZkillMeta? Zkb { get; set; }
}

public sealed class LiveKillEsi
{
    [JsonPropertyName("killmail_time")] public DateTime KillmailTime { get; set; }
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("victim")] public LiveVictim? Victim { get; set; }
    [JsonPropertyName("attackers")] public List<ZkillAttacker> Attackers { get; set; } = [];
}

public sealed class LiveVictim
{
    [JsonPropertyName("character_id")] public long? CharacterId { get; set; }
    [JsonPropertyName("corporation_id")] public long? CorporationId { get; set; }
    [JsonPropertyName("ship_type_id")] public long ShipTypeId { get; set; }
}

public sealed class ZkillKill
{
    [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
    [JsonPropertyName("killmail_time")] public DateTime KillmailTime { get; set; }
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("attackers")] public List<ZkillAttacker> Attackers { get; set; } = [];
    [JsonPropertyName("zkb")] public ZkillMeta? Zkb { get; set; }
}

public sealed class ZkillAttacker
{
    [JsonPropertyName("alliance_id")] public long? AllianceId { get; set; }
    [JsonPropertyName("corporation_id")] public long? CorporationId { get; set; }
    [JsonPropertyName("ship_type_id")] public long? ShipTypeId { get; set; }
    [JsonPropertyName("character_id")] public long? CharacterId { get; set; }
    [JsonPropertyName("weapon_type_id")] public long? WeaponTypeId { get; set; }
}

public sealed class ZkillMeta
{
    [JsonPropertyName("locationID")] public long? LocationId { get; set; }
    [JsonPropertyName("hash")] public string? Hash { get; set; }
    [JsonPropertyName("totalValue")] public double? TotalValue { get; set; }
    [JsonPropertyName("npc")] public bool? Npc { get; set; }
    [JsonPropertyName("solo")] public bool? Solo { get; set; }
}

/// <summary>zKillboard API client: identifying User-Agent, gzip, a short pause between calls, small in-memory cache.</summary>
public sealed class ZkillClient
{
    private readonly HttpClient _http;
    private readonly Dictionary<string, (DateTimeOffset At, List<ZkillKill> Kills)> _cache = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    public ZkillClient(HttpClient http) => _http = http;

    private readonly Dictionary<long, (DateTimeOffset At, JsonElement Stats)> _statsCache = new();

    /// <summary>zKillboard character stats (danger/gang ratio, recent ships, 7-day activity). Cached 30 minutes.</summary>
    public async Task<JsonElement> CharacterStatsAsync(long characterId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_statsCache.TryGetValue(characterId, out var hit) && hit.At > DateTimeOffset.UtcNow.AddMinutes(-30))
                return hit.Stats;
            var wait = _last.AddMilliseconds(350) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _last = DateTimeOffset.UtcNow;
            using var response = await _http.GetAsync($"https://zkillboard.com/api/stats/characterID/{characterId}/", ct);
            response.EnsureSuccessStatusCode();
            var stats = await JsonSerializer.DeserializeAsync<JsonElement>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            _statsCache[characterId] = (DateTimeOffset.UtcNow, stats);
            Prune(_statsCache, TimeSpan.FromMinutes(30));
            return stats;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>R2Z2 live feed: the newest sequence number.</summary>
    /// <summary>Drop entries older than <paramref name="age"/>, and keep at most 200 (newest first).</summary>
    private static void Prune<TKey, TValue>(Dictionary<TKey, (DateTimeOffset At, TValue Value)> cache, TimeSpan age) where TKey : notnull
    {
        foreach (var old in cache.Where(kv => kv.Value.At < DateTimeOffset.UtcNow - age).Select(kv => kv.Key).ToList())
            cache.Remove(old);
        if (cache.Count > 200)
            foreach (var extra in cache.OrderBy(kv => kv.Value.At).Take(cache.Count - 200).Select(kv => kv.Key).ToList())
                cache.Remove(extra);
    }

    public async Task<long> LiveSequenceAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await _http.GetStringAsync("https://r2z2.zkillboard.com/ephemeral/sequence.json", ct));
        return doc.RootElement.GetProperty("sequence").GetInt64();
    }

    /// <summary>R2Z2 live feed: one killmail by sequence, or null if it does not exist yet.</summary>
    public async Task<LiveKill?> LiveKillAsync(long sequence, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"https://r2z2.zkillboard.com/ephemeral/{sequence}.json", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        // Throttled or the service is struggling: the caller must back off, not move on
        if ((int)response.StatusCode is 403 or 420 or 429 || (int)response.StatusCode >= 500)
            throw new ZkillBusyException((int)response.StatusCode, response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } d ? d - DateTimeOffset.UtcNow : null));
        response.EnsureSuccessStatusCode();
        return await JsonSerializer.DeserializeAsync<LiveKill>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    /// <summary>Losses (newest first): "characterID/123/shipTypeID/456" or "shipTypeID/456".</summary>
    public async Task<List<ZkillKill>> LossesAsync(string filter, CancellationToken ct)
    {
        var url = $"https://zkillboard.com/api/losses/{filter.Trim('/')}/";
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(url, out var hit) && hit.At > DateTimeOffset.UtcNow.AddMinutes(-30))
                return hit.Kills;
            var wait = _last.AddMilliseconds(500) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _last = DateTimeOffset.UtcNow;
            using var response = await _http.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            var kills = await JsonSerializer.DeserializeAsync<List<ZkillKill>>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct) ?? [];
            _cache[url] = (DateTimeOffset.UtcNow, kills);
            Prune(_cache, TimeSpan.FromMinutes(30));
            return kills;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<ZkillKill>> RecentKillsAsync(long systemId, int pastSeconds, CancellationToken ct)
    {
        // zKillboard requires pastSeconds to be a multiple of 3600
        var seconds = Math.Clamp(pastSeconds / 3600 * 3600, 3600, 604800);
        var url = $"https://zkillboard.com/api/kills/systemID/{systemId}/pastSeconds/{seconds}/";
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(url, out var hit) && hit.At > DateTimeOffset.UtcNow.AddMinutes(-5))
                return hit.Kills;
            var wait = _last.AddMilliseconds(500) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _last = DateTimeOffset.UtcNow;
            using var response = await _http.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            var kills = await JsonSerializer.DeserializeAsync<List<ZkillKill>>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct) ?? [];
            _cache[url] = (DateTimeOffset.UtcNow, kills);
            Prune(_cache, TimeSpan.FromMinutes(30));
            return kills;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>zKillboard said "slow down" (429/403/420) or is failing (5xx); RetryAfter when it said how long.</summary>
public sealed class ZkillBusyException(int status, TimeSpan? retryAfter) : Exception($"zKillboard answered {status}")
{
    public int Status { get; } = status;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
