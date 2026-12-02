using System.Buffers;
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
/// Read-only tools over a logged-in character's own data (EVE SSO). Each
/// tool summarizes and names things so the model gets decisions-ready facts,
/// not raw ID dumps. `character` is optional when one character is logged in.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class MeTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- skills ----

    [McpServerTool(Name = "eve_me_skills"), Description("Read trained skills, queue and attributes. Filter by skill or group.")]
    public static Task<string> Skills(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        [Description("Optional substring of a skill or group name")] string? filter = null,
        [Description("Only return queue and attributes (default false)")] bool onlyQueue = false,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            filter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
            var page = new ReferencePage(new { tool = "eve_me_skills", pilot = who.CharacterId, grant = who.GrantId, filter, onlyQueue, detail }, limit, cursor, ct);
            EsiReadScopes.Require(who, $"/characters/{who.CharacterId}/skills");
            EsiReadScopes.Require(who, $"/characters/{who.CharacterId}/skillqueue");
            var skills = onlyQueue ? null : await me.GetAsync<CharSkills>(who, "skills", ct);
            var fetchedQueue = await me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", ct) ?? [];
            var now = DateTime.UtcNow;
            var queue = fetchedQueue.Where(q => !q.CompletedAt(now)).ToList();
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
                .OrderBy(s => s.group, StringComparer.Ordinal).ThenBy(s => s.name, StringComparer.Ordinal)
                .ToList();

            var ordered = queue.Where(q => Matches(q.SkillId)).OrderBy(q => q.QueuePosition).ToList();
            var excerpt = filter is null ? null : ToolOutput.Excerpt(filter, 120);
            var note = filter is null ? null : (list?.Count, ordered.Count) switch
            {
                (0, 0) => $"No trained or queued skills match \"{excerpt}\".",
                (0, _) => $"No trained skills match \"{excerpt}\".",
                (null, 0) => $"No queued skills match \"{excerpt}\".",
                _ => null
            };
            return ToolProjection.Decision(new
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
                    sp_to_go = q.RemainingSpAt(now)
                }).ToList(),
                skills = list
            }, page, detail, "queue", preview: ["/skills"]);
        }, cancellationToken: ct);

    // ---- assets ----

    [McpServerTool(Name = "eve_me_assets"), Description("List asset locations or items at one location, with estimated values and inventory coverage.")]
    public static Task<string> Assets(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        [Description("Optional: station/structure/system ID to list items in")] long? locationId = null,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var inventory = await me.GetAssetsAsync(who, ct);
            var assets = inventory.Rows;
            var page = new ReferencePage(new { tool = "eve_me_assets", pilot = who.CharacterId, grant = who.GrantId, locationId }, limit, cursor, ct);
            var byItem = assets.ToDictionary(a => a.ItemId);
            var prices = await me.GetReferencePricesAsync(ct);
            double Value(CharAsset a) => a.IsBlueprintCopy == true ? 0 : prices.GetValueOrDefault(a.TypeId) * Math.Max(1, a.Quantity);
            const string priceNote = "CCP reference-price subtotals exclude blueprint copies and unpriced items.";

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
                var listedGroups = groups.OrderByDescending(g => g.Sum(Value)).ThenBy(g => g.Key).ToArray();
                var names = await me.LookupNamesAsync(who, listedGroups.Select(g => g.Key), ct);
                var locations = listedGroups.Select(g => new
                {
                    location_id = g.Key,
                    location = names.DisplayName(g.Key),
                    items = inventory.Complete ? g.Count() : (int?)null,
                    ships = inventory.Complete ? g.Where(IsShip).Sum(a => a.Quantity) : (long?)null,
                    estimated_isk = inventory.Complete ? Math.Round(g.Sum(Value)) : (double?)null
                }).ToArray();
                return page.Rows(locations, new
                {
                    character = who.Name,
                    pilot_id = who.CharacterId,
                    inventory_complete = inventory.Complete,
                    pages_read = inventory.PagesRead,
                    total_pages = inventory.TotalPages,
                    total_items = inventory.Complete ? assets.Count : (int?)null,
                    estimated_total_isk = inventory.Complete ? Math.Round(assets.Sum(Value)) : (double?)null,
                    observed_locations = groups.Count,
                    name_lookup_warnings = names.Unavailable?.Count,
                    note = priceNote
                }, untrusted: true, totalKnown: inventory.Complete, field: "locations");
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
            return page.Rows(rows, new
            {
                pilot_id = who.CharacterId,
                location_id = locationId,
                location = ToolOutput.Excerpt(locationNames.DisplayName(locationId.Value), 160),
                inventory_complete = inventory.Complete,
                pages_read = inventory.PagesRead,
                total_pages = inventory.TotalPages,
                items = inventory.Complete ? rows.Count : (int?)null,
                observed_items = rows.Count,
                estimated_isk = inventory.Complete ? Math.Round(here.Sum(Value)) : (double?)null,
                name_lookup_warnings = locationNames.Unavailable?.Count,
                note = priceNote
            }, untrusted: true, totalKnown: inventory.Complete, field: "list");
        }, cancellationToken: ct);

    // ---- ships & fits ----

    [JsonConverter(typeof(JsonStringEnumConverter<ShipsView>))]
    public enum ShipsView
    {
        [JsonStringEnumMemberName("inventory")] Inventory,
        [JsonStringEnumMemberName("eligibility")] Eligibility
    }

    [McpServerTool(Name = "eve_me_ships"), Description("Review owned ships, fitted value and EFT, or hull and module eligibility.")]
    public static Task<string> Ships(
        CharacterDataService me, SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        [Description("Ship inventory or skill eligibility.")] ShipsView view = ShipsView.Inventory,
        [Description("Filter to this ship item ID. Required for detail.")] long? itemId = null,
        [Description("eft for inventory, blockers for eligibility.")] string? detail = null,
        [Description("Rows per page (max 100). EFT pages by bytes.")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!Enum.IsDefined(view))
                throw new ArgumentException("Use inventory or eligibility.", nameof(view));
            if (itemId is <= 0 || detail is not null && itemId is null)
                throw new ArgumentException("Give a positive itemId for detail.", nameof(itemId));
            if (detail is not null && (view, detail) is not ((ShipsView.Inventory, "eft") or (ShipsView.Eligibility, "blockers")))
                throw new ArgumentException("detail is unavailable for this view.", nameof(detail));

            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_me_ships", who.CharacterId, who.GrantId, view, itemId, detail }, limit, cursor, ct);
            var inventory = await me.GetAssetsAsync(who, ct);
            var active = await CharacterDataService.TryReadAsync(() => me.GetAsync<CharShip>(who, "ship", ct), ct);

            var candidates = inventory.Rows.Where(a => itemId is null || a.ItemId == itemId).ToArray();
            var fitItems = inventory.Rows.Where(a => Eft.IsFitFlag(a.LocationFlag)).ToLookup(a => a.LocationId);
            var meta = await me.GetTypeMetaAsync(candidates.Select(a => a.TypeId).Concat(
                detail == "eft" ? fitItems[itemId!.Value].Select(a => a.TypeId) : []), ct);
            var ships = candidates.Where(a => meta.GetValueOrDefault(a.TypeId)?.CategoryId == 6)
                .OrderByDescending(s => s.ItemId == active?.ShipItemId).ThenBy(s => s.ItemId).ToArray();
            var shipTypesComplete = candidates.All(a => meta.GetValueOrDefault(a.TypeId)?.CategoryId > 0);
            var complete = inventory.Complete && shipTypesComplete;
            var coverage = new
            {
                character_id = who.CharacterId, character = who.Name, item_id = itemId,
                inventory_complete = inventory.Complete, pages_read = inventory.PagesRead, total_pages = inventory.TotalPages,
                ship_types_complete = shipTypesComplete,
                active_ship_id = active?.ShipItemId
            };

            if (view == ShipsView.Eligibility)
                return await StrategyTools.ShipEligibilityAsync(sdeService, me, who, ships, fitItems, active,
                    inventory.Complete, complete, coverage, detail, page, ct);

            bool HasEft(CharAsset ship) => inventory.Complete && ship.IsSingleton && fitItems.Contains(ship.ItemId);

            if (detail == "eft")
            {
                var ship = ships.FirstOrDefault();
                if (ship is null || !HasEft(ship))
                    return page.Rows(Array.Empty<string>(), new { coverage, available = false }, totalKnown: false);

                var typeName = meta[ship.TypeId].Name;
                var items = fitItems[ship.ItemId];
                var eft = Eft.Format(typeName, ship.ItemId == active?.ShipItemId ? active.ShipName : typeName,
                    items.Select(i => new Eft.FitItem(i.TypeId, i.LocationFlag, i.Quantity)), meta);
                return page.Text(eft, new { coverage, available = true, type = typeName }, untrusted: true);
            }

            var prices = await me.GetReferencePricesAsync(ct);
            var locations = await me.LookupNamesAsync(who,
                ships.Skip(page.Offset).Take(page.PageSize(10)).Select(s => s.LocationId), ct);
            var rows = ships.Select(s =>
            {
                var t = meta[s.TypeId];
                var items = fitItems[s.ItemId];
                var hullPrice = prices.GetValueOrDefault(s.TypeId);
                var unpriced = items.Select(i => i.TypeId).Append(s.TypeId).Distinct().Count(id => prices.GetValueOrDefault(id) <= 0);
                var hasValue = (inventory.Complete || !s.IsSingleton) && (hullPrice > 0 || items.Any(i => prices.GetValueOrDefault(i.TypeId) > 0));
                var isActive = active?.ShipItemId == s.ItemId;
                return new
                {
                    item_id = s.ItemId,
                    type_id = s.TypeId,
                    type = t.Name,
                    group = t.GroupName,
                    quantity = s.Quantity,
                    packaged = !s.IsSingleton,
                    name = isActive ? active!.ShipName : null,
                    active = isActive,
                    location_id = s.LocationId,
                    location = locations.DisplayName(s.LocationId),
                    estimated_isk = hasValue ? Math.Round(hullPrice * s.Quantity
                        + items.Sum(i => prices.GetValueOrDefault(i.TypeId) * i.Quantity)) : (double?)null,
                    unpriced_types = unpriced > 0 ? unpriced : (int?)null,
                    eft_available = HasEft(s)
                };
            }).ToArray();
            return page.Rows(rows, new { coverage, observed_stacks = ships.Length,
                name_lookup_warnings = locations.Unavailable?.Count }, defaultLimit: 10, untrusted: true, totalKnown: complete);
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_me_fittings"), Description("List the pilot’s saved fittings as EFT text.")]
    public static Task<string> Fittings(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        [Description("Optional: only fittings whose name or ship contains this text")] string? filter = null,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_me_fittings", pilot = who.CharacterId, grant = who.GrantId, filter }, limit, cursor, ct);
            var fits = await me.GetAsync<List<CharFitting>>(who, "fittings", ct);
            if (fits is null)
                return page.Record(new { pilot_id = who.CharacterId, fittings_available = false });
            var meta = await me.GetTypeMetaAsync(fits.Select(f => f.ShipTypeId).Concat(fits.SelectMany(f => f.Items.Select(i => i.TypeId))), ct);
            var rows = fits.OrderBy(f => f.FittingId)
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
                .ToArray();
            return page.Rows(rows, new { pilot_id = who.CharacterId, fittings_available = true },
                defaultLimit: 5, untrusted: true, field: "fittings");
        }, cancellationToken: ct);

    // ---- money ----

    [McpServerTool(Name = "eve_me_wallet"), Description("Read wallet balance, ISK flows by type and recent journal entries.")]
    public static Task<string> Wallet(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        [Description("Days to analyze (default 30, max 90)")] int days = 30,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var window = Math.Clamp(days, 1, 90);
            var page = new ReferencePage(new { tool = "eve_me_wallet", pilot = who.CharacterId, grant = who.GrantId, window, detail }, limit, cursor, ct);
            var balance = await me.GetAsync<double?>(who, "wallet", ct);
            var now = DateTime.UtcNow;
            var (observed, complete) = await me.GetBoundedPagesAsync<WalletJournalEntry>(who, "wallet/journal", 10, ct);
            var journal = (observed ?? []).Where(j => j.Date >= now.AddDays(-window)).OrderByDescending(j => j.Date)
                .ThenByDescending(j => j.Id).ToList();
            var span = journal.Count > 0 ? Math.Max(1, (now - journal[^1].Date).TotalDays) : 1;

            var byType = journal.GroupBy(j => j.RefType)
                .Select(g => new
                {
                    ref_type = g.Key,
                    entries = g.Count(),
                    income = Math.Round(g.Where(j => j.Amount > 0).Sum(j => j.Amount ?? 0)),
                    spent = Math.Round(g.Where(j => j.Amount < 0).Sum(j => j.Amount ?? 0))
                })
                .OrderByDescending(g => g.income - g.spent).ThenBy(g => g.ref_type, StringComparer.Ordinal)
                .ToList();

            return ToolProjection.Decision(new
            {
                character = who.Name,
                balance_isk = Format.IskAmount(balance),
                pilot_id = who.CharacterId,
                journal_available = observed is not null,
                journal_complete = complete,
                journal_page_limit = 10,
                observed_entries = journal.Count,
                days_analyzed = observed is null ? (double?)null : Math.Round(span, 1),
                observed_income = observed is null ? (double?)null : Math.Round(journal.Where(j => j.Amount > 0).Sum(j => j.Amount ?? 0)),
                observed_spent = observed is null ? (double?)null : Math.Round(journal.Where(j => j.Amount < 0).Sum(j => j.Amount ?? 0)),
                observed_net_isk_per_day = observed is null ? (double?)null : Math.Round(journal.Sum(j => j.Amount ?? 0) / span),
                by_type = byType,
                recent = journal.Select(j => new
                {
                    entry_id = j.Id,
                    date = j.Date,
                    type = j.RefType,
                    amount = Format.IskAmount(j.Amount),
                    description = j.Description,
                    reason = string.IsNullOrWhiteSpace(j.Reason) ? null : j.Reason
                }).ToList(),
                note = "ESI keeps about 30 days of journal history."
            }, page, detail, "recent", defaultLimit: 15, untrusted: true, preview: ["/by_type"]);
        }, cancellationToken: ct);

    [JsonConverter(typeof(JsonStringEnumConverter<OrdersView>))]
    public enum OrdersView
    {
        [JsonStringEnumMemberName("open")] Open,
        [JsonStringEnumMemberName("closed")] Closed
    }

    [McpServerTool(Name = "eve_me_orders"), Description("Review open orders and repricing evidence, or closed orders and fill rates.")]
    public static Task<string> Orders(
        CharacterDataService me, TradingOrderService trading,
        [Description(CharacterParam)] string? character = null,
        [Description("Open orders or 90-day closed order outcomes.")] OrdersView view = OrdersView.Open,
        [Description("Open only. Focus on this order ID.")] long? orderId = null,
        [Description("Open buy order only. Immediate resale ISK per unit; requires orderId.")] decimal? buyExitPrice = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!Enum.IsDefined(view))
                throw new ArgumentException("Use open or closed.", nameof(view));
            if (view == OrdersView.Closed && (orderId is not null || buyExitPrice is not null))
                throw new ArgumentException("orderId and buyExitPrice require view=open.");
            if (orderId is <= 0)
                throw new ArgumentException("Give a positive orderId.", nameof(orderId));
            if (buyExitPrice is not null && (buyExitPrice <= 0 || orderId is null))
                throw new ArgumentException("A positive buyExitPrice requires an orderId.");
            var who = me.ResolveCharacter(character);
            EsiReadScopes.Require(who, $"/characters/{who.CharacterId}/orders");
            var page = new ReferencePage(new { tool = "eve_me_orders", who.CharacterId, who.GrantId, view, orderId, buyExitPrice }, limit, cursor, ct);
            if (view == OrdersView.Closed)
                return await MeAnalyticsTools.ClosedOrdersAsync(who, trading, page, ct);

            var review = await trading.ReviewAsync([who], ct, focusOrderId: orderId);
            if (review.UnavailablePilots.Count > 0)
                throw new ToolUserException($"Open orders are unavailable for {who.Name}.");
            var now = DateTimeOffset.UtcNow;
            var rows = review.Orders.Where(o => orderId is null || o.OrderId == orderId).Select(row =>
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
            }).ToArray();
            return page.Rows(rows, new
            {
                character = who.Name,
                character_id = who.CharacterId,
                order_id = orderId,
                as_of = now,
                open_orders = review.Orders.Count,
                sell_value = Format.IskAmount(review.Orders.Where(o => !o.Buy).Sum(o => o.RemainingValue)),
                buy_escrow = Format.IskAmount(review.BuyEscrow)
            }, defaultLimit: 10, untrusted: true);
        }, cancellationToken: ct);

    // ---- industry & activities ----

    [JsonConverter(typeof(JsonStringEnumConverter<IndustryView>))]
    public enum IndustryView
    {
        [JsonStringEnumMemberName("summary")] Summary,
        [JsonStringEnumMemberName("jobs")] Jobs,
        [JsonStringEnumMemberName("mining")] Mining,
        [JsonStringEnumMemberName("planets")] Planets,
        [JsonStringEnumMemberName("blueprints")] Blueprints
    }

    [McpServerTool(Name = "eve_me_industry"), Description("Summarize pilot industry or inspect undelivered jobs, mining, colonies or blueprints.")]
    public static Task<string> Industry(
        CharacterDataService me, SdeService sdeService, MarketService market,
        [Description(CharacterParam)] string? character = null,
        [Description("Summary, jobs, mining, planets or blueprints.")] IndustryView view = IndustryView.Summary,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_me_industry", who.CharacterId, who.GrantId, view }, limit, cursor, ct);
            var route = view switch
            {
                IndustryView.Blueprints => "blueprints",
                IndustryView.Jobs => "industry/jobs",
                IndustryView.Mining => "mining",
                _ => null
            };
            if (route is not null) EsiReadScopes.Require(who, $"/characters/{who.CharacterId}/{route}");
            if (view == IndustryView.Blueprints)
                return await MeAnalyticsTools.BlueprintsAsync(me, sdeService, market, who, page, ct);
            if (view == IndustryView.Planets)
                return await EconomyTools.ColoniesAsync(me, sdeService, who, page, ct);

            var now = DateTime.UtcNow;
            var jobs = view is IndustryView.Summary or IndustryView.Jobs
                ? await CharacterDataService.TryReadAsync(() => me.GetAsync<List<IndustryJob>>(who, "industry/jobs?include_completed=false", ct), ct)
                : null;
            var (mining, miningComplete) = view is IndustryView.Summary or IndustryView.Mining
                ? await CharacterDataService.TryReadAsync(() => me.GetBoundedPagesAsync<MiningEntry>(who, "mining", 5, ct), ct)
                : (null, false);
            var jobsReady = jobs?.Count(j => j.ReadyAt(now));
            var mined = mining?.GroupBy(m => m.TypeId).Select(g => (TypeId: g.Key, Units: g.Sum(m => m.Quantity)))
                .OrderByDescending(m => m.Units).ThenBy(m => m.TypeId).ToArray();

            if (view == IndustryView.Jobs)
            {
                var ordered = (jobs ?? []).OrderBy(j => j.EndDate).ThenBy(j => j.JobId).ToArray();
                var ids = ordered.Skip(page.Offset).Take(page.PageSize(20))
                    .SelectMany(j => new[] { j.BlueprintTypeId, j.ProductTypeId ?? 0 }).Where(i => i > 0);
                var names = await me.LookupNamesAsync(who, ids, ct);
                var rows = ordered.Select(j => new
                {
                    job_id = j.JobId,
                    activity = j.ActivityId switch { 1 => "manufacturing", 3 => "TE research", 4 => "ME research", 5 => "copying", 8 => "invention", 9 or 11 => "reaction", _ => $"activity {j.ActivityId}" },
                    blueprint = names.DisplayName(j.BlueprintTypeId),
                    product = j.ProductTypeId is > 0 and var product ? names.DisplayName(product) : null,
                    runs = j.Runs,
                    status = j.Status,
                    ends = j.EndDate,
                    ready = j.ReadyAt(now)
                }).ToArray();
                return page.Rows(rows, new { character = who.Name, character_id = who.CharacterId, as_of = now,
                    available = jobs is not null, ready = jobsReady, name_lookup_warnings = names.Unavailable?.Count },
                    totalKnown: jobs is not null);
            }

            if (view == IndustryView.Mining)
            {
                var names = await me.LookupNamesAsync(who, (mined ?? []).Skip(page.Offset).Take(page.PageSize(20)).Select(m => m.TypeId), ct);
                var rows = (mined ?? []).Select(m => new { type_id = m.TypeId, ore = names.DisplayName(m.TypeId), units = m.Units }).ToArray();
                return page.Rows(rows, new { character = who.Name, character_id = who.CharacterId, as_of = now,
                    available = mining is not null, mining_complete = miningComplete, source_page_limit = 5, observed_types = mined?.Length,
                    name_lookup_warnings = names.Unavailable?.Count }, totalKnown: miningComplete);
            }

            var planets = await CharacterDataService.TryReadAsync(() => me.GetAsync<List<PlanetRow>>(who, "planets", ct), ct);
            var unavailable = new[] { "industry/jobs", "mining", "planets" }
                .Select(suffix => EsiReadScopes.Missing(who, $"/characters/{who.CharacterId}/{suffix}"))
                .OfType<string>().ToArray();
            return page.Record(new
            {
                character = who.Name,
                character_id = who.CharacterId,
                as_of = now,
                jobs_available = jobs is not null,
                undelivered_jobs = jobs?.Count,
                ready_jobs = jobsReady,
                mining_available = mining is not null,
                mining_complete = miningComplete,
                mining_source_page_limit = 5,
                mined_types_observed = mined?.Length,
                mined_units_observed = mined?.Sum(m => m.Units),
                planets_available = planets is not null,
                colonies = planets?.Count,
                unavailable = unavailable.Length > 0 ? unavailable : null
            });
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_me_activities"), Description("Read available pilot activities, research, loyalty points and standings.")]
    public static Task<string> Activities(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_me_activities", pilot = who.CharacterId, grant = who.GrantId, detail }, limit, cursor, ct);
            var coverage = new Dictionary<string, object>();
            var result = new Dictionary<string, object?> { ["character"] = who.Name, ["pilot_id"] = who.CharacterId, ["coverage"] = coverage };
            List<Standing>? standings = null;
            List<LpBalance>? loyalty = null;

            (string Key, string Route)[] sections =
            [
                ("freelance_jobs", "freelance-jobs"),
                ("mercenary_tactical_operations", "mercenary-tactical-operations"),
                ("military_campaign_objectives", "military-campaigns/objectives"),
                ("research_agents", "agents_research"),
                ("loyalty_points", "loyalty/points"),
                ("standings", "standings")
            ];
            var selected = detail is null ? null : detail.Split('/').ElementAtOrDefault(1);
            if (selected is not null && !sections.Any(s => s.Key == selected) || detail is not null && selected is null)
                throw new ArgumentException("Choose an activity path from detail_fields.", nameof(detail));
            foreach (var (key, suffix) in sections)
            {
                if (selected is not null && key != selected)
                    continue;
                try
                {
                    var source = await me.GetPageAsync<JsonElement>(who, suffix, ct);
                    var data = source.Data;
                    bool available = data.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
                    coverage[key] = new { available, total_pages = available ? source.TotalPages : (int?)null };
                    if (!available)
                        continue;
                    if (key == "standings" && data.ValueKind == JsonValueKind.Array)
                        standings = data.Deserialize<List<Standing>>();
                    else if (key == "loyalty_points" && data.ValueKind == JsonValueKind.Array)
                        loyalty = data.Deserialize<List<LpBalance>>();
                    else
                        result[key] = data;
                }
                catch (NotLoggedInException ex)
                {
                    coverage[key] = new { available = false, unavailable = ex.Message };
                }
                catch (EsiApiException ex)
                {
                    coverage[key] = new { available = false, status_code = ex.StatusCode };
                }
            }

            var names = await me.LookupNamesAsync(who, (standings?.Select(s => s.FromId) ?? [])
                .Concat(loyalty?.Select(l => l.CorporationId) ?? []), ct);
            if (standings is not null)
                result["standings"] = standings.OrderBy(s => s.FromType, StringComparer.Ordinal).ThenByDescending(s => s.Value)
                    .ThenBy(s => s.FromId).Select(s => new
                    {
                        from_id = s.FromId,
                        from = names.DisplayName(s.FromId),
                        type = s.FromType,
                        standing = Math.Round(s.Value, 2)
                    }).ToArray();
            if (loyalty is not null)
                result["loyalty_points"] = loyalty.OrderByDescending(l => l.LoyaltyPoints).ThenBy(l => l.CorporationId)
                    .Select(l => new
                    {
                        corporation = names.DisplayName(l.CorporationId),
                        corporation_id = l.CorporationId,
                        lp = l.LoyaltyPoints
                    }).ToArray();
            if (names.Unavailable is { Count: > 0 } unavailable)
                result["name_lookup_warnings"] = unavailable.Count;
            if (selected is not null && !result.ContainsKey(selected))
                return page.Record(result, untrusted: true);
            return ToolProjection.Decision(result, page, detail, "loyalty_points", untrusted: true);
        }, cancellationToken: ct);

    // ---- search & raw ----

    [McpServerTool(Name = "eve_search"), Description("Find partial names with a linked pilot, including visible structures. Use eve_resolve for exact public lookups.")]
    public static Task<string> Search(
        CharacterDataService me,
        [Description("Text to search for (at least 3 characters)")] string text,
        [Description("Comma-separated categories: inventory_type, solar_system, station, structure, region, constellation, corporation, alliance, character, agent, faction (default: inventory_type,solar_system,station)")] string categories = "inventory_type,solar_system,station",
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (string.IsNullOrWhiteSpace(text) || text.Trim().Length < 3)
                throw new ArgumentException("text must have at least 3 characters.", nameof(text));
            var cats = categories.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var allowed = new HashSet<string> { "agent", "alliance", "character", "constellation", "corporation", "faction", "inventory_type", "region", "solar_system", "station", "structure" };
            if (cats.Length == 0 || cats.Any(c => !allowed.Contains(c)))
                throw new ArgumentException($"categories must be from: {string.Join(", ", allowed)}.", nameof(categories));

            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_search", pilot = who.CharacterId, grant = who.GrantId, text, cats }, limit, cursor, ct);
            var found = await me.SearchAsync(who, text, cats, ct);
            var names = await me.LookupNamesAsync(who, found.Values.SelectMany(ids => ids), ct);
            var rows = found.OrderBy(kv => kv.Key, StringComparer.Ordinal).SelectMany(kv => kv.Value
                .Select(id => new { category = kv.Key, id, name = names.Name(id) })
                .OrderBy(row => row.name?.Length ?? int.MaxValue).ThenBy(row => row.id)).ToArray();
            return page.Rows(rows, new { pilot_id = who.CharacterId, name_lookup_warnings = names.Unavailable?.Count },
                untrusted: true, field: "matches");
        }, cancellationToken: ct);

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
            {
                var suffix = body.TrimStart('/');
                EsiReadScopes.Require(who, $"/corporations/0/{suffix}");
                path = $"/corporations/{await me.GetCorporationIdAsync(who, ct)}/{suffix}";
            }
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

}
