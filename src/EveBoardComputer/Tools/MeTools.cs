using System.Buffers;
using System.ComponentModel;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Read-only tools over a logged-in character's own data (EVE SSO). Each
/// tool summarizes and names things so the model gets decisions-ready facts,
/// not raw ID dumps. `character` is optional when one character is logged in.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class MeTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- overview ----

    [McpServerTool(Name = "eve_me_overview"), Description("Dashboard of the logged-in character: where they are, what they fly, wallet, skill points and what is training (incl. whether Alpha clone limits apply / the queue is paused), clones and implants, online status. Start here.")]
    public static Task<string> Overview(
        CharacterDataService me,
        CharacterService chars,
        SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var problems = new List<string>();

            async Task<T?> Try<T>(string label, Func<Task<T?>> f) where T : class
            {
                try { return await f(); }
                catch (EsiApiException ex) { problems.Add($"{label}: {ex.Message}"); return null; }
            }

            var publicInfo = await Try("public info", () => chars.GetCharacterAsync(who.CharacterId, ct));
            var location = await Try("location", () => me.GetAsync<CharLocation>(who, "location", ct));
            var ship = await Try("ship", () => me.GetAsync<CharShip>(who, "ship", ct));
            var online = await Try("online", () => me.GetAsync<CharOnline>(who, "online", ct));
            var wallet = await Try("wallet", async () => (object?)Format.IskAmount(await me.GetAsync<double>(who, "wallet", ct)));
            var skills = await Try("skills", () => me.GetAsync<CharSkills>(who, "skills", ct));
            var queue = await Try("skill queue", () => me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", ct));
            var clones = await Try("clones", () => me.GetAsync<CharClones>(who, "clones", ct));
            var implants = await Try("implants", () => me.GetAsync<List<long>>(who, "implants", ct));

            var limited = skills?.Skills.Where(s => s.ActiveLevel < s.TrainedLevel).ToList() ?? [];
            var ordered = queue?.OrderBy(q => q.QueuePosition).ToList() ?? [];
            var training = ordered.FirstOrDefault();
            var paused = ordered.Count > 0 && ordered.All(q => q.FinishDate is null);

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

            return new
            {
                character = who.Name,
                character_id = who.CharacterId,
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
                wallet_isk = wallet,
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
                implants = implants?.Select(i => N(i)).ToList(),
                unavailable = problems.Count > 0 ? problems : null
            };
        });

    // ---- skills ----

    [McpServerTool(Name = "eve_me_skills"), Description("The character's skills, queue with finish times, and attributes. Filter both lists by skill or group name. Set onlyQueue to skip trained skills.")]
    public static Task<string> Skills(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        [Description("Optional substring of a skill or group name")] string? filter = null,
        [Description("Only return queue and attributes (default false)")] bool onlyQueue = false,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            filter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
            var skills = onlyQueue ? null : await me.GetAsync<CharSkills>(who, "skills", ct);
            var queue = await me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", ct) ?? [];
            var attributes = await me.GetAsync<CharAttributes>(who, "attributes", ct);
            var meta = await me.GetTypeMetaAsync((skills?.Skills.Select(s => s.SkillId) ?? []).Concat(queue.Select(q => q.SkillId)), ct);
            string Name(long id) => meta.TryGetValue(id, out var t) ? t.Name : id.ToString();
            bool Matches(long id) => filter is null || Name(id).Contains(filter, StringComparison.OrdinalIgnoreCase)
                || meta.GetValueOrDefault(id)?.GroupName?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;

            var list = skills?.Skills
                .Where(s => Matches(s.SkillId))
                .Select(s => new
                {
                    name = Name(s.SkillId),
                    group = meta.TryGetValue(s.SkillId, out var t) ? t.GroupName : null,
                    level = s.TrainedLevel,
                    active_level = s.ActiveLevel != s.TrainedLevel ? s.ActiveLevel : (int?)null,
                    sp = s.Skillpoints
                })
                .OrderBy(s => s.group).ThenBy(s => s.name)
                .ToList();

            var ordered = queue.Where(q => Matches(q.SkillId)).OrderBy(q => q.QueuePosition).ToList();
            var note = filter is null ? null : (list?.Count, ordered.Count) switch
            {
                (0, 0) => $"No trained or queued skills match \"{filter}\".",
                (0, _) => $"No trained skills match \"{filter}\".",
                (null, 0) => $"No queued skills match \"{filter}\".",
                _ => null
            };
            return new
            {
                character = who.Name,
                note,
                total_sp = skills?.TotalSp,
                unallocated_sp = skills?.UnallocatedSp,
                attributes,
                queue_paused = queue.Count > 0 && queue.All(q => q.FinishDate is null),
                queue = ordered.Select(q => new
                {
                    skill = $"{Name(q.SkillId)} {Format.Roman(q.FinishedLevel)}",
                    starts = q.StartDate,
                    finishes = q.FinishDate,
                    sp_to_go = q.LevelEndSp is { } end ? end - (q.TrainingStartSp ?? q.LevelStartSp ?? 0) : (long?)null
                }).ToList(),
                skills = list
            };
        });

    // ---- assets ----

    [McpServerTool(Name = "eve_me_assets"), Description("Where the character's stuff is and what it is worth (CCP reference prices). Without locationId: paged locations with item count, ships and estimated value. With locationId: the items there, biggest value first, with container/ship contents rolled up.")]
    public static Task<string> Assets(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        [Description("Optional: station/structure/system ID to list items in")] long? locationId = null,
        [Description("Max items or locations per response (default 60, max 300)")] int limit = 60,
        CancellationToken ct = default,
        [Description("Number of rows to skip")] int offset = 0)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var inventory = await me.GetAssetsAsync(who, ct);
            var assets = inventory.Rows;
            var take = Math.Clamp(limit, 1, 300);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            var byItem = assets.ToDictionary(a => a.ItemId);
            var prices = await me.GetReferencePricesAsync(ct);
            double Value(CharAsset a) => prices.GetValueOrDefault(a.TypeId) * Math.Max(1, a.Quantity);

            // Walk up containers/ships to the station, structure or system holding an item
            long RootOf(CharAsset a)
            {
                var cur = a;
                for (var guard = 0; guard < 10 && byItem.TryGetValue(cur.LocationId, out var parent); guard++)
                    cur = parent;
                return cur.LocationId;
            }

            var meta = await me.GetTypeMetaAsync(assets.Select(a => a.TypeId), ct);
            bool IsShip(CharAsset a) => meta.TryGetValue(a.TypeId, out var t) && t.CategoryId == 6;

            var groups = assets.GroupBy(RootOf).ToList();
            if (locationId is null)
            {
                var listedGroups = groups.OrderByDescending(g => g.Sum(Value)).ThenBy(g => g.Key).Skip(offset).Take(take).ToList();
                var names = await me.LookupNamesAsync(who, listedGroups.Select(g => g.Key), ct);
                return new
                {
                    character = who.Name,
                    inventory_complete = inventory.Complete,
                    pages_read = inventory.PagesRead,
                    total_pages = inventory.TotalPages,
                    total_items = inventory.Complete ? assets.Count : (int?)null,
                    estimated_total_isk = inventory.Complete ? Math.Round(assets.Sum(Value)) : (double?)null,
                    observed_locations = groups.Count,
                    next_offset = (long)offset + listedGroups.Count < groups.Count ? offset + listedGroups.Count : (int?)null,
                    locations = listedGroups
                        .Select(g => new
                        {
                            location_id = g.Key,
                            location = names.DisplayName(g.Key),
                            items = inventory.Complete ? g.Count() : (int?)null,
                            ships = inventory.Complete ? g.Where(IsShip).Sum(a => a.Quantity) : (long?)null,
                            estimated_isk = inventory.Complete ? Math.Round(g.Sum(Value)) : (double?)null
                        })
                        .ToList(),
                    unavailable = names.Unavailable,
                    note = "Values use CCP average prices; blueprint copies and some items have no price."
                };
            }

            var here = groups.FirstOrDefault(g => g.Key == locationId)?.ToList() ?? [];
            var top = here.Where(a => a.LocationId == locationId).ToList();
            var allMeta = await me.GetTypeMetaAsync(here.Select(a => a.TypeId), ct);
            string Name(long id) => allMeta.TryGetValue(id, out var t) ? t.Name : id.ToString();

            // Contents of a container or ship, recursively
            List<CharAsset> Contents(long itemId) => here.Where(a => a.LocationId == itemId)
                .SelectMany(a => new[] { a }.Concat(Contents(a.ItemId))).ToList();

            var rows = top.Select(a =>
                {
                    var inside = a.IsSingleton ? Contents(a.ItemId) : [];
                    return new
                    {
                        item_id = a.ItemId,
                        name = Name(a.TypeId),
                        group = allMeta.TryGetValue(a.TypeId, out var t) ? t.GroupName : null,
                        quantity = a.Quantity,
                        flag = a.LocationFlag == "Hangar" ? null : a.LocationFlag,
                        bpc = a.IsBlueprintCopy == true ? true : (bool?)null,
                        estimated_isk = inventory.Complete ? Math.Round(Value(a) + inside.Sum(Value)) : (double?)null,
                        contains_items = inventory.Complete && inside.Count > 0 ? inside.Count : (int?)null
                    };
                })
                .OrderByDescending(r => r.estimated_isk).ThenBy(r => r.item_id)
                .ToList();
            var locationNames = await me.LookupNamesAsync(who, [locationId.Value], ct);
            return new
            {
                location = locationNames.DisplayName(locationId.Value),
                inventory_complete = inventory.Complete,
                pages_read = inventory.PagesRead,
                total_pages = inventory.TotalPages,
                items = inventory.Complete ? rows.Count : (int?)null,
                returned = Math.Min(take, Math.Max(0, rows.Count - offset)),
                next_offset = (long)offset + take < rows.Count ? offset + take : (int?)null,
                estimated_isk = inventory.Complete ? Math.Round(here.Sum(Value)) : (double?)null,
                list = rows.Skip(offset).Take(take).ToList(),
                unavailable = locationNames.Unavailable
            };
        });

    // ---- ships & fits ----

    [McpServerTool(Name = "eve_me_ships"), Description("Ship inventory, where it is, its estimated value, and its current fit as EFT text (importable in game and in Pyfa). Marks the ship currently flown.")]
    public static Task<string> Ships(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description("Number of rows to skip")] int offset = 0,
        [Description("Max stacks (default 60, max 300)")] int limit = 60)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var inventory = await me.GetAssetsAsync(who, ct);
            var assets = inventory.Rows;
            var take = Math.Clamp(limit, 1, 300);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            CharShip? active = null;
            try { active = await me.GetAsync<CharShip>(who, "ship", ct); } catch (EsiApiException) { /* scope missing */ }

            var meta = await me.GetTypeMetaAsync(assets.Select(a => a.TypeId), ct);
            var ships = inventory.Ships(id => meta.GetValueOrDefault(id)?.CategoryId == 6)
                .OrderByDescending(s => s.ItemId == active?.ShipItemId).ThenBy(s => s.ItemId).ToArray();
            var listed = ships.Skip(offset).Take(take).ToArray();
            var fitItems = assets.Where(a => Eft.IsFitFlag(a.LocationFlag)).ToLookup(a => a.LocationId);
            var prices = await me.GetReferencePricesAsync(ct);
            var locations = await me.LookupNamesAsync(who, listed.Select(s => s.LocationId), ct);

            return new
            {
                character = who.Name,
                inventory_complete = inventory.Complete,
                pages_read = inventory.PagesRead,
                total_pages = inventory.TotalPages,
                next_offset = (long)offset + listed.Length < ships.Length ? offset + listed.Length : (int?)null,
                ships = listed.Select(s =>
                {
                    var items = fitItems[s.ItemId].ToList();
                    var typeName = meta.TryGetValue(s.TypeId, out var t) ? t.Name : s.TypeId.ToString();
                    var isActive = active?.ShipItemId == s.ItemId;
                    return new
                    {
                        item_id = s.ItemId,
                        type = typeName,
                        group = t?.GroupName,
                        quantity = s.Quantity,
                        packaged = !s.IsSingleton ? true : (bool?)null,
                        name = isActive ? active!.ShipName : null,
                        active = isActive ? true : (bool?)null,
                        location = locations.DisplayName(s.LocationId),
                        estimated_isk = inventory.Complete || !s.IsSingleton ? Math.Round(prices.GetValueOrDefault(s.TypeId) * s.Quantity
                            + items.Sum(i => prices.GetValueOrDefault(i.TypeId) * i.Quantity)) : (double?)null,
                        eft = !inventory.Complete || items.Count == 0 ? null : Eft.Format(typeName, isActive ? active!.ShipName : typeName,
                            items.Select(i => new Eft.FitItem(i.TypeId, i.LocationFlag, i.Quantity)), meta)
                    };
                }).ToList(),
                unavailable = locations.Unavailable
            };
        });

    [McpServerTool(Name = "eve_me_fittings"), Description("The character's saved fittings (from the in-game Fitting window) as EFT text, importable in game and in Pyfa.")]
    public static Task<string> Fittings(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        [Description("Optional: only fittings whose name or ship contains this text")] string? filter = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var fits = await me.GetAsync<List<CharFitting>>(who, "fittings", ct) ?? [];
            var meta = await me.GetTypeMetaAsync(fits.Select(f => f.ShipTypeId).Concat(fits.SelectMany(f => f.Items.Select(i => i.TypeId))), ct);
            return fits
                .Select(f =>
                {
                    var ship = meta.TryGetValue(f.ShipTypeId, out var t) ? t.Name : f.ShipTypeId.ToString();
                    return new
                    {
                        fitting_id = f.FittingId,
                        name = f.Name,
                        ship,
                        description = string.IsNullOrWhiteSpace(f.Description) ? null : f.Description,
                        eft = Eft.Format(ship, f.Name, f.Items.Select(i => new Eft.FitItem(i.TypeId, i.Flag, i.Quantity)), meta)
                    };
                })
                .Where(f => filter is null || f.name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                           || f.ship.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        });

    // ---- money ----

    [McpServerTool(Name = "eve_me_wallet"), Description("Wallet balance plus where ISK came from and went over the last N days (grouped by type: bounties, mission rewards, market, taxes, industry, ...), with ISK/day, and the most recent transactions.")]
    public static Task<string> Wallet(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        [Description("Days to analyze (default 30, max 90)")] int days = 30,
        [Description("Recent journal entries to include (default 15, max 100)")] int recent = 15,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var balance = await me.GetAsync<double>(who, "wallet", ct);
            var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 90));
            var journal = (await me.GetAllPagesAsync<WalletJournalEntry>(who, "wallet/journal", 10, ct))
                .Where(j => j.Date >= since).OrderByDescending(j => j.Date).ToList();
            var span = journal.Count > 0 ? Math.Max(1, (DateTime.UtcNow - journal.Min(j => j.Date)).TotalDays) : 1;

            var byType = journal.GroupBy(j => j.RefType)
                .Select(g => new
                {
                    ref_type = g.Key,
                    entries = g.Count(),
                    income = Math.Round(g.Where(j => j.Amount > 0).Sum(j => j.Amount ?? 0)),
                    spent = Math.Round(g.Where(j => j.Amount < 0).Sum(j => j.Amount ?? 0))
                })
                .OrderByDescending(g => g.income - g.spent)
                .ToList();

            return new
            {
                character = who.Name,
                balance_isk = Format.IskAmount(balance),
                days_analyzed = Math.Round(span, 1),
                income = Math.Round(journal.Where(j => j.Amount > 0).Sum(j => j.Amount ?? 0)),
                spent = Math.Round(journal.Where(j => j.Amount < 0).Sum(j => j.Amount ?? 0)),
                net_isk_per_day = Math.Round(journal.Sum(j => j.Amount ?? 0) / span),
                by_type = byType,
                recent = journal.Take(Math.Clamp(recent, 0, 100)).Select(j => new
                {
                    date = j.Date,
                    type = j.RefType,
                    amount = Format.IskAmount(j.Amount),
                    description = j.Description,
                    reason = string.IsNullOrWhiteSpace(j.Reason) ? null : j.Reason
                }).ToList(),
                note = "ESI keeps about 30 days of journal history."
            };
        });

    [McpServerTool(Name = "eve_me_orders"), Description("Review open market orders at their stations, including units ahead, observed resting-order fill pace and a Reprice, Wait, Hold or Unchecked verdict. Excludes owned orders from rival prices.")]
    public static Task<string> Orders(
        CharacterDataService me, TradingOrderService trading,
        [Description(CharacterParam)] string? character = null,
        [Description("Show only this order ID")] long? orderId = null,
        [Description("Gross immediate resale price per unit in ISK for the specified buy order")] decimal? buyExitPrice = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (buyExitPrice is not null && (buyExitPrice <= 0 || orderId is null))
                throw new ArgumentException("A positive buyExitPrice requires an orderId.");
            var who = me.ResolveCharacter(character);
            var review = await trading.ReviewAsync([who], ct, focusOrderId: orderId);
            if (review.UnavailablePilots.Count > 0)
                throw new ToolUserException($"Open orders are unavailable for {who.Name}.");
            var rows = review.Orders.Where(o => orderId is null || o.OrderId == orderId).ToArray();
            var now = DateTimeOffset.UtcNow;
            return new
            {
                character = who.Name,
                open_orders = review.Orders.Count,
                sell_value = Format.IskAmount(review.Orders.Where(o => !o.Buy).Sum(o => o.RemainingValue)),
                buy_escrow = Format.IskAmount(review.BuyEscrow),
                orders = rows.Select(row =>
                {
                    var o = row.At(now);
                    var suggestion = o.Suggest(now, buyExitPrice);
                    return new
                    {
                        order_id = o.OrderId,
                        type_id = o.TypeId,
                        item = o.Item,
                        side = o.Buy ? "buy" : "sell",
                        location_id = o.LocationId,
                        station = o.Station,
                        status = o.Status == TradingOrderStatus.OnlyOrder ? "only_order" : o.Status.ToString().ToLowerInvariant(),
                        coverage = o.Coverage.ToString().ToLowerInvariant(),
                        ownership_complete = o.OwnershipComplete,
                        book_at = o.BookAt,
                        price = Format.IskAmount(o.Price),
                        rival_price = Format.IskAmount(o.RivalPrice),
                        public_station_price = Format.IskAmount(o.PublicPrice),
                        units_ahead = o.UnitsAhead,
                        filled_units_7d = o.RecentFills?.Units,
                        fills_through = o.RecentFills?.Through,
                        fill_units_per_day_7d = o.RecentFills is { } pace ? Math.Round(pace.UnitsPerDay, 2) : (decimal?)null,
                        remaining = o.Remaining,
                        expires = o.ExpiresAt,
                        suggested = Format.IskAmount(suggestion.Price),
                        verdict = suggestion.Verdict.ToString().ToLowerInvariant(),
                        estimated_relist_fee = Format.IskAmount(suggestion.RelistFee),
                        estimated_remaining_profit_at_current_price = Format.IskAmount(suggestion.ProfitAtCurrentPrice),
                        estimated_remaining_profit_after_relist = Format.IskAmount(suggestion.ProfitAfterRelist),
                        missing_lot_units = o.BasisGap?.Units
                    };
                }).ToArray()
            };
        });

    // ---- industry & activities ----

    [McpServerTool(Name = "eve_me_industry"), Description("Industry and mining at a glance: active/finished industry jobs, ore mined per type over the last 30 days (mining ledger), and planetary colonies.")]
    public static Task<string> Industry(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var problems = new List<string>();
            async Task<T?> Try<T>(string label, Func<Task<T?>> f) where T : class
            {
                try { return await f(); }
                catch (EsiApiException ex) { problems.Add($"{label}: {ex.Message}"); return null; }
            }

            var jobs = await Try("industry jobs", () => me.GetAsync<List<IndustryJob>>(who, "industry/jobs?include_completed=false", ct)) ?? [];
            var mining = await Try("mining ledger", async () => (List<MiningEntry>?)await me.GetAllPagesAsync<MiningEntry>(who, "mining", 5, ct)) ?? [];
            var planets = await Try("planets", async () =>
            {
                var p = await me.GetAsync<JsonElement>(who, "planets", ct);
                return p.ValueKind == JsonValueKind.Undefined ? null : (object)p;
            });
            var names = await me.LookupNamesAsync(who,
                jobs.SelectMany(j => new[] { j.BlueprintTypeId, j.ProductTypeId ?? 0 }).Concat(mining.Select(m => m.TypeId)).Where(i => i > 0), ct);
            problems.AddRange(names.Unavailable ?? []);

            return new
            {
                character = who.Name,
                jobs = jobs.Select(j => new
                {
                    activity = j.ActivityId switch { 1 => "manufacturing", 3 => "TE research", 4 => "ME research", 5 => "copying", 8 => "invention", 9 or 11 => "reaction", _ => $"activity {j.ActivityId}" },
                    blueprint = names.DisplayName(j.BlueprintTypeId),
                    product = j.ProductTypeId is > 0 and var p ? names.DisplayName(p) : null,
                    runs = j.Runs,
                    status = j.Status,
                    ends = j.EndDate,
                    ready = j.EndDate <= DateTime.UtcNow ? true : (bool?)null
                }).ToList(),
                mined_last_30_days = mining.GroupBy(m => m.TypeId)
                    .Select(g => new { ore = names.DisplayName(g.Key), units = g.Sum(m => m.Quantity) })
                    .OrderByDescending(m => m.units).ToList(),
                planets,
                unavailable = problems.Count > 0 ? problems : null
            };
        });

    [McpServerTool(Name = "eve_me_activities"), Description("Goals and progress ESI exposes: freelance jobs (corp/player-posted jobs the character takes part in), mercenary tactical operations, military campaign objectives, research agents, loyalty points per corporation, and standings. (Agent missions and daily goals are not available in ESI.)")]
    public static Task<string> Activities(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var result = new Dictionary<string, object?>();
            const int cap = 40;
            List<Standing>? standings = null;
            List<LpBalance>? loyalty = null;

            foreach (var (key, suffix) in new[]
                     {
                         ("freelance_jobs", "freelance-jobs"),
                         ("mercenary_tactical_operations", "mercenary-tactical-operations"),
                         ("military_campaign_objectives", "military-campaigns/objectives"),
                         ("research_agents", "agents_research"),
                         ("loyalty_points", "loyalty/points"),
                         ("standings", "standings")
                     })
            {
                try
                {
                    var data = (await me.GetPageAsync<JsonElement>(who, suffix, ct)).Data;
                    if (key == "standings" && data.ValueKind == JsonValueKind.Array)
                        standings = data.Deserialize<List<Standing>>();
                    else if (key == "loyalty_points" && data.ValueKind == JsonValueKind.Array)
                        loyalty = data.Deserialize<List<LpBalance>>();
                    else
                        result[key] = Trim(data, cap);

                }
                catch (EsiApiException ex)
                {
                    result[key] = $"unavailable: {ex.Message}";
                }
            }

            var topStandings = standings?.OrderBy(s => s.FromType).ThenByDescending(s => s.Value).Take(cap).ToList() ?? [];
            var topLoyalty = loyalty?.OrderByDescending(l => l.LoyaltyPoints).Take(cap).ToList() ?? [];
            var names = await me.LookupNamesAsync(who, topStandings.Select(s => s.FromId).Concat(topLoyalty.Select(l => l.CorporationId)), ct);

            if (standings is not null)
            {
                var rows = topStandings.Select(s => new
                {
                    from = names.DisplayName(s.FromId),
                    type = s.FromType,
                    standing = Math.Round(s.Value, 2)
                }).ToList();
                result["standings"] = standings.Count > cap ? (object)new { count = standings.Count, first = rows } : rows;
            }
            if (loyalty is not null)
            {
                var rows = topLoyalty.Select(l => new
                {
                    corporation = names.DisplayName(l.CorporationId),
                    corporation_id = l.CorporationId,
                    lp = l.LoyaltyPoints
                }).ToList();
                result["loyalty_points"] = loyalty.Count > cap ? (object)new { count = loyalty.Count, first = rows } : rows;
            }
            if (names.Unavailable is { } unavailable)
                result["unavailable"] = unavailable;
            result["character"] = who.Name;
            return result;
        });

    // ---- search & raw ----

    [McpServerTool(Name = "eve_search"), Description("Fuzzy search EVE names (partial matches, unlike eve_resolve_names_to_ids): items, ships, systems, stations, structures the character can see, corporations, alliances, characters, agents. Needs a logged-in character.")]
    public static Task<string> Search(
        CharacterDataService me,
        [Description("Text to search for (at least 3 characters)")] string text,
        [Description("Comma-separated categories: inventory_type, solar_system, station, structure, region, constellation, corporation, alliance, character, agent, faction (default: inventory_type,solar_system,station)")] string categories = "inventory_type,solar_system,station",
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (string.IsNullOrWhiteSpace(text) || text.Trim().Length < 3)
                throw new ArgumentException("text must have at least 3 characters.", nameof(text));
            var cats = categories.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var allowed = new HashSet<string> { "agent", "alliance", "character", "constellation", "corporation", "faction", "inventory_type", "region", "solar_system", "station", "structure" };
            if (cats.Length == 0 || cats.Any(c => !allowed.Contains(c)))
                throw new ArgumentException($"categories must be from: {string.Join(", ", allowed)}.", nameof(categories));

            var who = me.ResolveCharacter(character);
            var found = await me.SearchAsync(who, text, cats, ct);
            var names = await me.LookupNamesAsync(who, found.Values.SelectMany(v => v.Take(25)), ct);
            var results = found.ToDictionary(kv => kv.Key, kv => (object)kv.Value.Take(25)
                .Select(id => new { id, name = names.Name(id) })
                .OrderBy(x => x.name?.Length ?? int.MaxValue).ToList());
            if (names.Unavailable is { } unavailable)
                results["unavailable"] = unavailable;
            return results;
        });

    [McpServerTool(Name = "eve_me_esi"), Description("GET a permitted pilot or corporation ESI route. Returns paged JSON and ESI page coverage.")]
    public static Task<string> RawEsi(
        CharacterDataService me,
        [Description("ESI suffix, e.g. calendar or corp:projects. Use ?page=N for upstream pages.")] string route,
        [Description(CharacterParam)] string? character = null,
        [Description("JSON Pointer to a field or row, e.g. /0/title. Omit for the root.")] string? detail = null,
        [Description("Maximum rows or fields (default 15, max 100).")] int limit = 15,
        [Description("next_cursor from the same pilot, route and detail.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            int size = ToolOutput.Limit(limit, defaultLimit: 15);
            var r = route.Trim().TrimStart('/');
            // No traversal in any spelling (".." or %2e%2e), no other hosts, no fragments
            var body = r.StartsWith("corp:", StringComparison.OrdinalIgnoreCase) ? r[5..] : r;
            if (body.Trim('/').Length == 0 || body.Contains("..") || body.IndexOfAny([':', '%', '\\', '#', '@']) >= 0)
                throw new ArgumentException("route must be a plain ESI route suffix like 'contracts' or 'corp:projects'.", nameof(route));
            var who = me.ResolveCharacter(character);
            string path;
            if (r.StartsWith("corp:", StringComparison.OrdinalIgnoreCase))
                path = $"/corporations/{await me.GetCorporationIdAsync(who, ct)}/{r[5..].TrimStart('/')}";
            else
                path = $"/characters/{who.CharacterId}/{r}";

            var position = new ToolOutput.Cursor(new
            {
                tool = "eve_me_esi", path, who.CharacterId, who.GrantId, detail = detail ?? ""
            }, cursor);
            var page = await me.GetRawAsync(who, path, ct);
            if (page.Data.ValueKind == JsonValueKind.Undefined)
                return new { status = "unavailable", path };

            return PageRawEsi(path, page, ToolOutput.Detail(page.Data, detail), size, position, ct);
        }, cancellationToken: ct);

    private static ToolOutput.PagePayload PageRawEsi(string path, EsiPage<JsonElement> page, JsonElement data,
        int limit, ToolOutput.Cursor cursor, CancellationToken ct)
    {
        var rows = data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().ToArray() : null;
        var fields = data.ValueKind == JsonValueKind.Object ? data.EnumerateObject().ToArray() : null;
        int total = rows?.Length ?? fields?.Length ?? 1;
        int offset = cursor.Offset;

        object Envelope(int returned, string? next, object? slice = null, string? fragment = null) => new
        {
            path,
            total_pages = page.TotalPages,
            observed_at = page.ObservedAt,
            untrusted = true,
            offset,
            returned,
            total,
            next_cursor = next,
            data = slice,
            fragment,
            fragment_offset = fragment is null ? (int?)null : cursor.FragmentOffset
        };

        object Slice(int count)
        {
            if (offset == 0 && count == total)
                return data;
            if (rows is not null)
                return new ArraySegment<JsonElement>(rows, offset, count);

            // Write the selected fields in ESI order, including explicitly null values.
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            foreach (var field in fields.AsSpan(offset, count))
                field.WriteTo(writer);
            writer.WriteEndObject();
            writer.Flush();
            return JsonElement.Parse(buffer.WrittenSpan);
        }

        var result = ToolOutput.Page(total, limit, cursor, (count, next) => Envelope(count, next, Slice(count)), ct);
        if (result is not null)
            return result;
        if (total == 0)
            throw new ToolUserException(ToolOutput.OversizedMessage);

        // Continue a single oversized value as JSON text until the next complete entry can be read.
        string value = ToolOutput.Serialize(Slice(1));
        return ToolOutput.TextPage(value, cursor.FragmentOffset, (fragment, end) => end < value.Length
            ? Envelope(0, cursor.Encode(offset, end), fragment: fragment)
            : Envelope(1, offset + 1 < total ? cursor.Encode(offset + 1) : null, fragment: fragment), ct);
    }

    // ---- helpers ----


    private static object? Trim(JsonElement el, int maxItems)
        => el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > maxItems
            ? new { count = el.GetArrayLength(), first = el.EnumerateArray().Take(maxItems).ToList() }
            : el.ValueKind == JsonValueKind.Undefined ? null : el;
}
