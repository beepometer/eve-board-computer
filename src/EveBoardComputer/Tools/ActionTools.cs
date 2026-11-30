using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Computer;
using EveBoardComputer.Dogma;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// In-game actions CCP exposes through ESI: autopilot, opening client
/// windows, saving fittings, mail, contacts, fleet invites, calendar.
/// These need the action scopes (re-run eve_auth_login after upgrading)
/// and the character to be logged in to the game for UI actions.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.InGameAction)]
public static class ActionTools
{
    internal const string OpenWindowScope = "esi-ui.open_window.v1";

    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    // ---- helpers ----

    private static async Task Write(CharacterDataService me, Auth.EveSsoService sso, Auth.StoredCharacter who, HttpMethod method,
        string path, object? body, string scope, CancellationToken ct)
    {
        RequireScope(who, scope);
        var auth = await sso.GetAuthAsync(who.CharacterId, ct);
        if (Auth.SsoOptions.AssistantWriteScopes.Contains(scope)) sso.RequireAssistantWrites();
        await me.Client.WriteAsync(method, path, body, auth, ct);
    }

    private static void RequireScope(Auth.StoredCharacter who, string scope)
    {
        if (!who.Scopes.Contains(scope))
            throw new NotLoggedInException($"{who.Name}'s login lacks {scope}. Use eve_auth_login with character '{who.Name}' and scope '{scope}'.");
    }

    internal static Task OpenMarketAsync(CharacterDataService me, Auth.EveSsoService sso, Auth.StoredCharacter who, long typeId, CancellationToken ct)
        => Write(me, sso, who, HttpMethod.Post, $"/ui/openwindow/marketdetails?type_id={typeId}", null, OpenWindowScope, ct);

    internal static Task OpenContractAsync(CharacterDataService me, Auth.EveSsoService sso, Auth.StoredCharacter who, long contractId, CancellationToken ct)
        => Write(me, sso, who, HttpMethod.Post, $"/ui/openwindow/contract?contract_id={contractId}", null, OpenWindowScope, ct);

    /// <summary>Resolve names (exact, any category) to IDs via ESI; falls back to the SDE for systems/types.</summary>
    internal static async Task<Dictionary<string, (long Id, string Category)>> ResolveAsync(
        SearchService search, SdeLite? sde, IEnumerable<string> names, CancellationToken ct, bool placesFirst = false)
    {
        var list = names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Dictionary<string, (long, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in list)
            if (long.TryParse(n, out var id))
                result[n] = (id, "id");
        var lookup = list.Where(n => !result.ContainsKey(n)).ToList();
        if (lookup.Count > 0)
        {
            var r = await search.ResolveNamesToIdsAsync(lookup, ct);
            void Take(List<Models.IdNamePair>? pairs, string cat)
            {
                foreach (var p in pairs ?? [])
                    result.TryAdd(p.Name, (p.Id, cat));
            }
            // A name can exist in several categories (there is a character called "Jita"):
            // windows/destinations want places and items first, mail/contacts/fleet want people first
            if (placesFirst)
            {
                Take(r?.Systems, "solar_system");
                Take(r?.Stations, "station");
                Take(r?.InventoryTypes, "inventory_type");
                Take(r?.Regions, "region");
                Take(r?.Constellations, "constellation");
                Take(r?.Factions, "faction");
            }
            Take(r?.Characters, "character");
            Take(r?.Corporations, "corporation");
            Take(r?.Alliances, "alliance");
            Take(r?.Systems, "solar_system");
            Take(r?.Stations, "station");
            Take(r?.InventoryTypes, "inventory_type");
            Take(r?.Regions, "region");
            Take(r?.Constellations, "constellation");
            Take(r?.Factions, "faction");
            Take(r?.Agents, "agent");
        }
        if (sde is not null)
            foreach (var n in list.Where(n => !result.ContainsKey(n)))
            {
                if (sde.SystemByName.TryGetValue(n, out var sid)) result[n] = (sid, "solar_system");
                else if (sde.TryResolveType(n, fuzzy: true) is { } t) result[n] = (t.Id, "inventory_type");
            }
        return result;
    }

    private static async Task<SdeLite?> TrySde(SdeService s, CancellationToken ct)
    {
        try { return await s.GetAsync(ct); } catch (ArgumentException) { return null; }
    }

    // ---- autopilot & windows ----

    [McpServerTool(Name = "eve_set_destination"), ToolSafety(ToolSafety.InGameAction, Destructive = true), Description("Set or add an in-game waypoint for the named character. Confirm the pilot and destination before calling. The character must be logged in to EVE. The board computer watches the next gates while the followed pilot flies the planned route. Check route_watch for the watch result." + Auth.EveSsoService.UngatedWriteDescription)]
    public static Task<string> SetDestination(
        CharacterDataService me, SearchService search, SdeService sdeService,
        [Description("System or station name, or a structure/station/system ID")] string destination,
        [Description("Add as a waypoint instead of replacing the route (default false)")] bool addWaypoint = false,
        [Description("With addWaypoint: put it first instead of last")] bool first = false,
        [Description(CharacterParam)] string? character = null,
        [Description("Allow low-sec or null-sec on the pinned route only after the pilot explicitly accepts that route's security exposure")] bool allowInsecureRoute = false,
        Computer.IBoardComputerView? computer = null,
        CancellationToken ct = default, McpServer? server = null, WriteReceipts? receipts = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var sde = await TrySde(sdeService, ct);
            var target = await RouteService.ResolveAsync(destination, sde, search, nameRequired: false, ct);
            var watch = await RouteService.SetAndWatchAsync(me, computer, who.CharacterId, target, ct, addWaypoint, first,
                actor: McpAssistant.Actor(server), receipts: receipts, source: WriteSource.Assistant, allowInsecureRoute: allowInsecureRoute);
            return new { done = addWaypoint ? "waypoint added" : "destination set", destination = target.Name, id = target.Id,
                character = who.Name, character_id = who.CharacterId, route_watch = watch };
        });

    [McpServerTool(Name = "eve_open_window"), Description("Open a window in the EVE client: 'market' (market details for an item), 'info' (show info for a character, corporation or alliance only — CCP's API does not open info for systems or items), or 'contract' (by contract ID). The character must be logged in to the game; the client ignores the request silently otherwise." + Auth.EveSsoService.UngatedWriteDescription)]
    public static Task<string> OpenWindow(
        CharacterDataService me, Auth.EveSsoService sso, SearchService search, SdeService sdeService,
        [Description("'market', 'info' or 'contract'")] string window,
        [Description("Item / entity name, or an ID (contract ID for 'contract')")] string target,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var w = window.Trim().ToLowerInvariant();
            long id;
            if (w == "contract")
                id = long.TryParse(target.Trim(), out var cid) ? cid : throw new ArgumentException("contract needs a numeric contract ID.");
            else
            {
                var sde = await TrySde(sdeService, ct);
                // Market wants items; CCP's info window only opens for characters, corporations and alliances
                var hits = await ResolveAsync(search, sde, [target], ct, placesFirst: w == "market");
                var hit = w == "market"
                    ? hits.Values.FirstOrDefault(v => v.Category is "inventory_type" or "id")
                    : hits.Values.FirstOrDefault(v => v.Category is "character" or "corporation" or "alliance" or "id");
                if (hit.Id == 0 && w == "info" && hits.Count > 0)
                    throw new ArgumentException($"'{target}' is a {hits.Values.First().Category}: the game's API only opens info windows for characters, corporations and alliances.");
                if (hit.Id == 0 && w == "market" && sde is not null && sde.TryResolveType(target, fuzzy: true) is { } t)
                    hit = (t.Id, "inventory_type");
                id = hit.Id != 0 ? hit.Id : throw new ArgumentException($"Unknown '{target}'.", nameof(target));
            }
            if (w == "market")
                await OpenMarketAsync(me, sso, who, id, ct);
            else if (w == "contract")
                await OpenContractAsync(me, sso, who, id, ct);
            else
            {
                var path = w switch
                {
                    "info" => $"/ui/openwindow/information?target_id={id}",
                    _ => throw new ArgumentException("window must be 'market', 'info' or 'contract'.", nameof(window))
                };
                await Write(me, sso, who, HttpMethod.Post, path, null, OpenWindowScope, ct);
            }
            return new { opened = w, target, id };
        });

    // ---- fittings ----

    [McpServerTool(Name = "eve_save_fitting"), Description("Save an EFT fit to the character's in-game Fitting window (then fit it in game with one click). Preserves slot families and explicit empty slots." + Auth.EveSsoService.UngatedWriteDescription)]
    public static Task<string> SaveFitting(
        CharacterDataService me, Auth.EveSsoService sso, SdeService sdeService, DogmaService dogmaService,
        [Description("EFT fit text")] string eft,
        [Description("Optional: fitting name (default: the name in the EFT header)")] string? name = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default, McpServer? server = null, WriteReceipts? receipts = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var sde = await sdeService.GetCurrentAsync(ct);
            var dogma = await dogmaService.GetAsync(sde, ct);
            var (shipId, fitName, items, unknown) = EftToFitting(eft, sde, dogma);
            if (unknown.Count > 0)
                throw new ArgumentException($"Unknown items: {string.Join(", ", unknown)}.");
            var body = new
            {
                name = (name ?? fitName ?? "Fit").Length > 50 ? (name ?? fitName ?? "Fit")[..50] : name ?? fitName ?? "Fit",
                description = "Saved by your board computer",
                ship_type_id = shipId,
                items = items.Select(i => new { type_id = i.TypeId, flag = i.Flag, quantity = i.Quantity }).ToList()
            };
            var ship = sde.Types.GetValueOrDefault(shipId)?.Name;
            var actor = McpAssistant.Actor(server);
            var objectName = ship ?? body.name;
            var objectId = body.name;
            string response;
            try
            {
                if (!who.Scopes.Contains("esi-fittings.write_fittings.v1"))
                    throw new NotLoggedInException($"{who.Name}'s login lacks esi-fittings.write_fittings.v1. Use eve_auth_login with character '{who.Name}' and scope 'esi-fittings.write_fittings.v1'.");
                var auth = await sso.GetAuthAsync(who.CharacterId, ct);
                response = await me.Client.WriteAsync(HttpMethod.Post, $"/characters/{who.CharacterId}/fittings", body, auth, ct);
            }
            catch (Exception ex) when (ex is EsiApiException or HttpRequestException or OperationCanceledException or Auth.SsoException or NotLoggedInException)
            {
                receipts?.Record(actor, who.CharacterId, "fitting", objectId, objectName, WriteReceipts.Failed(ex), WriteSource.Assistant);
                throw;
            }

            JsonElement? result = null;
            try
            {
                if (response.Length > 0) result = JsonSerializer.Deserialize<JsonElement>(response);
                if (result is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("fitting_id", out var id))
                    objectId = id.ToString();
            }
            finally
            {
                // A successful ESI response establishes the save even if the response contains no usable ID.
                receipts?.Record(actor, who.CharacterId, "fitting", objectId, objectName, "Saved to fittings", WriteSource.Assistant);
            }
            return new { saved = body.name, ship, items = items.Count, response = result };
        });

    internal sealed record FitSlot(long TypeId, string Flag, long Quantity);

    /// <summary>EFT → ESI fitting items with slot flags from dogma and EFT gap markers.</summary>
    internal static (long ShipId, string? Name, List<FitSlot> Items, List<string> Unknown) EftToFitting(string eft, SdeLite sde, DogmaData dogma)
    {
        long? Find(string n) => sde.TryResolveType(n, fuzzy: true)?.Id;
        string Bay(long id) => sde.Groups.GetValueOrDefault(sde.Types[id].GroupId)?.CategoryId switch
        {
            18 => "DroneBay", 87 => "FighterBay", _ => "Cargo"
        };

        var lines = eft.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
        var header = lines.FirstOrDefault(l => l.StartsWith('[') && l.EndsWith(']') && !l.StartsWith("[Empty", StringComparison.OrdinalIgnoreCase))
                     ?? throw new ArgumentException("EFT text needs a header like [Ship, Fit name].");
        var parts = header.Trim('[', ']').Split(',', 2, StringSplitOptions.TrimEntries);
        var shipId = sde.ResolveType(parts[0], fuzzy: true, kind: "ship").Id;
        var nextSlot = new Dictionary<string, int>();

        var items = new List<FitSlot>();
        var unknown = new List<string>();
        foreach (var l in lines.SkipWhile(l => l != header).Skip(1))
        {
            if (l.Length == 0) continue;
            if (Eft.EmptySlotFamily(l) is { } empty)
            {
                nextSlot[empty] = nextSlot.GetValueOrDefault(empty) + 1;
                continue;
            }

            var qty = System.Text.RegularExpressions.Regex.Match(l, @"^(.+?)\s+x(\d+)$");
            if (qty.Success)
            {
                if (Find(qty.Groups[1].Value) is { } bayId)
                    items.Add(new FitSlot(bayId, Bay(bayId), long.Parse(qty.Groups[2].Value)));
                else unknown.Add(qty.Groups[1].Value);
                continue;
            }
            var comma = l.IndexOf(", ", StringComparison.Ordinal);
            var module = (comma > 0 && !sde.TypeByName.ContainsKey(l) ? l[..comma] : l).Replace("/offline", "").Trim();
            var charge = comma > 0 && !sde.TypeByName.ContainsKey(l) ? l[(comma + 2)..].Trim() : null;
            if (Find(module) is not { } modId) { unknown.Add(module); continue; }
            var family = FitParser.SlotOf(dogma, modId);
            if (family is null && sde.Groups.GetValueOrDefault(sde.Types[modId].GroupId)?.CategoryId is 7 or 32)
            {
                unknown.Add($"{module} (slot unknown)");
                continue;
            }
            var flag = family is null ? Bay(modId) : $"{family}{nextSlot.GetValueOrDefault(family)}";
            items.Add(new FitSlot(modId, flag, 1));
            if (family is not null) nextSlot[family] = nextSlot.GetValueOrDefault(family) + 1;
            if (charge is not null)
            {
                if (Find(charge) is { } chId) items.Add(new FitSlot(chId, "Cargo", 1));
                else unknown.Add(charge);
            }
        }
        // Merge cargo duplicates
        var merged = items.Where(i => i.Flag != "Cargo").Concat(items.Where(i => i.Flag == "Cargo")
            .GroupBy(i => i.TypeId).Select(g => new FitSlot(g.Key, "Cargo", g.Sum(i => i.Quantity)))).ToList();
        return (shipId, parts.Length > 1 ? parts[1] : null, merged, unknown);
    }

    // ---- mail ----

    [McpServerTool(Name = "eve_send_mail"), ToolSafety(ToolSafety.Blocked), Description("Send an EVE mail from the character to characters, corporations or alliances (by name). Only when the user explicitly asks to send it; show them the text first if it was drafted." + Auth.EveSsoService.GatedWriteDescription)]
    public static Task<string> SendMail(
        CharacterDataService me, Auth.EveSsoService sso, SearchService search,
        [Description("Comma-separated recipient names (characters, corporations, alliances)")] string recipients,
        [Description("Subject (max 1000 chars)")] string subject,
        [Description("Body text")] string body,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            sso.RequireAssistantWrites();
            var who = me.ResolveCharacter(character);
            var names = recipients.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var hits = await ResolveAsync(search, null, names, ct);
            var missing = names.Where(n => !hits.TryGetValue(n, out var h) || h.Category is not ("character" or "corporation" or "alliance")).ToList();
            if (missing.Count > 0)
                throw new ArgumentException($"Not a character/corporation/alliance: {string.Join(", ", missing)}.");
            var payload = new
            {
                approved_cost = 0,
                subject,
                body = body.Replace("\n", "<br>"),
                recipients = names.Select(n => new { recipient_id = hits[n].Id, recipient_type = hits[n].Category }).ToList()
            };
            if (!who.Scopes.Contains("esi-mail.send_mail.v1"))
                throw new NotLoggedInException("Login lacks esi-mail.send_mail.v1. Run eve_auth_login again.");
            var auth = await sso.GetAuthAsync(who.CharacterId, ct);
            sso.RequireAssistantWrites();
            var mailId = await me.Client.WriteAsync(HttpMethod.Post, $"/characters/{who.CharacterId}/mail", payload, auth, ct);
            return new { sent = true, mail_id = mailId, to = names };
        });

    // ---- contacts ----

    [McpServerTool(Name = "eve_set_contact"), ToolSafety(ToolSafety.Blocked), Description("Add or update contacts (characters, corps, alliances by name) with a standing from -10 to +10, e.g. mark a hostile at -10 so the overview flags them. Set remove=true to delete them from contacts." + Auth.EveSsoService.GatedWriteDescription)]
    public static Task<string> SetContact(
        CharacterDataService me, Auth.EveSsoService sso, SearchService search,
        [Description("Comma-separated names")] string names,
        [Description("Standing -10..10 (ignored with remove)")] double standing = -10,
        [Description("Add to watch list (characters only)")] bool watched = false,
        [Description("Remove instead of add/update")] bool remove = false,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            sso.RequireAssistantWrites();
            var who = me.ResolveCharacter(character);
            var list = names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var found = await ResolveAsync(search, null, list, ct);
            // Contacts are characters, corporations, alliances (and factions); anything else would fail the whole batch
            var hits = found.Where(kv => kv.Value.Category is "character" or "corporation" or "alliance" or "faction")
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            var ids = list.Where(n => hits.ContainsKey(n)).Select(n => hits[n].Id).Distinct().ToList();
            if (ids.Count == 0)
                throw new ArgumentException("None of those names is a character, corporation, alliance or faction.");
            if (remove)
                await Write(me, sso, who, HttpMethod.Delete, $"/characters/{who.CharacterId}/contacts?contact_ids={string.Join(',', ids)}", null, "esi-characters.write_contacts.v1", ct);
            else
            {
                var s = Math.Clamp(standing, -10, 10).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                // POST adds new contacts; PUT updates existing ones. Try add, then update on conflict.
                try
                {
                    await Write(me, sso, who, HttpMethod.Post, $"/characters/{who.CharacterId}/contacts?standing={s}&watched={(watched ? "true" : "false")}", ids, "esi-characters.write_contacts.v1", ct);
                }
                catch (EsiApiException ex) when (ex.StatusCode is 400 or 409 or 422)
                {
                    await Write(me, sso, who, HttpMethod.Put, $"/characters/{who.CharacterId}/contacts?standing={s}&watched={(watched ? "true" : "false")}", ids, "esi-characters.write_contacts.v1", ct);
                }
            }
            return new { done = remove ? "removed" : $"standing {standing:0.#}", contacts = list.Where(hits.ContainsKey).ToList(), not_found = list.Where(n => !hits.ContainsKey(n)).ToList() };
        });

    // ---- fleet ----

    [McpServerTool(Name = "eve_fleet"), ToolSafety(ToolSafety.ReadOnly), Description("Read the character's fleet and role, with members, ships and locations when they are the fleet boss.")]
    public static Task<string> Fleet(
        CharacterDataService me, Auth.EveSsoService sso, SearchService search, SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var fleet = await me.GetAsync<CharFleet>(who, "fleet", ct)
                        ?? throw new ArgumentException($"{who.Name} is not in a fleet.");
            var auth = await sso.GetAuthAsync(who.CharacterId, ct);
            object? members = null;
            try
            {
                var m = await me.Client.GetAsync<List<FleetMember>>($"/fleets/{fleet.FleetId}/members", auth, ct) ?? [];
                var sde = await TrySde(sdeService, ct);
                var names = await search.TryGetNamesAsync(m.Select(x => x.CharacterId), ct);
                members = m.Select(x => new
                {
                    pilot = names.GetValueOrDefault(x.CharacterId),
                    role = x.Role,
                    ship = sde?.Types.GetValueOrDefault(x.ShipTypeId)?.Name ?? x.ShipTypeId.ToString(),
                    system = sde?.Systems.GetValueOrDefault(x.SolarSystemId)?.Name ?? x.SolarSystemId.ToString()
                }).ToList();
            }
            catch (EsiApiException) { members = "only the fleet boss can list members"; }
            return new { fleet_id = fleet.FleetId, role = fleet.Role, members };
        });

    [McpServerTool(Name = "eve_fleet_write"), ToolSafety(ToolSafety.Blocked), Description("Change a character's fleet: 'invite' pilots by name, 'kick' members, 'motd' to set the message of the day, or 'clear_motd' to clear it (boss/FC only)." + Auth.EveSsoService.GatedWriteDescription)]
    public static Task<string> FleetWrite(
        CharacterDataService me, Auth.EveSsoService sso, SearchService search,
        [Description("'invite', 'kick', 'motd' or 'clear_motd'")] string action,
        [Description("invite/kick: comma-separated pilot names; motd: the text")] string? value = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            sso.RequireAssistantWrites();
            var op = action.Trim().ToLowerInvariant();
            if (op is not ("invite" or "kick" or "motd" or "clear_motd"))
                throw new ArgumentException("Use invite, kick, motd or clear_motd.", nameof(action));
            var targets = (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (op is "invite" or "kick" && targets.Length == 0)
                throw new ArgumentException("Give at least one pilot name.", nameof(value));
            if (op == "motd" && string.IsNullOrWhiteSpace(value))
                throw new ArgumentException("Give MOTD text or use clear_motd.", nameof(value));

            var who = me.ResolveCharacter(character);
            RequireScope(who, Auth.SsoOptions.FleetReadScope);
            RequireScope(who, Auth.SsoOptions.FleetWriteScope);
            var fleet = await me.GetAsync<CharFleet>(who, "fleet", ct)
                        ?? throw new ArgumentException($"{who.Name} is not in a fleet.");
            switch (op)
            {
                case "invite" or "kick":
                {
                    var hits = await ResolveAsync(search, null, targets, ct);
                    var done = new List<string>();
                    foreach (var n in targets.Where(n => hits.TryGetValue(n, out var h) && h.Category == "character"))
                    {
                        if (op == "invite")
                            await Write(me, sso, who, HttpMethod.Post, $"/fleets/{fleet.FleetId}/members", new { character_id = hits[n].Id, role = "squad_member" }, Auth.SsoOptions.FleetWriteScope, ct);
                        else
                            await Write(me, sso, who, HttpMethod.Delete, $"/fleets/{fleet.FleetId}/members/{hits[n].Id}", null, Auth.SsoOptions.FleetWriteScope, ct);
                        done.Add(n);
                    }
                    return new { action = op, done, not_found = targets.Except(done).ToList() };
                }
                default:
                    var motd = op == "clear_motd" ? "" : value!;
                    await Write(me, sso, who, HttpMethod.Put, $"/fleets/{fleet.FleetId}", new { motd }, Auth.SsoOptions.FleetWriteScope, ct);
                    return new { motd };
            }
        });

    // ---- calendar ----

    [McpServerTool(Name = "eve_calendar"), ToolSafety(ToolSafety.ReadOnly), Description("Read upcoming calendar events for the character (corp ops and alliance fleets).")]
    public static Task<string> Calendar(
        CharacterDataService me,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () => await me.GetAsync<JsonElement>(me.ResolveCharacter(character), "calendar", ct));

    [McpServerTool(Name = "eve_calendar_respond"), ToolSafety(ToolSafety.Blocked, Destructive = false), Description("Respond to a calendar event in the character's name. Confirm the event and response before calling." + Auth.EveSsoService.GatedWriteDescription)]
    public static Task<string> RespondToCalendar(
        CharacterDataService me, Auth.EveSsoService sso,
        [Description("Event ID")] long eventId,
        [Description("accepted, declined or tentative")] string response,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            sso.RequireAssistantWrites();
            var who = me.ResolveCharacter(character);
            var reply = response.Trim().ToLowerInvariant();
            if (reply is not ("accepted" or "declined" or "tentative"))
                throw new ArgumentException("response must be accepted, declined or tentative.", nameof(response));
            await Write(me, sso, who, HttpMethod.Put, $"/characters/{who.CharacterId}/calendar/{eventId}",
                new { response = reply }, "esi-calendar.respond_calendar_events.v1", ct);
            return new { event_id = eventId, response = reply };
        });

    // ---- models ----

    internal sealed class CharFleet
    {
        [JsonPropertyName("fleet_id")] public long FleetId { get; set; }
        [JsonPropertyName("role")] public string Role { get; set; } = "";
    }

    internal sealed class FleetMember
    {
        [JsonPropertyName("character_id")] public long CharacterId { get; set; }
        [JsonPropertyName("role")] public string Role { get; set; } = "";
        [JsonPropertyName("ship_type_id")] public long ShipTypeId { get; set; }
        [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    }
}
