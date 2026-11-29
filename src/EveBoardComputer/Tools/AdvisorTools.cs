using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Higher-level advisor tools: a daily briefing, attribute remap planning,
/// ship masteries, mission intel from the SDE, killmail review,
/// notification digest, and SDE updates.
/// </summary>
[McpServerToolType]
public static class AdvisorTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- daily briefing ----

    [McpServerTool(Name = "eve_briefing"), Description("Daily briefing for the character in one call: server status, where they are, wallet change over the last 24h (by source), skill training (now, ETA, queue end, stalls), industry jobs ready, market orders undercut/outbid, contracts waiting, new notifications by type, and things that need attention. Start a session with this.")]
    public static Task<string> Briefing(
        CharacterDataService me,
        GameplayService gameplay,
        SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var attention = new List<string>();
            var problems = new List<string>();
            async Task<T?> Try<T>(string label, Func<Task<T?>> f)
            {
                try { return await f(); }
                catch (EsiApiException ex) { problems.Add($"{label}: {ex.Message}"); return default; }
                catch (Auth.SsoException ex) { problems.Add($"{label}: {ex.Message}"); return default; }
            }

            SdeLite? sde = null;
            try { sde = await sdeService.GetAsync(ct); } catch (ArgumentException) { /* optional */ }
            string Name(long id) => sde?.Types.GetValueOrDefault(id)?.Name ?? id.ToString();
            var since = DateTime.UtcNow.AddHours(-24);

            var status = await Try("server", () => gameplay.GetStatusAsync(ct));
            var location = await Try("location", () => me.GetAsync<CharLocation>(who, "location", ct));
            var ship = await Try("ship", () => me.GetAsync<CharShip>(who, "ship", ct));
            var wallet = await Try("wallet", async () => (double?)await me.GetAsync<double>(who, "wallet", ct));
            var journal = await Try("journal", async () => (List<WalletJournalEntry>?)await me.GetAllPagesAsync<WalletJournalEntry>(who, "wallet/journal", 2, ct)) ?? [];
            var skills = await Try("skills", () => me.GetAsync<CharSkills>(who, "skills", ct));
            var queue = (await Try("queue", () => me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", ct)) ?? []).OrderBy(q => q.QueuePosition).ToList();
            var jobs = await Try("industry", () => me.GetAsync<List<IndustryJob>>(who, "industry/jobs", ct)) ?? [];
            var orders = await Try("orders", () => me.GetAsync<List<CharOrder>>(who, "orders", ct)) ?? [];
            var contracts = await Try("contracts", () => me.GetAsync<List<ContractRow>>(who, "contracts", ct)) ?? [];
            var notes = await Try("notifications", () => me.GetAsync<List<NotificationRow>>(who, "notifications", ct)) ?? [];

            // Skill training
            var training = queue.FirstOrDefault(q => q.FinishDate > DateTime.UtcNow);
            var queueEnd = queue.Where(q => q.FinishDate is not null).Select(q => q.FinishDate).DefaultIfEmpty(null).Max();
            var paused = queue.Count > 0 && queue.All(q => q.FinishDate is null);
            var alpha = skills?.Skills.Any(s => s.ActiveLevel < s.TrainedLevel) == true;
            if (queue.Count == 0) attention.Add("Skill queue is empty: you are not training.");
            else if (paused) attention.Add(alpha ? "Skill queue is stalled: Alpha clone (Omega needed)." : "Skill queue is paused.");
            else if (queueEnd < DateTime.UtcNow.AddHours(24)) attention.Add($"Skill queue runs out {queueEnd:yyyy-MM-dd HH:mm} UTC: add skills.");
            if (skills?.UnallocatedSp > 0) attention.Add($"{skills.UnallocatedSp:N0} unallocated SP waiting to be applied.");

            // Industry
            var ready = jobs.Where(j => j.Status == "active" && j.EndDate <= DateTime.UtcNow).ToList();
            if (ready.Count > 0) attention.Add($"{ready.Count} industry job(s) ready to deliver.");

            // Orders: cheap undercut check on the first 10 distinct items
            var undercut = 0;
            foreach (var g in orders.GroupBy(o => (o.RegionId, o.TypeId)).Take(10))
            {
                try
                {
                    var book = (await me.Market.GetAllOrdersForTypeAsync(g.Key.RegionId, g.Key.TypeId, 2, ct)).Orders;
                    foreach (var o in g)
                    {
                        var isBuy = o.IsBuyOrder == true;
                        var rivals = book.Where(r => r.OrderId != o.OrderId && r.IsBuyOrder == isBuy && r.LocationId == o.LocationId).ToList();
                        if (rivals.Count > 0 && (isBuy ? rivals.Max(r => r.Price) > o.Price : rivals.Min(r => r.Price) < o.Price))
                            undercut++;
                    }
                }
                catch (EsiApiException) { /* skip */ }
            }
            if (undercut > 0) attention.Add($"{undercut} market order(s) undercut/outbid: see eve_me_orders.");

            var waiting = contracts.Where(c => c.Status is "outstanding" or "in_progress").ToList();
            var assignedToMe = waiting.Count(c => c.AssigneeId == who.CharacterId && c.IssuerId != who.CharacterId);
            if (assignedToMe > 0) attention.Add($"{assignedToMe} contract(s) assigned to you are waiting.");

            var recentNotes = notes.Where(n => n.Timestamp >= since).ToList();
            var important = recentNotes.Where(n => ImportantNotification(n.Type)).ToList();
            if (important.Count > 0) attention.Add($"{important.Count} important notification(s): {string.Join(", ", important.Select(n => n.Type).Distinct().Take(5))}.");

            var day = journal.Where(j => j.Date >= since).ToList();
            return new
            {
                character = who.Name,
                server = status is null ? null : new { players = status.Players, vip = status.Vip == true ? true : (bool?)null },
                clone = alpha ? "Alpha" : "Omega",
                location = location is null ? null : new
                {
                    system = sde?.Systems.GetValueOrDefault(location.SolarSystemId)?.Name ?? location.SolarSystemId.ToString(),
                    docked = location.StationId is not null || location.StructureId is not null
                },
                ship = ship is null ? null : $"{Name(ship.ShipTypeId)} \"{ship.ShipName}\"",
                attention = attention.Count > 0 ? attention : ["Nothing urgent."],
                wallet = new
                {
                    balance = wallet,
                    last_24h_net = Math.Round(day.Sum(j => j.Amount ?? 0)),
                    last_24h_by_source = day.GroupBy(j => j.RefType)
                        .Select(g => new { source = g.Key, isk = Math.Round(g.Sum(j => j.Amount ?? 0)) })
                        .OrderByDescending(x => Math.Abs(x.isk)).Take(6).ToList()
                },
                training = new
                {
                    now = training is null ? null : $"{Name(training.SkillId)} {StrategyTools.Roman(training.FinishedLevel)}",
                    finishes = training?.FinishDate,
                    queue_length = queue.Count,
                    queue_ends = queueEnd,
                    total_sp = skills?.TotalSp
                },
                industry = jobs.Count == 0 ? null : new
                {
                    active = jobs.Count(j => j.Status == "active"),
                    ready = ready.Count,
                    next_done = jobs.Where(j => j.Status == "active" && j.EndDate > DateTime.UtcNow).Select(j => (DateTime?)j.EndDate).DefaultIfEmpty(null).Min()
                },
                market = orders.Count == 0 ? null : new { open_orders = orders.Count, undercut_or_outbid = undercut },
                contracts = waiting.Count == 0 ? null : new { open = waiting.Count, assigned_to_you = assignedToMe },
                notifications_24h = recentNotes.Count == 0 ? null : recentNotes.GroupBy(n => n.Type).OrderByDescending(g => g.Count()).Take(8).ToDictionary(g => g.Key, g => g.Count()),
                unavailable = problems.Count > 0 ? problems : null
            };
        });

    private static bool ImportantNotification(string type)
        => type.Contains("War", StringComparison.Ordinal) || type.Contains("Attack", StringComparison.Ordinal)
           || type.Contains("Kill", StringComparison.Ordinal) || type.Contains("Insurance", StringComparison.Ordinal)
           || type.Contains("Structure", StringComparison.Ordinal) || type.Contains("Sov", StringComparison.Ordinal)
           || type.Contains("CorpApp", StringComparison.Ordinal) || type.Contains("Locator", StringComparison.Ordinal);

    // ---- remap ----

    [McpServerTool(Name = "eve_remap_plan"), Description("Best attribute remap for a training plan: by default the character's current skill queue, or given targets (ships/modules/skills). Searches every legal remap (each attribute 17-27), keeps implant bonuses, and reports the time saved versus current attributes, plus remaps available.")]
    public static Task<string> RemapPlan(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Optional: comma-separated targets (like eve_skill_plan). Default: the current skill queue.")] string? targets = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var planner = new SkillPlanner(sde);
            var who = me.ResolveCharacter(character);
            var (levels, attrs) = await StrategyTools.LoadSkillsAsync(me, who, ct);
            var rawAttrs = await me.GetAsync<CharAttributes>(who, "attributes", ct);
            var implants = await me.GetAsync<List<long>>(who, "implants", ct) ?? [];

            // (skill, SP) pairs to train
            var work = new List<(long Skill, long Sp)>();
            string source;
            if (string.IsNullOrWhiteSpace(targets))
            {
                var queue = await me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", ct) ?? [];
                foreach (var q in queue)
                    if (q.LevelEndSp is { } end)
                        work.Add((q.SkillId, Math.Max(0, end - (q.TrainingStartSp ?? q.LevelStartSp ?? 0))));
                source = $"current skill queue ({queue.Count} entries)";
            }
            else
            {
                var needed = new Dictionary<long, int>();
                foreach (var raw in targets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var (text, level) = StrategyTools.SplitLevel(raw);
                    if (planner.FindType(text) is not { } hit)
                        continue;
                    foreach (var (s, l) in planner.RequiredSkills(hit.Id, sde.Skills.ContainsKey(hit.Id) ? level ?? 5 : null))
                        needed[s] = Math.Max(l, needed.GetValueOrDefault(s));
                }
                work = planner.Plan(needed, levels, attrs).Select(s => (s.SkillId, s.Sp)).ToList();
                source = $"plan for: {targets}";
            }
            if (work.Count == 0)
                throw new ArgumentException("Nothing to train in that plan.");

            // Attribute IDs 164..168 ↔ index 0..4 (charisma, intelligence, memory, perception, willpower)
            var bonus = new int[5];
            foreach (var imp in implants)
                if (sde.ImplantBonuses.TryGetValue(imp, out var b))
                    for (var i = 0; i < 5; i++) bonus[i] += b[i];
            int[] current = [attrs.Charisma, attrs.Intelligence, attrs.Memory, attrs.Perception, attrs.Willpower];
            var baseAttrs = current.Select((v, i) => v - bonus[i]).ToArray();
            var budget = baseAttrs.Sum();

            double Minutes(int[] baseAlloc) => work.Sum(w =>
            {
                if (!sde.Skills.TryGetValue(w.Skill, out var info)) return 0;
                var p = baseAlloc[info.Primary - 164] + bonus[info.Primary - 164];
                var s = baseAlloc[info.Secondary - 164] + bonus[info.Secondary - 164];
                return w.Sp / (p + s / 2.0);
            });

            int[]? best = null;
            var bestTime = double.MaxValue;
            for (var c = 17; c <= 27; c++)
            for (var i = 17; i <= 27; i++)
            for (var m = 17; m <= 27; m++)
            for (var p = 17; p <= 27; p++)
            {
                var w = budget - c - i - m - p;
                if (w is < 17 or > 27) continue;
                int[] alloc = [c, i, m, p, w];
                var t = Minutes(alloc);
                if (t < bestTime) { bestTime = t; best = alloc; }
            }

            var now = Minutes(baseAttrs);
            string[] names = ["charisma", "intelligence", "memory", "perception", "willpower"];
            Dictionary<string, int> Show(int[] a) => names.Select((n, idx) => (n, v: a[idx] + bonus[idx])).ToDictionary(x => x.n, x => x.v);
            var regularAvailable = rawAttrs?.RemapAvailable is null || rawAttrs.RemapAvailable <= DateTime.UtcNow;
            return new
            {
                character = who.Name,
                plan = source,
                sp = work.Sum(w => w.Sp),
                current_attributes = Show(baseAttrs),
                current_time = StrategyTools.Duration(now),
                best_remap = best is null ? null : Show(best),
                best_time = StrategyTools.Duration(bestTime),
                saves = StrategyTools.Duration(now - bestTime),
                saves_pct = now > 0 ? Math.Round((now - bestTime) / now * 100, 1) : 0,
                implant_bonus = bonus.Any(x => x != 0) ? names.Select((n, idx) => (n, v: bonus[idx])).Where(x => x.v != 0).ToDictionary(x => x.n, x => x.v) : null,
                remaps = new
                {
                    bonus_remaps = rawAttrs?.BonusRemaps ?? 0,
                    regular_remap = regularAvailable ? "available now" : $"available {rawAttrs!.RemapAvailable:yyyy-MM-dd}",
                    note = "A regular remap has a 1-year cooldown; bonus remaps can be used any time. Worth it when the saving is large and the plan is long."
                },
                note = "Times assume Omega training speed and include current implant bonuses (shown attributes = base + implants)."
            };
        });

    // ---- masteries ----

    [McpServerTool(Name = "eve_ship_mastery"), Description("CCP ship mastery for a ship (levels I-V from the SDE certificates): which level the character has reached and the skills plus training time to reach the next level(s). Mastery is CCP's own guide to flying a hull well.")]
    public static Task<string> ShipMastery(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Ship name, e.g. 'Gnosis', 'Confessor', 'Retriever'")] string ship,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var planner = new SkillPlanner(sde);
            var hit = planner.FindType(ship) ?? throw new ArgumentException($"Unknown ship '{ship}'.", nameof(ship));
            if (!sde.Masteries.TryGetValue(hit.Id, out var masteryLevels))
                throw new ArgumentException($"{hit.Name} has no mastery data.");
            var who = me.ResolveCharacter(character);
            var (levels, attrs) = await StrategyTools.LoadSkillsAsync(me, who, ct);

            Dictionary<long, int> Needed(int level)
            {
                var needed = new Dictionary<long, int>();
                foreach (var (s, l) in planner.RequiredSkills(hit.Id))
                    needed[s] = Math.Max(l, needed.GetValueOrDefault(s));
                foreach (var certId in masteryLevels[level])
                    if (sde.Certificates.TryGetValue(certId, out var cert))
                        foreach (var (skill, grades) in cert.Skills)
                            if (grades[level] > 0)
                                foreach (var (s, l) in planner.RequiredSkills(skill, grades[level]))
                                    needed[s] = Math.Max(l, needed.GetValueOrDefault(s));
                return needed;
            }

            int reached = 0;
            var rows = new List<object>();
            for (var level = 0; level < masteryLevels.Count; level++)
            {
                var needed = Needed(level);
                var missingTrained = needed.Count(kv => levels.Trained.GetValueOrDefault(kv.Key) < kv.Value);
                var missingActive = needed.Count(kv => levels.Active.GetValueOrDefault(kv.Key) < kv.Value);
                if (missingTrained == 0 && reached == level) reached = level + 1;
                var steps = planner.Plan(needed, levels, attrs);
                rows.Add(new
                {
                    mastery = StrategyTools.Roman(level + 1),
                    trained = missingTrained == 0,
                    usable_now = missingActive == 0,
                    to_train = steps.Count == 0 ? null : StrategyTools.Duration(steps.Sum(s => s.OmegaMinutes)),
                    certificates = masteryLevels[level].Select(c => sde.Certificates.GetValueOrDefault(c)?.Name).OfType<string>().ToList(),
                    next_steps = steps.Count == 0 || level > reached ? null
                        : steps.Take(12).Select(s => $"{s.Skill} {StrategyTools.Roman(s.Level)} ({StrategyTools.Duration(s.OmegaMinutes)})").ToList()
                });
            }
            return new
            {
                character = who.Name,
                ship = hit.Name,
                mastery_reached = reached == 0 ? "none" : StrategyTools.Roman(reached),
                levels = rows,
                note = "'trained' counts trained levels (what Omega gives you); 'usable_now' uses active levels (Alpha caps apply)."
            };
        });

    // ---- missions ----

    private static readonly Dictionary<long, (string Deals, string Weak)> NpcDamage = new()
    {
        [500010] = ("Kinetic > Thermal", "Kinetic > Thermal"),    // Guristas
        [500020] = ("Kinetic > Thermal", "Kinetic > Thermal"),    // Serpentis
        [500012] = ("EM > Thermal", "EM > Thermal"),              // Blood Raiders
        [500019] = ("EM > Thermal", "EM > Thermal"),              // Sansha's Nation
        [500011] = ("Explosive > Kinetic", "Explosive > Kinetic"),// Angel Cartel
        [500018] = ("Kinetic > Thermal", "Thermal > Kinetic"),    // Mordu's Legion
        [500003] = ("EM > Thermal", "EM > Thermal"),              // Amarr Empire
        [500007] = ("EM > Thermal", "EM > Thermal"),              // Ammatar Mandate
        [500008] = ("EM > Thermal", "EM > Thermal"),              // Khanid Kingdom
        [500001] = ("Kinetic > Thermal", "Kinetic > Thermal"),    // Caldari State
        [500004] = ("Thermal > Kinetic", "Thermal > Kinetic"),    // Gallente Federation
        [500002] = ("Explosive > Kinetic", "Explosive > Kinetic"),// Minmatar Republic
    };

    private static readonly Dictionary<string, (long Id, string Name)> NpcDamageNames = new()
    {
        ["gurista"] = (500010, "Guristas"), ["serpentis"] = (500020, "Serpentis"), ["blood"] = (500012, "Blood Raiders"),
        ["sansha"] = (500019, "Sansha's Nation"), ["angel"] = (500011, "Angel Cartel"), ["mordu"] = (500018, "Mordu's Legion"),
        ["amarr"] = (500003, "Amarr Empire"), ["ammatar"] = (500007, "Ammatar Mandate"), ["khanid"] = (500008, "Khanid Kingdom"),
        ["caldari"] = (500001, "Caldari State"), ["gallente"] = (500004, "Gallente Federation"), ["minmatar"] = (500002, "Minmatar Republic"),
    };

    /// <summary>"Kinetic > Thermal"-style damage dealt by an NPC faction name, or null.</summary>
    internal static string? DamageDealtBy(string enemy)
    {
        var key = enemy.Trim().ToLowerInvariant();
        var hit = NpcDamageNames.FirstOrDefault(n => key.Contains(n.Key) || n.Key.Contains(key));
        return hit.Key is null ? null : NpcDamage[hit.Value.Id].Deals;
    }

    [McpServerTool(Name = "eve_mission_info"), Description("Mission intel from CCP's static data by mission name (partial names work): kill or courier, enemy faction per variant, what damage the enemy deals (tank) and is weak to (shoot), site description/threat, ship restrictions, courier cargo and volume, rewards and time bonus, and the briefing. Damage profiles are the common community reference for each NPC faction.")]
    public static Task<string> MissionInfo(
        SdeService sdeService,
        SearchService search,
        [Description("Mission name, e.g. 'The Blockade', 'Gone Berserk', 'Recon'")] string name,
        [Description("Optional: the enemy shown in your mission offer (e.g. 'Guristas', 'Blood Raiders', 'Angel Cartel') for tank/damage advice")] string? enemy = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var text = name.Trim();
            var matches = sde.Missions.Where(m => m.Value.Name.Equals(text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                matches = sde.Missions.Where(m => m.Value.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                throw new ArgumentException($"No mission named like '{name}'.", nameof(name));

            var names = matches.Select(m => m.Value.Name).Distinct().ToList();
            if (names.Count > 1 && names.Count <= 25 && !matches.Any(m => m.Value.Name.Equals(text, StringComparison.OrdinalIgnoreCase)))
                return new { matches = names.Order().ToList(), note = "Several missions match; ask again with the full name." };

            long? FactionOf(SdeMission m, out bool inferred)
            {
                inferred = false;
                var f = m.FactionId ?? (m.DungeonId is { } d ? sde.Dungeons.GetValueOrDefault(d)?.FactionId : null);
                if (f is null && m.MentionedFactions is [var only])
                {
                    inferred = true;
                    return only;
                }
                return f;
            }
            var factionIds = matches.Select(m => FactionOf(m.Value, out _)).OfType<long>()
                .Concat(matches.SelectMany(m => m.Value.MentionedFactions ?? [])).Distinct().ToList();
            var factionNames = await search.TryGetNamesAsync(factionIds, ct);

            string? ShipRule(SdeDungeon? d)
            {
                if (d is null || d.AllowedShipLists.Count == 0) return null;
                var groups = d.AllowedShipLists.SelectMany(l => sde.TypeLists.GetValueOrDefault(l)?.Groups ?? [])
                    .Select(g => sde.Groups.GetValueOrDefault(g)?.Name).OfType<string>().Distinct().ToList();
                var types = d.AllowedShipLists.SelectMany(l => sde.TypeLists.GetValueOrDefault(l)?.Types ?? [])
                    .Select(t => sde.Types.GetValueOrDefault(t)?.Name).OfType<string>().Distinct().Take(15).ToList();
                var all = groups.Concat(types).ToList();
                return all.Count == 0 ? "restricted (see in game)" : string.Join(", ", all);
            }

            var variants = matches.Select(m =>
            {
                var mission = m.Value;
                var dungeon = mission.DungeonId is { } did ? sde.Dungeons.GetValueOrDefault(did) : null;
                var faction = FactionOf(mission, out var inferred);
                var dmg = faction is { } f && NpcDamage.TryGetValue(f, out var x) ? x : ((string, string)?)null;
                var cargo = mission.CourierTypeId is { } ctid ? sde.Types.GetValueOrDefault(ctid) : null;
                return new
                {
                    kind = mission.Kind,
                    enemy = faction is { } fid ? factionNames.GetValueOrDefault(fid, fid.ToString()) + (inferred ? " (from mission text)" : "") : null,
                    possible_enemies = faction is null && mission.MentionedFactions is { Count: > 1 } many
                        ? many.Select(x => factionNames.GetValueOrDefault(x, x.ToString())).ToList() : null,
                    enemy_deals = dmg?.Item1,
                    enemy_weak_to = dmg?.Item2,
                    site = dungeon?.Name,
                    site_info = dungeon?.Description,
                    ships_allowed = ShipRule(dungeon),
                    cargo = cargo is null ? null : new
                    {
                        item = cargo.Name,
                        quantity = mission.CourierQuantity,
                        volume_m3 = cargo.Volume is { } v ? Math.Round(v * (mission.CourierQuantity ?? 1), 1) : (double?)null
                    },
                    reward = mission.RewardTypeId is { } rt ? $"{sde.Types.GetValueOrDefault(rt)?.Name ?? rt.ToString()} x{mission.RewardQuantity}" : null,
                    time_bonus = mission.BonusTypeId is { } bt
                        ? $"{sde.Types.GetValueOrDefault(bt)?.Name ?? bt.ToString()} x{mission.BonusQuantity:N0} within {mission.BonusSeconds / 60} min" : null
                };
            }).ToList();

            // Identical variants (same enemy, site, cargo, rewards) collapse into one row with a count
            var grouped = variants.GroupBy(v => JsonSerializer.Serialize(v))
                .Select(g => new { count = g.Count(), variant = g.First() })
                .OrderByDescending(g => g.count).Take(15).ToList();
            object? fight = null;
            if (!string.IsNullOrWhiteSpace(enemy))
            {
                var key = enemy.Trim().ToLowerInvariant();
                var hit = NpcDamageNames.FirstOrDefault(n => key.Contains(n.Key) || n.Key.Contains(key));
                fight = hit.Key is null
                    ? $"No damage profile for '{enemy}'. Known: Guristas, Serpentis, Blood Raiders, Sansha, Angel Cartel, Mordu's Legion, Amarr, Caldari, Gallente, Minmatar, Ammatar, Khanid."
                    : new { enemy = hit.Value.Name, they_deal = NpcDamage[hit.Value.Id].Deals, tank = NpcDamage[hit.Value.Id].Deals, shoot_with = NpcDamage[hit.Value.Id].Weak };
            }
            return new
            {
                mission = matches[0].Value.Name,
                fight,
                variants = variants.Count,
                briefing = matches.Select(m => m.Value.Briefing).FirstOrDefault(b => b is not null),
                by_variant = grouped,
                site_data = variants.All(v => v.site is null) ? "CCP's static data has no site details for this mission; enemy comes from the mission text where possible." : null,
                note = "Variants are the same mission for different enemy factions/levels; your agent's faction and level decide which you get."
            };
        });

    // ---- killmails ----

    [McpServerTool(Name = "eve_me_killmails"), Description("Review the character's recent kills and losses: when and where, ship lost/killed, attackers, final blow, estimated ISK, and zKillboard links. Good for learning from losses.")]
    public static Task<string> Killmails(
        CharacterDataService me,
        GameplayService gameplay,
        SdeService sdeService,
        [Description("How many recent killmails (default 10, max 30)")] int limit = 10,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var who = me.ResolveCharacter(character);
            var refs = await me.GetAsync<List<KillmailRef>>(who, "killmails/recent", ct) ?? [];
            var prices = await me.GetReferencePricesAsync(ct);
            var mails = new List<Models.Killmail>();
            foreach (var r in refs.Take(Math.Clamp(limit, 1, 30)))
                if (await gameplay.GetKillmailAsync(r.KillmailId, r.KillmailHash, ct) is { } k)
                    mails.Add(k);
            var people = await me.Search.TryGetNamesAsync(mails.SelectMany(k => new long?[]
            {
                k.Victim?.CharacterId, k.Victim?.CorporationId, k.Attackers?.FirstOrDefault(a => a.FinalBlow)?.CharacterId
            }).OfType<long>(), ct);
            string T(long? id) => id is { } v ? sde.Types.GetValueOrDefault(v)?.Name ?? v.ToString() : "?";

            var rows = mails.Select(k =>
            {
                var lost = k.Victim?.CharacterId == who.CharacterId;
                var final = k.Attackers?.FirstOrDefault(a => a.FinalBlow);
                var mine = k.Attackers?.FirstOrDefault(a => a.CharacterId == who.CharacterId);
                var value = prices.GetValueOrDefault(k.Victim?.ShipTypeId ?? 0)
                            + (k.Victim?.Items ?? []).Sum(i => prices.GetValueOrDefault(i.ItemTypeId) * ((i.QuantityDestroyed ?? 0) + (i.QuantityDropped ?? 0)));
                return new
                {
                    time = k.KillmailTime,
                    result = lost ? "LOSS" : "kill",
                    system = sde.Systems.GetValueOrDefault(k.SolarSystemId)?.Name,
                    security = sde.Systems.TryGetValue(k.SolarSystemId, out var s) ? Math.Round(s.Security, 1, MidpointRounding.AwayFromZero) : (double?)null,
                    victim = lost ? null : people.GetValueOrDefault(k.Victim?.CharacterId ?? 0),
                    victim_ship = T(k.Victim?.ShipTypeId),
                    my_ship = lost ? null : T(mine?.ShipTypeId),
                    attackers = k.Attackers?.Count ?? 0,
                    final_blow = final is null ? null : $"{people.GetValueOrDefault(final.CharacterId ?? 0, "NPC")} ({T(final.ShipTypeId)})",
                    npc_only = k.Attackers?.All(a => a.CharacterId is null) == true ? true : (bool?)null,
                    estimated_isk = Math.Round(value),
                    zkillboard = $"https://zkillboard.com/kill/{k.KillmailId}/"
                };
            }).OrderByDescending(r => r.time).ToList();

            return new
            {
                character = who.Name,
                losses = rows.Count(r => r.result == "LOSS"),
                kills = rows.Count(r => r.result == "kill"),
                isk_lost = Math.Round(rows.Where(r => r.result == "LOSS").Sum(r => r.estimated_isk)),
                isk_killed = Math.Round(rows.Where(r => r.result == "kill").Sum(r => r.estimated_isk)),
                killmails = rows,
                note = refs.Count == 0 ? "ESI returns killmails from about the last 90 days." : null
            };
        });

    // ---- notifications ----

    [McpServerTool(Name = "eve_me_notifications"), Description("Digest of in-game notifications over the last N days: counts by type, unread, important ones first (wars, attacks, kill reports, insurance, structures, locator results), with sender and a trimmed text.")]
    public static Task<string> Notifications(
        CharacterDataService me,
        [Description("Days back (default 7, max 30)")] int days = 7,
        [Description("Max notifications listed (default 15, max 50)")] int limit = 15,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 30));
            var notes = (await me.GetAsync<List<NotificationRow>>(who, "notifications", ct) ?? [])
                .Where(n => n.Timestamp >= since).OrderByDescending(n => n.Timestamp).ToList();
            var senders = await me.Search.TryGetNamesAsync(notes.Select(n => n.SenderId), ct);
            return new
            {
                character = who.Name,
                total = notes.Count,
                unread = notes.Count(n => n.IsRead != true),
                by_type = notes.GroupBy(n => n.Type).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
                notifications = notes.OrderByDescending(n => ImportantNotification(n.Type)).ThenByDescending(n => n.Timestamp)
                    .Take(Math.Clamp(limit, 1, 50))
                    .Select(n => new
                    {
                        time = n.Timestamp,
                        type = n.Type,
                        important = ImportantNotification(n.Type) ? true : (bool?)null,
                        unread = n.IsRead != true ? true : (bool?)null,
                        from = senders.GetValueOrDefault(n.SenderId, n.SenderType),
                        text = n.Text is { Length: > 220 } t ? t[..220] + "…" : n.Text
                    }).ToList()
            };
        });

    // ---- SDE update ----

    [McpServerTool(Name = "eve_sde_update"), Description("Check CCP's static data export (SDE) for a newer build and download it if there is one (~100 MB), then rebuild the local cache. Run after big EVE patches.")]
    public static Task<string> SdeUpdate(
        SdeService sdeService,
        IHttpClientFactory httpFactory,
        [Description("Download even if the build number is unchanged")] bool force = false,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            using var http = httpFactory.CreateClient(nameof(SdeService));
            int? local = null;
            try { local = (await sdeService.GetAsync(ct)).Build; } catch (ArgumentException) { /* none yet */ }

            var latestJson = await http.GetStringAsync("https://developers.eveonline.com/static-data/tranquility/latest.jsonl", ct);
            using var doc = JsonDocument.Parse(latestJson.Split('\n')[0]);
            var latest = doc.RootElement.GetProperty("buildNumber").GetInt32();
            if (!force && local == latest)
                return new { status = "up to date", build = local };

            Directory.CreateDirectory(Path.GetDirectoryName(sdeService.ZipPath)!);
            var tmp = sdeService.ZipPath + ".download";
            await using (var src = await http.GetStreamAsync("https://developers.eveonline.com/static-data/eve-online-static-data-latest-jsonl.zip", ct))
            await using (var dst = File.Create(tmp))
                await src.CopyToAsync(dst, ct);
            File.Move(tmp, sdeService.ZipPath, overwrite: true);
            sdeService.Invalidate();
            var fresh = await sdeService.GetAsync(ct);
            return new { status = "updated", from_build = local, to_build = fresh.Build };
        });

    // ---- models ----

    internal sealed class KillmailRef
    {
        [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
        [JsonPropertyName("killmail_hash")] public string KillmailHash { get; set; } = "";
    }

    internal sealed class NotificationRow
    {
        [JsonPropertyName("notification_id")] public long NotificationId { get; set; }
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("sender_id")] public long SenderId { get; set; }
        [JsonPropertyName("sender_type")] public string SenderType { get; set; } = "";
        [JsonPropertyName("timestamp")] public DateTime Timestamp { get; set; }
        [JsonPropertyName("is_read")] public bool? IsRead { get; set; }
        [JsonPropertyName("text")] public string? Text { get; set; }
    }

    internal sealed class ContractRow
    {
        [JsonPropertyName("contract_id")] public long ContractId { get; set; }
        [JsonPropertyName("status")] public string Status { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("issuer_id")] public long IssuerId { get; set; }
        [JsonPropertyName("assignee_id")] public long AssigneeId { get; set; }
    }
}
