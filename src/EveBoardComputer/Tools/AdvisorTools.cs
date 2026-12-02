using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Higher-level advisor tools: a daily briefing, attribute remap planning,
/// ship masteries, mission intel from the SDE, killmail review,
/// notification digest, and SDE updates.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class AdvisorTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- daily briefing ----

    [JsonConverter(typeof(JsonStringEnumConverter<BriefingView>))]
    public enum BriefingView
    {
        [JsonStringEnumMemberName("daily")] Daily,
        [JsonStringEnumMemberName("overview")] Overview
    }

    [McpServerTool(Name = "eve_briefing"), Description("Review daily alerts or pilot status, clones, implants and training.")]
    public static Task<string> Briefing(
        CharacterDataService me,
        GameplayService gameplay,
        SdeService sdeService,
        TradingOrderService trading,
        CharacterService chars,
        [Description(CharacterParam)] string? character = null,
        [Description("Daily alerts or pilot overview.")] BriefingView view = BriefingView.Daily,
        [Description("wallet_sources or notifications for daily, implants for overview.")] string? detail = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (detail is not null && (view, detail) is not
                ((BriefingView.Daily, "wallet_sources" or "notifications") or (BriefingView.Overview, "implants")))
                throw new ArgumentException("detail is unavailable for this view.", nameof(detail));

            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_briefing", who.CharacterId, who.GrantId, view, detail }, limit, cursor, ct);
            var now = DateTime.UtcNow;
            var problems = new List<string>();
            Task<T?> Read<T>(string label, Func<Task<T?>> fetch) => ReadBriefingAsync(label, fetch, problems, ct);
            if (detail == "implants")
            {
                var implants = await Read("implants", () => me.GetAsync<List<long>>(who, "implants", ct));
                var names = await me.LookupNamesAsync(who, implants ?? [], ct);
                return page.Rows((implants ?? []).Select(names.DisplayName).ToArray(),
                    new { character = who.Name, character_id = who.CharacterId, available = implants is not null,
                        name_lookup_warnings = names.Unavailable?.Count }, totalKnown: implants is not null);
            }

            var since = now.AddHours(-24);
            if (detail == "wallet_sources")
            {
                var activity = await ReadJournalAsync(me, who, since, problems, ct);
                return page.Rows(activity.Sources ?? [],
                    new { character_id = who.CharacterId, character = who.Name, since_utc = since,
                        available = activity.Sources is not null, last_24h_covered = activity.Covered },
                    totalKnown: activity.Covered);
            }
            if (detail == "notifications")
            {
                var types = await ReadNotificationsAsync(me, who, since, problems, ct);
                return page.Rows(types ?? [],
                    new { character_id = who.CharacterId, character = who.Name, since_utc = since,
                        available = types is not null }, totalKnown: types is not null);
            }

            var location = await Read("location", () => me.GetAsync<CharLocation>(who, "location", ct));
            var ship = await Read("ship", () => me.GetAsync<CharShip>(who, "ship", ct));
            var wallet = await Read("wallet", () => me.GetAsync<double?>(who, "wallet", ct));
            var skills = await Read("skills", () => me.GetAsync<CharSkills>(who, "skills", ct));
            var queue = (await Read("skill queue", () => me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", ct)))
                ?.OrderBy(q => q.QueuePosition).ToList();

            if (view == BriefingView.Overview)
                return await OverviewAsync(me, chars, sdeService, who,
                    new(location, ship, wallet, skills, queue), problems, page, now, ct);

            var attention = new List<BriefingAttention>();
            SdeLite? sde = null;
            try { sde = await sdeService.GetAsync(ct); } catch (ArgumentException) { /* optional */ }
            string Name(long id) => sde?.Types.GetValueOrDefault(id)?.Name ?? id.ToString();

            var (day, sources, dayCovered) = await ReadJournalAsync(me, who, since, problems, ct);
            var status = await Read("server", () => gameplay.GetStatusAsync(ct));
            var jobs = await Read("industry", () => me.GetAsync<List<IndustryJob>>(who, "industry/jobs", ct)) ?? [];
            var review = await trading.ReviewAsync([who], ct, includePricing: false);
            if (review.UnavailablePilots.Count > 0)
                problems.Add(EsiReadScopes.Missing(who, $"/characters/{who.CharacterId}/orders") is { } missing
                    ? $"orders: {missing}" : "orders");
            var contracts = await Read("contracts", () => me.GetAsync<List<ContractRow>>(who, "contracts", ct)) ?? [];
            var notifications = await ReadNotificationsAsync(me, who, since, problems, ct);
            var important = notifications?.Where(n => n.important).ToArray() ?? [];

            // Skill training
            var training = queue?.FirstOrDefault(q => q.FinishDate > now);
            var queueEnd = queue?.Where(q => q.FinishDate is not null).Select(q => q.FinishDate).DefaultIfEmpty(null).Max();
            var paused = queue is { Count: > 0 } && queue.All(q => q.FinishDate is null);
            var alpha = skills?.Skills.Any(s => s.ActiveLevel < s.TrainedLevel) == true;
            if (queue is { Count: 0 }) attention.Add(new("training_idle", "Skill queue is empty."));
            else if (paused) attention.Add(new("training_paused", alpha ? "Training paused. Alpha skill limits apply." : "Training paused."));
            else if (queueEnd < now.AddHours(24)) attention.Add(new("training_ending", $"Skill queue ends {queueEnd:yyyy-MM-dd HH:mm} UTC."));
            if (skills?.UnallocatedSp > 0) attention.Add(new("unallocated_sp", $"{Format.Number(skills.UnallocatedSp ?? 0)} unallocated SP."));

            // Industry
            var ready = jobs.Count(j => j.ReadyAt(now));
            if (ready > 0) attention.Add(new("industry_ready", $"{ready} industry jobs ready."));

            var market = BriefingMarket.From(review, new DateTimeOffset(now));
            if (market?.ConfirmedExceptions > 0)
                attention.Add(new("orders_beaten", $"{market.ConfirmedExceptions} orders undercut or outbid."));

            var waiting = contracts.Where(c => c.Status is "outstanding" or "in_progress").ToList();
            var assignedToMe = waiting.Count(c => c.AssigneeId == who.CharacterId && c.IssuerId != who.CharacterId);
            if (assignedToMe > 0) attention.Add(new("contracts_waiting", $"{assignedToMe} assigned contracts waiting."));

            if (important.Length > 0) attention.Add(new("notifications", $"{important.Sum(n => n.count)} important notifications."));

            return page.Record(new
            {
                character = who.Name,
                character_id = who.CharacterId,
                as_of = now,
                server = status is null ? null : new { players = status.Players, vip = status.Vip == true ? true : (bool?)null },
                clone = alpha ? "Alpha" : null,
                location = location is null ? null : new
                {
                    system = sde?.Systems.GetValueOrDefault(location.SolarSystemId)?.Name ?? location.SolarSystemId.ToString(),
                    docked = location.StationId is not null || location.StructureId is not null
                },
                ship = ship is null ? null : $"{Name(ship.ShipTypeId)} \"{ship.ShipName}\"",
                attention,
                wallet = wallet is null && day is null ? null : new
                {
                    balance = Format.IskAmount(wallet),
                    last_24h_net = day is null ? (double?)null : Math.Round(day.Sum(j => j.Amount ?? 0)),
                    last_24h_covered = dayCovered,
                    sources_observed = sources?.Length,
                    last_24h_by_source = sources?.Take(6)
                },
                training = queue is null && skills is null ? null : new
                {
                    now = training is null ? null : $"{Name(training.SkillId)} {Format.Roman(training.FinishedLevel)}",
                    finishes = training?.FinishDate,
                    queue_length = queue?.Count,
                    queue_ends = queueEnd,
                    paused = paused ? true : (bool?)null,
                    unallocated_sp = skills?.UnallocatedSp,
                    total_sp = skills?.TotalSp
                },
                industry = jobs.Count == 0 ? null : new
                {
                    active = jobs.Count(j => j.Status == "active"),
                    ready,
                    next_done = jobs.Where(j => j.Status == "active" && j.EndDate > now).Select(j => (DateTime?)j.EndDate).DefaultIfEmpty(null).Min()
                },
                market = market is null ? null : new
                {
                    open_orders = market.Open,
                    eligible_orders = market.Eligible,
                    checked_orders = market.Checked,
                    confirmed_undercut_or_outbid = market.ConfirmedExceptions
                },
                contracts = waiting.Count == 0 ? null : new { open = waiting.Count, assigned_to_you = assignedToMe },
                important_notifications = important.Length == 0 ? null : important.Select(n => n.type).Take(5),
                notification_types_24h = notifications?.Length,
                notifications_24h = notifications?.Take(8).ToDictionary(g => g.type, g => g.count),
                unavailable = problems.Count > 0 ? problems : null
            }, untrusted: true, id: who.CharacterId);
        }, cancellationToken: ct);

    private sealed record WalletSource(string source, double isk);

    private static async Task<(WalletJournalEntry[]? Day, WalletSource[]? Sources, bool Covered)> ReadJournalAsync(
        CharacterDataService me, StoredCharacter who, DateTime since, List<string> problems, CancellationToken ct)
    {
        var journal = await CharacterDataService.TryReadAsync(() => me.GetBoundedPagesAsync<WalletJournalEntry>(who, "wallet/journal", 2, ct), ct);
        if (journal.Items is null)
        {
            problems.Add(EsiReadScopes.Missing(who, $"/characters/{who.CharacterId}/wallet/journal") is { } missing
                ? $"journal: {missing}" : "journal");
            return (null, null, false);
        }
        var day = journal.Items.Where(j => j.Date >= since).ToArray();
        var sources = day.GroupBy(j => j.RefType).Select(g => new WalletSource(g.Key, Math.Round(g.Sum(j => j.Amount ?? 0))))
            .OrderByDescending(x => Math.Abs(x.isk)).ThenBy(x => x.source, StringComparer.Ordinal).ToArray();
        return (day, sources, journal.Complete || journal.Items.Any(j => j.Date < since));
    }

    private sealed record NotificationType(string type, int count, bool important);

    private static async Task<NotificationType[]?> ReadNotificationsAsync(CharacterDataService me, StoredCharacter who,
        DateTime since, List<string> problems, CancellationToken ct)
    {
        var notes = await ReadBriefingAsync("notifications", () => me.GetAsync<List<NotificationRow>>(who, "notifications", ct), problems, ct);
        return notes?.Where(n => n.Timestamp >= since).GroupBy(n => n.Type)
            .Select(g => new NotificationType(g.Key, g.Count(), ImportantNotification(g.Key)))
            .OrderByDescending(x => x.count).ThenBy(x => x.type, StringComparer.Ordinal).ToArray();
    }

    private sealed record BriefingState(CharLocation? Location, CharShip? Ship, double? Wallet,
        CharSkills? Skills, List<SkillQueueEntry>? Queue);

    private static async Task<T?> ReadBriefingAsync<T>(string label, Func<Task<T?>> fetch, List<string> problems, CancellationToken ct)
    {
        try
        {
            var value = await fetch();
            if (value is null) problems.Add(label);
            return value;
        }
        catch (Exception ex) when (CharacterDataService.IsReadFailure(ex, ct))
        {
            problems.Add($"{label}: {ex.Message}");
            return default;
        }
    }

    private static async Task<object?> OverviewAsync(CharacterDataService me, CharacterService chars,
        SdeService sdeService, StoredCharacter who, BriefingState state, List<string> problems,
        ReferencePage page, DateTime now, CancellationToken ct)
    {
        var (location, ship, wallet, skills, queue) = state;
        Task<T?> Read<T>(string label, Func<Task<T?>> fetch) => ReadBriefingAsync(label, fetch, problems, ct);
        var implants = await Read("implants", () => me.GetAsync<List<long>>(who, "implants", ct));
        var publicInfo = await Read("public info", () => chars.GetCharacterAsync(who.CharacterId, ct));
        var online = await Read("online", () => me.GetAsync<CharOnline>(who, "online", ct));
        var clones = await Read("clones", () => me.GetAsync<CharClones>(who, "clones", ct));

        var limited = skills?.Skills.Where(s => s.ActiveLevel < s.TrainedLevel).ToList() ?? [];
        var ordered = queue?.Where(q => !q.CompletedAt(now)).ToList() ?? [];
        var paused = ordered.Count > 0 && ordered.All(q => q.FinishDate is null);
        var training = paused ? ordered[0] : ordered.FirstOrDefault(q => q.FinishDate > now);

        var ids = new List<long>();
        if (publicInfo is not null) { ids.Add(publicInfo.CorporationId); if (publicInfo.AllianceId is { } a) ids.Add(a); }
        if (location is not null) { ids.Add(location.SolarSystemId); ids.AddRange(new[] { location.StationId, location.StructureId }.OfType<long>()); }
        if (ship is not null) ids.Add(ship.ShipTypeId);
        if (training is not null) ids.Add(training.SkillId);
        if (implants is not null) ids.AddRange(implants);
        if (clones?.HomeLocation is { } home) ids.Add(home.LocationId);
        var names = await me.LookupNamesAsync(who, ids, ct);
        problems.AddRange(names.Unavailable ?? []);
        string? N(long? id) => id is { } v ? names.DisplayName(v) : null;

        SdeLite? sde = null;
        var checkAlphaQueue = limited.Count > 0 && ordered.Count > 0;
        if (location is not null || checkAlphaQueue)
        {
            try { sde = await sdeService.GetAsync(ct); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException || SdeService.IsInvalidArchive(ex))
            {
                problems.Add($"Static data for system security or Alpha queue limits is unavailable ({ex.Message})");
            }
        }
        var system = location is null ? null : sde?.Systems.GetValueOrDefault(location.SolarSystemId);
        int? beyondAlpha = checkAlphaQueue && sde is not null
            ? ordered.Count(q => q.FinishedLevel > sde.AlphaCaps.GetValueOrDefault(q.SkillId))
            : null;

        var implantNames = implants?.Select(i => N(i)).ToArray();
        return page.Record(new
        {
            character = who.Name,
            character_id = who.CharacterId,
            as_of = now,
            corporation = N(publicInfo?.CorporationId),
            alliance = N(publicInfo?.AllianceId),
            security_status = publicInfo?.SecurityStatus is { } sec ? Math.Round(sec, 2) : (double?)null,
            online = online?.Online,
            last_login = online?.LastLogin,
            location = location is null ? null : new
            {
                system = N(location.SolarSystemId),
                security = system is null ? (double?)null : Math.Round(system.Security, 1, MidpointRounding.AwayFromZero),
                docked_at = N(location.StationId ?? location.StructureId)
            },
            ship = ship is null ? null : new { type = N(ship.ShipTypeId), name = ship.ShipName },
            wallet_isk = Format.IskAmount(wallet),
            skills = skills is null ? null : new
            {
                total_sp = skills.TotalSp,
                unallocated_sp = skills.UnallocatedSp,
                skills_known = skills.Skills.Count,
                // Alpha clones cap some skills below what was trained as Omega
                alpha_limited_skills = limited.Count,
                clone_state_hint = limited.Count > 0 ? "Alpha (some trained skills are capped)" : null
            },
            skill_queue = queue is null ? null : new
            {
                length = ordered.Count,
                paused,
                entries_beyond_alpha_cap = beyondAlpha,
                paused_hint = !paused ? null
                    : limited.Count > 0 && skills!.TotalSp + (skills.UnallocatedSp ?? 0) >= 5_000_000
                        ? $"Alpha clone with {Format.Number(skills.TotalSp + (skills.UnallocatedSp ?? 0))} SP: Alpha training stops at 5,000,000 total SP, so nothing trains until Omega (skill injectors still work)."
                    : beyondAlpha > 0 ? $"{beyondAlpha} of {ordered.Count} queued levels are Omega-only, so an Alpha clone cannot train them. Remove them (or go Omega) to resume training."
                    : "Queue is not training: it was probably paused in game.",
                training_now = training is null || paused ? null : $"{N(training.SkillId)} {Format.Roman(training.FinishedLevel)}",
                next_in_queue = training is not null && paused ? $"{N(training.SkillId)} {Format.Roman(training.FinishedLevel)}" : null,
                training_now_finishes = training?.FinishDate,
                queue_ends = ordered.LastOrDefault()?.FinishDate
            },
            clones = clones is null ? null : new
            {
                home = N(clones.HomeLocation?.LocationId),
                jump_clones = clones.JumpClones.Count,
                last_clone_jump = clones.LastCloneJump
            },
            implants_count = implantNames?.Length,
            implants = implantNames?.Take(10),
            unavailable = problems.Count > 0 ? problems : null
        }, untrusted: true, id: who.CharacterId);
    }

    private static bool ImportantNotification(string type)
        => type.Contains("War", StringComparison.Ordinal) || type.Contains("Attack", StringComparison.Ordinal)
           || type.Contains("Kill", StringComparison.Ordinal) || type.Contains("Insurance", StringComparison.Ordinal)
           || type.Contains("Structure", StringComparison.Ordinal) || type.Contains("Sov", StringComparison.Ordinal)
           || type.Contains("CorpApp", StringComparison.Ordinal) || type.Contains("Locator", StringComparison.Ordinal);

    internal sealed record BriefingMarket(int Open, int Eligible, int Checked, int ConfirmedExceptions)
    {
        internal static BriefingMarket? From(TradingReview review, DateTimeOffset now)
        {
            if (review.UnavailablePilots.Count > 0) return null;
            var rows = review.Orders.Where(o => o.ExpiresAt > now).Select(o => o.At(now)).ToArray();
            var checkedOrders = rows.Where(o => o is { OwnershipComplete: true, Coverage: TradingBookCoverage.Complete }
                && o.Status != TradingOrderStatus.Unknown).ToArray();
            return new(rows.Length, rows.Count(o => o.Comparable), checkedOrders.Length, checkedOrders.Count(o => o.Beaten));
        }
    }

    private sealed record BriefingAttention(string kind, string text);

    // ---- remap ----

    [McpServerTool(Name = "eve_remap_plan"), Description("Compare legal attribute remaps for the current queue or given training targets.")]
    public static Task<string> RemapPlan(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Optional: comma-separated targets (like eve_skill_plan). Default: the current skill queue.")] string? targets = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var planner = new SkillPlanner(sde);
            var who = me.ResolveCharacter(character);
            var rawAttrs = await me.GetAsync<CharAttributes>(who, "attributes", ct);
            if (rawAttrs?.TrainingValues() is not { } current || Enumerable.Range(164, 5).Any(id => current.Get(id) <= 0))
                throw new ToolUserException($"ESI training attributes for {who.Name} are missing or incomplete.");
            var implants = await me.GetAsync<List<long>>(who, "implants", ct) ?? [];

            // (skill, SP) pairs to train
            var work = new List<(long Skill, long Sp)>();
            string source;
            if (string.IsNullOrWhiteSpace(targets))
            {
                var fetched = await me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", ct) ?? [];
                var trainingNow = DateTime.UtcNow;
                var queue = fetched.Where(q => !q.CompletedAt(trainingNow)).ToList();
                foreach (var q in queue)
                    if (q.RemainingSpAt(trainingNow) is { } remaining)
                        work.Add((q.SkillId, remaining));
                source = $"current skill queue ({queue.Count} entries)";
            }
            else
            {
                var requested = targets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (requested.Length == 0)
                    throw new ToolUserException("No training targets found.");
                var needed = new Dictionary<long, int>();
                var unresolved = new List<string>();
                foreach (var raw in requested)
                {
                    if (SkillTarget.Resolve(sde, raw) is not { } target)
                    {
                        unresolved.Add(raw);
                        continue;
                    }
                    foreach (var (s, l) in planner.RequiredSkills(target.Id, target.Level))
                        needed[s] = Math.Max(l, needed.GetValueOrDefault(s));
                }
                if (unresolved.Count > 0)
                    throw new ToolUserException($"Unresolved training targets: {string.Join(", ", unresolved)}.");
                var levels = await SkillService.LoadLevelsAsync(me, who, ct);
                work = planner.Plan(needed, levels, current).Select(s => (s.SkillId, s.Sp)).ToList();
                source = $"plan for: {targets}";
            }

            // Attribute IDs 164..168 ↔ index 0..4 (charisma, intelligence, memory, perception, willpower)
            var bonus = new int[5];
            foreach (var imp in implants)
                if (sde.ImplantBonuses.TryGetValue(imp, out var b))
                    for (var i = 0; i < 5; i++) bonus[i] += b[i];
            var implantBonuses = new TrainingAttributes(bonus[0], bonus[1], bonus[2], bonus[3], bonus[4]);

            double Minutes(TrainingAttributes effective) => work.Sum(w => sde.Skills.TryGetValue(w.Skill, out var info)
                ? w.Sp / SkillPlanner.SpPerMinute(effective, info, alpha: false) : 0);

            var now = Minutes(current);
            TrainingAttributes? best = null;
            var bestTime = now;
            const int min = TrainingAttributes.MinBase, max = TrainingAttributes.MaxBase;
            if (now > 0)
            {
                for (var c = min; c <= max; c++)
                for (var i = min; i <= max; i++)
                for (var m = min; m <= max; m++)
                for (var p = min; p <= max; p++)
                {
                    var w = TrainingAttributes.BaseTotal - c - i - m - p;
                    if (w is < min or > max) continue;
                    var allocation = new TrainingAttributes(c, i, m, p, w);
                    var time = Minutes(allocation.WithBonuses(implantBonuses));
                    if (time < bestTime)
                    {
                        bestTime = time;
                        best = allocation;
                    }
                }
            }

            var ids = Enumerable.Range(164, 5);
            Dictionary<string, int> Show(TrainingAttributes attributes) => ids.ToDictionary(TrainingAttributes.Name, attributes.Get);
            var savings = now - bestTime;
            var savingsPercent = now > 0 ? savings / now * 100 : 0;
            var regularAvailable = rawAttrs.RemapAvailable is null || rawAttrs.RemapAvailable <= DateTime.UtcNow;
            var page = new ReferencePage(new { tool = "eve_remap_plan", pilotId = who.CharacterId, targets, detail }, limit, cursor, ct);
            return ToolProjection.Decision(new
            {
                character = who.Name,
                plan = source,
                sp = work.Sum(w => w.Sp),
                recommendation = best is null ? "keep_current" : "remap",
                current_attributes = Show(current),
                current_time = Format.Duration(now),
                best_remap = best is null ? null : Show(best),
                best_time = Format.Duration(bestTime),
                saves = Format.Duration(savings),
                saves_pct = savingsPercent < 0.05 ? savingsPercent : Math.Round(savingsPercent, 1),
                implant_bonus = bonus.Any(x => x != 0) ? ids.Where(id => implantBonuses.Get(id) != 0)
                    .ToDictionary(TrainingAttributes.Name, implantBonuses.Get) : null,
                remaps = new
                {
                    bonus_remaps = rawAttrs.BonusRemaps ?? 0,
                    regular_remap = regularAvailable ? "available now" : $"available {rawAttrs.RemapAvailable:yyyy-MM-dd}"
                },
                note = "Omega estimates use current ESI attributes or base remap attributes plus known implants."
            }, page, detail);
        }, cancellationToken: ct);

    // ---- masteries ----

    [McpServerTool(Name = "eve_ship_mastery"), Description("Check trained and active ship mastery, training time and next steps.")]
    public static Task<string> ShipMastery(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Ship name, e.g. 'Gnosis', 'Confessor', 'Retriever'")] string ship,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var planner = new SkillPlanner(sde);
            var hit = sde.ResolveType(ship, fuzzy: true, kind: "ship");
            if (!sde.Masteries.TryGetValue(hit.Id, out var masteryLevels))
                throw new ArgumentException($"{hit.Name} has no mastery data.");
            var who = me.ResolveCharacter(character);
            var (levels, attrs) = await SkillService.LoadSkillsAsync(me, who, ct);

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
                    mastery = Format.Roman(level + 1),
                    trained = missingTrained == 0,
                    usable_now = missingActive == 0,
                    to_train = steps.Count == 0 ? null : Format.Duration(steps.Sum(s => s.OmegaMinutes)),
                    certificates = masteryLevels[level].Select(c => sde.Certificates.GetValueOrDefault(c)?.Name).OfType<string>().ToList(),
                    next_steps = steps.Count == 0 || level > reached ? null
                        : steps.Select(s => $"{s.Skill} {Format.Roman(s.Level)} ({Format.Duration(s.OmegaMinutes)})").ToList()
                });
            }
            var page = new ReferencePage(new { tool = "eve_ship_mastery", pilotId = who.CharacterId, hit.Id, detail }, limit, cursor, ct);
            return ToolProjection.Decision(new
            {
                character = who.Name,
                ship = hit.Name,
                mastery_reached = reached == 0 ? "none" : Format.Roman(reached),
                levels = rows,
                note = "'trained' counts trained levels (what Omega gives you); 'usable_now' uses active levels (Alpha caps apply)."
            }, page, detail, "levels", 5,
                projectRow: (row, path) => ToolProjection.Summary(row, ["/certificates", "/next_steps"], rowPath: path));
        }, cancellationToken: ct);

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

    internal static string? ShipRule(SdeLite sde, SdeDungeon? d)
    {
        if (d is null || d.AllowedShipLists.Count == 0) return null;
        var groups = d.AllowedShipLists.SelectMany(l => sde.TypeLists.GetValueOrDefault(l)?.Groups ?? [])
            .Select(g => sde.Groups.GetValueOrDefault(g)?.Name).OfType<string>().Distinct().ToList();
        var types = d.AllowedShipLists.SelectMany(l => sde.TypeLists.GetValueOrDefault(l)?.Types ?? [])
            .Select(t => sde.Types.GetValueOrDefault(t)?.Name).OfType<string>().Distinct().ToList();
        var all = groups.Concat(types).ToList();
        return all.Count == 0 ? "restricted (see in game)" : string.Join(", ", all);
    }

    internal static IEnumerable<(string Name, string Deals, string Weak)> MissionEnemies(string[] words)
        => NpcDamageNames.Where(n => words.Any(w => w.StartsWith(n.Key, StringComparison.OrdinalIgnoreCase)))
            .Select(n => (n.Value.Name, NpcDamage[n.Value.Id].Deals, NpcDamage[n.Value.Id].Weak));

    [McpServerTool(Name = "eve_mission_info"), Description("Find CCP mission variants, rewards, ship restrictions, cargo and faction damage.")]
    public static Task<string> MissionInfo(
        SdeService sdeService,
        SearchService search,
        [Description("Mission name, e.g. 'The Blockade', 'Gone Berserk', 'Recon'")] string name,
        [Description("Optional: the enemy shown in your mission offer (e.g. 'Guristas', 'Blood Raiders', 'Angel Cartel') for tank/damage advice")] string? enemy = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var text = name.Trim();
            var matches = sde.Missions.Where(m => m.Value.Name.Equals(text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                matches = sde.Missions.Where(m => m.Value.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                throw new ArgumentException($"No mission named like '{name}'.", nameof(name));

            var page = new ReferencePage(new { tool = "eve_mission_info", name, enemy, detail }, limit, cursor, ct);
            var names = matches.Select(m => m.Value.Name).Distinct().ToList();
            if (names.Count > 1 && !matches.Any(m => m.Value.Name.Equals(text, StringComparison.OrdinalIgnoreCase)))
                return ToolProjection.Decision(new { matches = names.Order(StringComparer.Ordinal), note = "Select the full mission name." },
                    page, detail, "matches");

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
                    ships_allowed = ShipRule(sde, dungeon),
                    cargo = cargo is null ? null : new
                    {
                        item = cargo.Name,
                        quantity = mission.CourierQuantity,
                        volume_m3 = cargo.Volume is { } v ? Math.Round(v * (mission.CourierQuantity ?? 1), 1) : (double?)null
                    },
                    reward = mission.RewardTypeId is { } rt ? $"{sde.TypeName(rt)} x{mission.RewardQuantity}" : null,
                    time_bonus = mission.BonusTypeId is { } bt
                        ? $"{sde.TypeName(bt)} x{(mission.BonusQuantity is { } bq ? Format.Number(bq) : "")} within {mission.BonusSeconds / 60} min" : null
                };
            }).ToList();

            // Identical variants (same enemy, site, cargo, rewards) collapse into one row with a count
            var grouped = variants.GroupBy(v => JsonSerializer.Serialize(v))
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new { count = g.Count(), variant = g.First() }).ToList();
            object? fight = null;
            if (!string.IsNullOrWhiteSpace(enemy))
            {
                var key = enemy.Trim().ToLowerInvariant();
                var hit = NpcDamageNames.FirstOrDefault(n => key.Contains(n.Key) || n.Key.Contains(key));
                fight = hit.Key is null
                    ? $"No damage profile for '{enemy}'. Known: Guristas, Serpentis, Blood Raiders, Sansha, Angel Cartel, Mordu's Legion, Amarr, Caldari, Gallente, Minmatar, Ammatar, Khanid."
                    : new { enemy = hit.Value.Name, they_deal = NpcDamage[hit.Value.Id].Deals, tank = NpcDamage[hit.Value.Id].Deals, shoot_with = NpcDamage[hit.Value.Id].Weak };
            }
            return ToolProjection.Decision(new
            {
                mission = matches[0].Value.Name,
                fight,
                variants = variants.Count,
                briefing = matches.Select(m => m.Value.Briefing).FirstOrDefault(b => b is not null),
                by_variant = grouped,
                site_data = variants.All(v => v.site is null) ? "CCP's static data has no site details for this mission; enemy comes from the mission text where possible." : null,
                note = "Variants are the same mission for different enemy factions/levels; your agent's faction and level decide which you get."
            }, page, detail, "by_variant", 5,
                projectRow: (row, path) => ToolProjection.Summary(row, ["/variant/possible_enemies"], rowPath: path));
        }, cancellationToken: ct);

    // ---- killmails ----

    [McpServerTool(Name = "eve_me_killmails"), Description("Summarize recent pilot kills and losses, final blows and estimated value.")]
    public static Task<string> Killmails(
        CharacterDataService me,
        GameplayService gameplay,
        SdeService sdeService,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_me_killmails", pilotId = who.CharacterId }, limit, cursor, ct);
            var refs = await me.GetAsync<List<KillmailRef>>(who, "killmails/recent", ct);
            if (refs is null) return new { character = who.Name, status = "unavailable" };
            var sample = refs.Take(30).ToArray();
            var prices = await me.GetReferencePricesAsync(ct);
            var mails = new List<Models.Killmail>();
            foreach (var r in sample)
                if (await gameplay.GetKillmailAsync(r.KillmailId, r.KillmailHash, ct) is { } k)
                    mails.Add(k);
            var people = await me.Search.TryGetNamesAsync(mails.SelectMany(k => new long?[]
            {
                k.Victim?.CharacterId, k.Victim?.CorporationId, k.Attackers?.FirstOrDefault(a => a.FinalBlow)?.CharacterId
            }).OfType<long>(), ct);
            string T(long? id) => id is { } v ? sde.TypeName(v) : "?";

            var rows = mails.Select(k =>
            {
                var lost = k.Victim?.CharacterId == who.CharacterId;
                var final = k.Attackers?.FirstOrDefault(a => a.FinalBlow);
                var mine = k.Attackers?.FirstOrDefault(a => a.CharacterId == who.CharacterId);
                var value = prices.GetValueOrDefault(k.Victim?.ShipTypeId ?? 0)
                            + CargoValue(k.Victim?.Items, prices);
                return new
                {
                    killmail_id = k.KillmailId,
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
            }).OrderByDescending(r => r.time).ThenByDescending(r => r.killmail_id).ToArray();

            var summary = new
            {
                character = who.Name,
                references_observed = refs.Count,
                references_checked = sample.Length,
                details_unavailable = sample.Length - rows.Length,
                losses = rows.Count(r => r.result == "LOSS"),
                kills = rows.Count(r => r.result == "kill"),
                isk_lost = Math.Round(rows.Where(r => r.result == "LOSS").Sum(r => r.estimated_isk)),
                isk_killed = Math.Round(rows.Where(r => r.result == "kill").Sum(r => r.estimated_isk)),
                note = refs.Count == 0 ? "ESI returns killmails from about the last 90 days." : null
            };
            return page.Rows(rows, summary, field: "killmails");
        }, cancellationToken: ct);

    private static double CargoValue(List<KillmailItem>? items, IReadOnlyDictionary<long, double> prices)
        => items?.Sum(item => prices.GetValueOrDefault(item.ItemTypeId)
            * ((item.QuantityDestroyed ?? 0) + (item.QuantityDropped ?? 0)) + CargoValue(item.Items, prices)) ?? 0;

    // ---- notifications ----

    [McpServerTool(Name = "eve_me_notifications"), Description("Count and page recent notifications, with important entries first.")]
    public static Task<string> Notifications(
        CharacterDataService me,
        [Description("Days back (default 7, max 30)")] int days = 7,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 30));
            var page = new ReferencePage(new { tool = "eve_me_notifications", pilotId = who.CharacterId, days, detail }, limit, cursor, ct);
            var feed = await me.GetAsync<List<NotificationRow>>(who, "notifications", ct);
            if (feed is null) return new { character = who.Name, status = "unavailable" };
            var notes = feed.Where(n => n.Timestamp >= since).ToList();
            var senders = await me.Search.TryGetNamesAsync(notes.Select(n => n.SenderId), ct);
            return ToolProjection.Decision(new
            {
                character = who.Name,
                notification_count = notes.Count,
                unread = notes.Count(n => n.IsRead != true),
                by_type = notes.GroupBy(n => n.Type).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
                notifications = notes.OrderByDescending(n => ImportantNotification(n.Type)).ThenByDescending(n => n.Timestamp)
                    .ThenByDescending(n => n.NotificationId)
                    .Select(n => new
                    {
                        notification_id = n.NotificationId,
                        time = n.Timestamp,
                        type = n.Type,
                        important = ImportantNotification(n.Type) ? true : (bool?)null,
                        unread = n.IsRead != true ? true : (bool?)null,
                        from = senders.GetValueOrDefault(n.SenderId, n.SenderType),
                        text = n.Text is null ? null : ToolOutput.Excerpt(n.Text, 220),
                        full_text = n.Text is { Length: > 220 } ? n.Text : null
                    }).ToList()
            }, page, detail, "notifications", untrusted: true, preview: ["/by_type"], detailOnly: ["/by_type"],
                projectRow: (row, path) => ToolProjection.Summary(row, detailOnly: ["/full_text"], rowPath: path));
        }, cancellationToken: ct);

    [JsonConverter(typeof(JsonStringEnumConverter<StaticDataView>))]
    public enum StaticDataView
    {
        [JsonStringEnumMemberName("status")] Status,
        [JsonStringEnumMemberName("changes")] Changes
    }

    [McpServerTool(Name = "eve_static_data_status"), ToolSafety(ToolSafety.ReadOnly),
     Description("Check installed data readiness or read official changes for a build.")]
    public static Task<string> StaticDataStatus(
        SdeService sde, Setup.DataSetup setup, IHttpClientFactory httpFactory,
        [Description("status | changes")] StaticDataView view = StaticDataView.Status,
        [Description("Changes only. Defaults to the installed build.")] int? build = null,
        [Description("Changes only. Use /types_changed or /dogma_changed.")] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (view == StaticDataView.Status)
            {
                if (build is not null || detail is not null || limit is not null || cursor is not null)
                    throw new ArgumentException("build, detail, limit and cursor require view=changes.");
                return new { sde_build = sde.ReadInstalledBuild(), wormholes_installed = setup.StaticsInstalled };
            }
            if (view != StaticDataView.Changes)
                throw new ArgumentException("Use status or changes.", nameof(view));
            if (build is <= 0)
                throw new ArgumentException("build must be positive.", nameof(build));
            var page = new ReferencePage(new { tool = "eve_static_data_status", view, build, detail }, limit, cursor, ct);
            return await KnowledgeTools.ReadSdeChanges(httpFactory, sde, build, detail, page, ct);
        }, cancellationToken: ct);
}
