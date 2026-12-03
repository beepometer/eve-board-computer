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

    private static async Task<string> Write(CharacterDataService me, Auth.EveSsoService sso, Auth.StoredCharacter who, HttpMethod method,
        string path, object? body, string scope, CancellationToken ct, bool reportUnconfirmed = false)
    {
        RequireScope(who, scope);
        var auth = await sso.GetAuthAsync(who.CharacterId, ct, who.GrantId);
        try
        {
            return await me.Client.WriteAsync(method, path, body, auth, ct, () =>
            {
                var current = me.RequireCharacter(who.CharacterId);
                if (current.GrantId != who.GrantId)
                    throw new NotLoggedInException("Pilot login changed.");
                RequireScope(current, scope);
            });
        }
        catch (Exception ex) when (reportUnconfirmed && !ct.IsCancellationRequested
            && (ex is TimeoutException || WriteReceipts.Failed(ex) == "Outcome unconfirmed"))
        {
            throw new UnconfirmedWriteException(ex);
        }
    }

    private sealed class UnconfirmedWriteException(Exception cause)
        : ToolUserException("EVE may have applied the change. Check the result in game before retrying.", cause);

    private static object? UnconfirmedWritePayload(Exception ex)
        => ex is UnconfirmedWriteException ? new { status = "outcome_unconfirmed", message = ex.Message } : null;

    private static void RequireScope(Auth.StoredCharacter who, string scope)
    {
        if (!who.Scopes.Contains(scope))
            throw new NotLoggedInException($"{who.Name}'s login lacks {scope}. Use eve_auth_login with character '{who.Name}' and scope '{scope}'.");
    }

    internal static Task OpenMarketAsync(CharacterDataService me, Auth.EveSsoService sso, Auth.StoredCharacter who, long typeId, CancellationToken ct)
        => Write(me, sso, who, HttpMethod.Post, $"/ui/openwindow/marketdetails?type_id={typeId}", null, OpenWindowScope, ct);

    internal static Task OpenContractAsync(CharacterDataService me, Auth.EveSsoService sso, Auth.StoredCharacter who, long contractId, CancellationToken ct)
        => Write(me, sso, who, HttpMethod.Post, $"/ui/openwindow/contract?contract_id={contractId}", null, OpenWindowScope, ct);

    private static async Task<SdeLite?> TrySde(SdeService s, CancellationToken ct)
    {
        try { return await s.GetAsync(ct); } catch (ArgumentException) { return null; }
    }

    // ---- autopilot & windows ----

    public sealed record CheckedRoute(
        [property: JsonPropertyName("character_id")] long CharacterId,
        [property: JsonPropertyName("destination_id")] long DestinationId,
        [property: JsonPropertyName("systems")] List<long> Systems);

    [McpServerTool(Name = "eve_set_destination"), ToolSafety(ToolSafety.InGameAction, Destructive = true), Description("Set a checked route, add a managed waypoint, or set one unwatched waypoint. Confirm the online pilot, path and security exposure.")]
    public static Task<string> SetDestination(
        CharacterDataService me, SearchService search, SdeService sdeService,
        [Description("System or station name, or a structure/station/system ID")] string destination,
        [Description("Add as a waypoint instead of replacing the route (default false)")] bool addWaypoint = false,
        [Description("With addWaypoint: put it first instead of last")] bool first = false,
        [Description(CharacterParam)] string? character = null,
        [Description("Allow low-sec or null-sec on the pinned route only after the pilot explicitly accepts that route's security exposure")] bool allowInsecureRoute = false,
        [Description("Use checked_route from eve_route_danger, or pass checkedRouteRef.")] CheckedRoute? checkedRoute = null,
        [Description("Write one unverified waypoint and clear any route watch. Confirm that choice with the pilot.")] bool waypointOnly = false,
        Computer.IBoardComputerView? computer = null,
        CancellationToken ct = default, McpServer? server = null,
        [Description("Use checked_route_ref from eve_route_danger in place of checkedRoute.")] Guid? checkedRouteRef = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            RequireScope(who, CharacterDataService.WaypointScope);
            if (checkedRoute is not null && checkedRouteRef is not null)
                throw new ArgumentException("Pass only one of checkedRoute or checkedRouteRef.");
            var sde = await TrySde(sdeService, ct);
            var target = await RouteService.ResolveAsync(destination, sde, search, requireSystem: !waypointOnly, ct, me, who);
            if (checkedRouteRef is { } reference)
                checkedRoute = CheckedRouteReferences.Resolve(reference, who.CharacterId, who.GrantId, target.Id);
            var path = ValidateCheckedRoute(who.CharacterId, target.Id, checkedRoute, addWaypoint, waypointOnly);
            var watch = await RouteService.SetAndWatchAsync(me, computer, who.CharacterId, target, ct, addWaypoint, first, path,
                actor: McpAssistant.Actor(server), source: WriteSource.Assistant, allowInsecureRoute: allowInsecureRoute,
                waypointOnly: waypointOnly, expectedGrant: who.GrantId);
            return new { done = addWaypoint ? "waypoint added" : "destination set", destination = ToolOutput.Excerpt(target.Name, 160), id = target.Id,
                character = ToolOutput.Excerpt(who.Name, 80), character_id = who.CharacterId, route_watch = ComputerTools.RouteAcknowledgement(watch) };
        });

    internal static List<long>? ValidateCheckedRoute(long characterId, long destinationId, CheckedRoute? route, bool append, bool waypointOnly)
    {
        if (route is null)
        {
            if (append || waypointOnly) return null;
            throw new ArgumentException("A checked route from eve_route_danger is required.");
        }
        if (waypointOnly || append || route.CharacterId != characterId || route.DestinationId != destinationId
            || route.Systems is not { Count: > 0 })
            throw new ArgumentException("Checked route does not match the waypoint request.");
        return route.Systems;
    }

    [McpServerTool(Name = "eve_open_window"), Description("Open a market, character, corporation, alliance or contract window in the pilot’s running EVE client.")]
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
                var hits = await search.ResolveExactAsync(sde, [target], ct, placesFirst: w == "market");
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
            return new { opened = w, id, character_id = who.CharacterId };
        });

    // ---- fittings ----

    [McpServerTool(Name = "eve_save_fitting"), Description("Save an EFT to in-game fittings with slot positions preserved. Unresolved items prevent saving.")]
    public static Task<string> SaveFitting(
        CharacterDataService me, Auth.EveSsoService sso, SdeService sdeService, DogmaService dogmaService,
        [Description("EFT fit text")] string eft,
        [Description("Optional: fitting name (default: the name in the EFT header)")] string? name = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default, McpServer? server = null, WriteReceipts? receipts = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetCurrentAsync(ct);
            var dogma = await dogmaService.GetAsync(sde, ct);
            var fitting = EftToFitting(eft, sde, dogma);
            var (shipId, fitName, items, unknown) = fitting;
            if (unknown.Count > 0)
                return new
                {
                    status = "not_saved",
                    warning = FitInput.Warning(unknown, "the fitting was not saved"),
                    unknown_count = unknown.Count,
                    unknown = unknown.Take(5).Select(item => ToolOutput.Excerpt(item, 120)).ToArray()
                };

            var who = me.ResolveCharacter(character);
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
                response = await Write(me, sso, who, HttpMethod.Post, $"/characters/{who.CharacterId}/fittings", body,
                    "esi-fittings.write_fittings.v1", ct);
            }
            catch (Exception ex) when (ex is EsiApiException or HttpRequestException or OperationCanceledException or Auth.SsoException or NotLoggedInException)
            {
                receipts?.Record(actor, who.CharacterId, "fitting", objectId, objectName, WriteReceipts.Failed(ex), WriteSource.Assistant);
                throw;
            }

            long? fittingId = null;
            if (response.Length > 0)
            {
                try
                {
                    using var result = JsonDocument.Parse(response);
                    if (result.RootElement.ValueKind == JsonValueKind.Object
                        && result.RootElement.TryGetProperty("fitting_id", out var id)
                        && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var value))
                        fittingId = value;
                }
                catch (JsonException) { } // ESI confirmed the save even when its response has no usable ID.
            }

            receipts?.Record(actor, who.CharacterId, "fitting", fittingId?.ToString() ?? objectId, objectName,
                "Saved to fittings", WriteSource.Assistant);
            return new
            {
                saved = body.name, fitting_id = fittingId, character_id = who.CharacterId, ship_type_id = shipId,
                items = items.Count, resolutions_count = fitting.Resolutions.Count
            };
        });

    internal sealed record FitSlot(long TypeId, string Flag, long Quantity);

    internal sealed record FittingInput(long ShipId, string? Name, List<FitSlot> Items, List<string> Unknown)
    {
        internal List<FitItemResolution> Resolutions { get; init; } = [];
    }

    /// <summary>EFT → ESI fitting items with slot flags from dogma and EFT gap markers.</summary>
    internal static FittingInput EftToFitting(string eft, SdeLite sde, DogmaData dogma)
    {
        var input = FitEft.Parse(eft, sde);
        var resolver = FitItemResolver.For(sde);
        var nextSlot = new Dictionary<string, int>();
        var items = new List<FitSlot>();
        foreach (var line in input.Lines)
        {
            if (line.EmptySlot is { } empty)
            {
                nextSlot[empty] = nextSlot.GetValueOrDefault(empty) + 1;
                continue;
            }
            if (line.Item is not { } item) continue;
            var category = resolver.Category(item.Id);
            var family = line.Stack ? null : FitParser.SlotOf(dogma, item.Id);
            if (!line.Stack && family is null && (category is 7 or 32 or 66))
            {
                input.Unknown.Add($"{line.Input} (slot unknown)");
                continue;
            }

            if (family is null)
            {
                var bay = category switch { 18 => "DroneBay", 87 => "FighterBay", _ => "Cargo" };
                items.Add(new(item.Id, bay, line.Quantity));
            }
            else
            {
                for (var i = 0; i < line.Quantity; i++)
                {
                    var number = nextSlot.GetValueOrDefault(family);
                    items.Add(new(item.Id, $"{family}{number}", 1));
                    nextSlot[family] = number + 1;
                }
            }
            if (line.Charge is { } charge) items.Add(new(charge.Id, "Cargo", line.Quantity));
        }
        // Merge cargo duplicates
        var merged = items.Where(i => i.Flag != "Cargo").Concat(items.Where(i => i.Flag == "Cargo")
            .GroupBy(i => i.TypeId).Select(g => new FitSlot(g.Key, "Cargo", g.Sum(i => i.Quantity)))).ToList();
        return new(input.Hull?.Id ?? 0, input.Name, merged, input.Unknown) { Resolutions = input.Resolutions };
    }

    // ---- mail ----

    [McpServerTool(Name = "eve_send_mail"), ToolSafety(ToolSafety.Blocked), Description("Send EVE mail when explicitly requested. Show drafted text before sending.")]
    public static Task<string> SendMail(
        CharacterDataService me, Auth.EveSsoService sso, SearchService search,
        [Description("Comma-separated recipient names (characters, corporations, alliances)")] string recipients,
        [Description("Subject (max 1000 chars)")] string subject,
        [Description("Body text")] string body,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            RequireScope(who, "esi-mail.send_mail.v1");
            var names = recipients.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (names.Length == 0)
                throw new ArgumentException("Give at least one recipient.", nameof(recipients));
            var hits = await search.ResolveExactAsync(null, names, ct);
            var missing = names.Where(n => !hits.TryGetValue(n, out var h) || h.Category is not ("character" or "corporation" or "alliance")).ToList();
            if (missing.Count > 0)
                throw new ArgumentException($"Not a character/corporation/alliance: {string.Join(", ", missing)}.");
            var payload = new
            {
                approved_cost = 0,
                subject,
                body = body.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                    .ReplaceLineEndings("\n").Replace("\n", "<br>"),
                recipients = names.Select(n => new { recipient_id = hits[n].Id, recipient_type = hits[n].Category }).ToList()
            };
            var mailId = await Write(me, sso, who, HttpMethod.Post, $"/characters/{who.CharacterId}/mail", payload,
                "esi-mail.send_mail.v1", ct, reportUnconfirmed: true);
            return new { sent = true, mail_id = long.TryParse(mailId, out var id) ? id : (long?)null,
                character_id = who.CharacterId, recipients = names.Length };
        }, errorPayload: UnconfirmedWritePayload, cancellationToken: ct);

    // ---- contacts ----

    [McpServerTool(Name = "eve_set_contact"), ToolSafety(ToolSafety.Blocked), Description("Add, update or remove EVE contacts and set standings or watch-list membership.")]
    public static Task<string> SetContact(
        CharacterDataService me, Auth.EveSsoService sso, SearchService search,
        [Description("Comma-separated names (max 25).")] string names,
        [Description("Standing from -10 to 10. Required for add or update. Omit when remove is true.")] double? standing = null,
        [Description("Add to watch list (characters only)")] bool watched = false,
        [Description("Remove instead of add/update (max 20 resolved contacts)")] bool remove = false,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var list = WriteTargets(names);
            if (!remove && (standing is not { } value || !double.IsFinite(value)))
                throw new ArgumentException("standing is required and must be a finite number for add or update.", nameof(standing));
            var found = await search.ResolveExactAsync(null, list, ct);
            // Contacts are characters, corporations, alliances (and factions); anything else would fail the whole batch
            var hits = found.Where(kv => kv.Value.Category is "character" or "corporation" or "alliance" or "faction")
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            var ids = list.Where(n => hits.ContainsKey(n)).Select(n => hits[n].Id).Distinct().ToList();
            if (ids.Count == 0)
                throw new ArgumentException("None of those names is a character, corporation, alliance or faction.");
            double? appliedStanding = null;
            if (remove)
            {
                if (ids.Count > 20)
                    throw new ArgumentException("Remove up to 20 distinct contacts per call.", nameof(names));
                await Write(me, sso, who, HttpMethod.Delete, $"/characters/{who.CharacterId}/contacts?contact_ids={string.Join(',', ids)}", null, "esi-characters.write_contacts.v1", ct, reportUnconfirmed: true);
            }
            else
            {
                appliedStanding = Math.Round(Math.Clamp(standing!.Value, -10, 10), 1);
                var s = appliedStanding.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                // POST adds new contacts; PUT updates existing ones. Try add, then update on conflict.
                try
                {
                    await Write(me, sso, who, HttpMethod.Post, $"/characters/{who.CharacterId}/contacts?standing={s}&watched={(watched ? "true" : "false")}", ids, "esi-characters.write_contacts.v1", ct, reportUnconfirmed: true);
                }
                catch (EsiApiException ex) when (ex.StatusCode is 400 or 409 or 422)
                {
                    await Write(me, sso, who, HttpMethod.Put, $"/characters/{who.CharacterId}/contacts?standing={s}&watched={(watched ? "true" : "false")}", ids, "esi-characters.write_contacts.v1", ct, reportUnconfirmed: true);
                }
            }
            return new
            {
                done = remove ? "removed" : "standing set",
                standing = appliedStanding,
                watched = remove ? (bool?)null : watched,
                character_id = who.CharacterId,
                affected = ids.Count,
                contacts = list.Where(hits.ContainsKey).Select(name => new { name, id = hits[name].Id }).ToArray(),
                not_found = list.Where(name => !hits.ContainsKey(name)).ToArray()
            };
        }, errorPayload: UnconfirmedWritePayload, cancellationToken: ct);

    // ---- fleet ----

    [McpServerTool(Name = "eve_fleet"), ToolSafety(ToolSafety.ReadOnly), Description("Read fleet ID, role and available roster.")]
    public static Task<string> Fleet(
        CharacterDataService me, SearchService search, SdeService sdeService,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var fleet = await me.GetAsync<CharFleet>(who, "fleet", ct)
                        ?? throw new ArgumentException($"{who.Name} is not in a fleet.");
            var path = $"/fleets/{fleet.FleetId}/members";
            var auth = await me.ReadAuthAsync(who, path, ct);
            var page = new ReferencePage(new { tool = "eve_fleet", pilot = who.CharacterId, grant = who.GrantId, fleet.FleetId }, limit, cursor, ct);
            List<FleetMember>? members;
            try { members = await me.Client.GetAsync<List<FleetMember>>(path, auth, ct); }
            catch (EsiApiException ex) when (ex.StatusCode is 401 or 403) { members = null; }
            if (members is null)
                return page.Record(new { fleet_id = fleet.FleetId, role = fleet.Role, roster_available = false });
            var sde = await TrySde(sdeService, ct);
            var names = await search.TryGetNamesAsync(members.Select(x => x.CharacterId), ct);
            var rows = members.OrderBy(x => x.CharacterId).Select(x => new
            {
                character_id = x.CharacterId,
                pilot = names.GetValueOrDefault(x.CharacterId),
                role = x.Role,
                ship = sde?.Types.GetValueOrDefault(x.ShipTypeId)?.Name ?? x.ShipTypeId.ToString(),
                system = sde?.Systems.GetValueOrDefault(x.SolarSystemId)?.Name ?? x.SolarSystemId.ToString()
            }).ToArray();
            return page.Rows(rows, new { fleet_id = fleet.FleetId, role = fleet.Role, roster_available = true }, field: "members");
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_fleet_write"), ToolSafety(ToolSafety.Blocked), Description("Invite or kick pilots, or set or clear the fleet MOTD.")]
    public static Task<string> FleetWrite(
        CharacterDataService me, Auth.EveSsoService sso, SearchService search,
        [Description("'invite', 'kick', 'motd' or 'clear_motd'")] string action,
        [Description("Invite/kick: up to 25 comma-separated pilots. MOTD: text.")] string? value = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var op = action.Trim().ToLowerInvariant();
            if (op is not ("invite" or "kick" or "motd" or "clear_motd"))
                throw new ArgumentException("Use invite, kick, motd or clear_motd.", nameof(action));
            var targets = op is "invite" or "kick" ? WriteTargets(value ?? "") : [];
            if (op == "motd" && string.IsNullOrWhiteSpace(value))
                throw new ArgumentException("Give MOTD text or use clear_motd.", nameof(value));

            var who = me.ResolveCharacter(character);
            EsiReadScopes.Require(who, $"/characters/{who.CharacterId}/fleet");
            RequireScope(who, Auth.SsoOptions.FleetWriteScope);
            var fleet = await me.GetAsync<CharFleet>(who, "fleet", ct)
                        ?? throw new ArgumentException($"{who.Name} is not in a fleet.");
            switch (op)
            {
                case "invite" or "kick":
                {
                    var hits = await search.ResolveExactAsync(null, targets, ct);
                    var results = await RunFleetBatchAsync(targets, hits, async id =>
                    {
                        if (op == "invite")
                            await Write(me, sso, who, HttpMethod.Post, $"/fleets/{fleet.FleetId}/members", new { character_id = id, role = "squad_member" }, Auth.SsoOptions.FleetWriteScope, ct);
                        else
                            await Write(me, sso, who, HttpMethod.Delete, $"/fleets/{fleet.FleetId}/members/{id}", null, Auth.SsoOptions.FleetWriteScope, ct);
                    }, ct);
                    return new { action = op, fleet_id = fleet.FleetId, character_id = who.CharacterId, results };
                }
                default:
                    var motd = op == "clear_motd" ? "" : value!;
                    await Write(me, sso, who, HttpMethod.Put, $"/fleets/{fleet.FleetId}", new { motd }, Auth.SsoOptions.FleetWriteScope, ct);
                    return new { action = op, fleet_id = fleet.FleetId, character_id = who.CharacterId, updated = true };
            }
        });

    internal sealed record FleetResult(string Pilot, long? CharacterId, bool Attempted, string Status, string? Error = null);

    internal static async Task<List<FleetResult>> RunFleetBatchAsync(
        IEnumerable<string> names, IReadOnlyDictionary<string, (long Id, string Category)> hits,
        Func<long, Task> write, CancellationToken ct)
    {
        var results = new List<FleetResult>();
        var processed = new HashSet<long>();
        var failed = false;
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (!hits.TryGetValue(name, out var hit) || hit.Category != "character")
                results.Add(new(name, null, false, "not_found"));
            else if (processed.Add(hit.Id))
            {
                if (failed)
                {
                    results.Add(new(name, hit.Id, false, "unattempted"));
                    continue;
                }
                try
                {
                    await write(hit.Id);
                    results.Add(new(name, hit.Id, true, "completed"));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ToolRunner.Describe(ex) is not null)
                {
                    failed = true;
                    var status = WriteReceipts.Failed(ex) == "Outcome unconfirmed" ? "outcome_unconfirmed" : "failed";
                    results.Add(new(name, hit.Id, true, status,
                        ToolRunner.Describe(ex) is { } error ? ToolOutput.Excerpt(error, 240) : null));
                }
            }
        }
        return results;
    }

    // Keep every target outcome in one acknowledgement, including an escaped ESI error.
    private static string[] WriteTargets(string input)
    {
        var targets = input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Length == 0)
            throw new ArgumentException("Give at least one name.");
        if (targets.Length > 25 || ToolOutput.ByteCount(ToolOutput.Serialize(targets)) > 3000)
            throw new ArgumentException("Use up to 25 names per call and keep the name list under 3 KB.");
        return targets;
    }

    // ---- calendar ----

    [McpServerTool(Name = "eve_calendar_respond"), ToolSafety(ToolSafety.Blocked), Description("RSVP to a confirmed calendar event for the pilot.")]
    public static Task<string> RespondToCalendar(
        CharacterDataService me, Auth.EveSsoService sso,
        [Description("Event ID")] long eventId,
        [Description("accepted, declined or tentative")] string response,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var reply = response.Trim().ToLowerInvariant();
            if (reply is not ("accepted" or "declined" or "tentative"))
                throw new ArgumentException("response must be accepted, declined or tentative.", nameof(response));
            await Write(me, sso, who, HttpMethod.Put, $"/characters/{who.CharacterId}/calendar/{eventId}",
                new { response = reply }, "esi-calendar.respond_calendar_events.v1", ct, reportUnconfirmed: true);
            return new { event_id = eventId, character_id = who.CharacterId, response = reply };
        }, errorPayload: UnconfirmedWritePayload, cancellationToken: ct);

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
