using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Logs;
using EveBoardComputer.Services;
using EveBoardComputer.Sde;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Read live state and control the board computer.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class ComputerTools
{
    [McpServerTool(Name = "eve_computer"), Description("Read live status, recent alerts, Route Watch, intel reporter evidence, fight review, and a linked pilot’s saved board items, write receipts and trip watches.")]
    public static Task<string> Computer(
        IBoardComputerView computer,
        [Description("status | alerts | route | fight | fight_share | debrief | autopsy | intel | trust | board | receipts | watches")] string action = "status",
        [Description("Number of alerts or review entries (default 20)")] int count = 20,
        CancellationToken ct = default,
        [Description("Encounter ID, fight share ID, board item ID, receipt object ID, or watch ID")] string? id = null,
        [Description("Character ID. Required for board, receipts and watches. Route defaults to the followed pilot.")] long? characterId = null,
        [Description("Optional board item or receipt kind")] string? kind = null,
        [Description("Optional board or receipt object reference")] string? objectRef = null,
        [Description("Optional trip ID for watches")] Guid? tripId = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var part = action.Trim().ToLowerInvariant();
            return part switch
            {
                "board" or "receipts" or "watches" => await computer.AssistantReadAsync(part,
                    characterId is > 0 ? characterId.Value : throw new ArgumentException("Give the linked pilot’s ID.", nameof(characterId)),
                    kind?.Trim(), objectRef?.Trim(),
                    id?.Trim(), tripId, count, ct),
                "status" => await computer.StatusAsync(ct),
                "alerts" => (await computer.RecentAsync(Math.Clamp(count, 1, 300), ct))
                    .Select(a => AlertEvidence(a, includeJournalFacts: false)).ToList(),
                "route" => await computer.RouteAsync(null, ct, characterId),
                "fight" when !string.IsNullOrWhiteSpace(id) => await computer.TrustAsync("fight:" + id.Trim(), 1, ct),
                "fight" => throw new ArgumentException("An encounter ID is required."),
                "fight_share" when Guid.TryParse(id, out var shareId) => await computer.TrustAsync($"fight_share:{shareId:D}", 1, ct),
                "fight_share" => throw new ArgumentException("A fight share ID is required."),
                "debrief" => await computer.TrustAsync("debriefs", Math.Clamp(count, 1, 50), ct),
                "autopsy" => await computer.TrustAsync("autopsies", Math.Clamp(count, 1, 20), ct),
                "intel" => await computer.IntelAsync(ct),
                "trust" => await computer.TrustAsync("trust", Math.Clamp(count, 1, 50), ct),
                _ => throw new ArgumentException("Use status, alerts, route, fight, fight_share, debrief, autopsy, intel, trust, board, receipts or watches.", nameof(action))
            };
        });

    internal static object AlertEvidence(Alert alert, bool includeJournalFacts)
    {
        if (alert is { Kind: "intel", RuleId: "intel.report" or "intel.clear" or "intel.raw" or null })
        {
            var observed = alert.Payload is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("observed", out var value) && value.ValueKind == JsonValueKind.String
                && value.TryGetDateTime(out var timestamp) ? timestamp : alert.Time;
            return new
            {
                alert.Time, alert.Priority, alert.Kind, rule = alert.RuleId, system_id = alert.SystemId,
                subject = alert.SystemId is not null ? alert.Subject : null, source = "chat_log", observed
            };
        }
        if (!includeJournalFacts)
            return new { alert.Time, alert.Priority, alert.Kind, Rule = alert.RuleId, alert.Text, alert.Url, alert.SystemId, alert.Subject, alert.Confidence };
        return new
        {
            alert.Time, alert.Priority, alert.Kind, alert.Text, alert.Url, rule = alert.RuleId, confidence = alert.Confidence,
            system_id = alert.SystemId, subject = alert.Subject, payload = alert.Payload, spoken = alert.Spoken
        };
    }

    [McpServerTool(Name = "eve_computer_write"), ToolSafety(ToolSafety.Blocked, Destructive = false), Description("Change board-computer settings, speak a line, set or clear Route Watch, stop automatic rerouting for an app-set route, or apply a trust proposal. Get the current route ID from eve_computer route.")]
    public static Task<string> ComputerWrite(
        IBoardComputerView computer,
        Sde.SdeService sdeService,
        [Description("configure | say | route_set | route_clear | reroute_stop | accept")] string action,
        [Description("say: text to speak; accept: proposal ID; route_set: destination system name or ID; reroute_stop: route ID")] string? text = null,
        [Description("configure: jumps around you that count as near (0-30)")] int? radius = null,
        [Description("configure: comma-separated intel channel names/substrings")] string? intelChannels = null,
        [Description("configure: killfeed on/off")] bool? killfeed = null,
        [Description("configure: chat intel on/off")] bool? chatIntel = null,
        [Description("configure: tackle/combat alerts on/off")] bool? combatAlerts = null,
        [Description("configure: system entry reports on/off")] bool? systemReports = null,
        [Description("configure: skill/industry/market/PI watchers on/off")] bool? watchers = null,
        [Description("configure: character to follow")] string? character = null,
        [Description("configure: per alert type, e.g. 'kill=urgent, planets=off'. Modes: default, urgent, notable, off")] string? events = null,
        [Description("configure: contract watch list, comma-separated ships/items (announced when one is up cheaply near you or at Jita/Amarr); 'none' clears it")] string? contractWatch = null,
        [Description("configure: contract watch minimum discount against the parts, %")] double? contractMinDiscount = null,
        [Description("configure: contract watch: also announce any watched contract at or under this price (ISK; 0 clears)")] double? contractMaxPrice = null,
        [Description("route_set and route_clear: optional character ID. reroute_stop: character ID (required)")] long? characterId = null,
        CancellationToken ct = default, McpServer? server = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var actor = McpAssistant.Actor(server);
            return action.Trim().ToLowerInvariant() switch
            {
                "configure" => await computer.ConfigureAsync(Patch(radius, intelChannels, killfeed, chatIntel,
                    combatAlerts, systemReports, watchers, character, events, contractWatch, contractMinDiscount, contractMaxPrice), ct, actor),
                "say" => await Say(computer, text, ct),
                "route_set" => await SetRoute(computer, sdeService, text, ct, actor, characterId),
                "route_clear" => await computer.RouteAsync(new RouteRequest(0, Clear: true, Actor: actor, AttributionSource: WriteSource.Assistant), ct, characterId),
                "reroute_stop" when Guid.TryParse(text, out var id) && id != Guid.Empty => characterId is > 0
                    ? await computer.RouteAsync(new RouteRequest(0, StopRerouteId: id, Actor: actor, AttributionSource: WriteSource.Assistant), ct, characterId)
                    : throw new ArgumentException("Pass the pilot's ID in characterId."),
                "reroute_stop" => throw new ArgumentException("Pass the route ID in text."),
                "accept" => await Accept(computer, text, ct, actor),
                _ => throw new ArgumentException("Use configure, say, route_set, route_clear, reroute_stop or accept.", nameof(action))
            };
        });

    private static async Task<object> SetRoute(IBoardComputerView computer, Sde.SdeService sdeService, string? destination, CancellationToken ct, string actor, long? characterId)
    {
        if (string.IsNullOrWhiteSpace(destination))
            throw new ArgumentException("route_set needs text: a destination system name or ID.");
        var sde = await sdeService.GetAsync(ct);
        var id = sde.ResolveSystem(destination);
        return await computer.RouteAsync(new RouteRequest(id, DestinationName: sde.Systems[id].Name, WatchOnly: true, Actor: actor, AttributionSource: WriteSource.Assistant), ct, characterId);
    }

    /// <summary>The tool's parameters as a settings patch (checked and clamped by the engine's <see cref="SettingsStore"/>).</summary>
    internal static JsonObject Patch(int? radius = null, string? intelChannels = null, bool? killfeed = null,
        bool? chatIntel = null, bool? combatAlerts = null, bool? systemReports = null, bool? watchers = null,
        string? character = null, string? events = null, string? contractWatch = null, double? contractMinDiscount = null, double? contractMaxPrice = null)
    {
        var p = new JsonObject();
        if (radius is { } r) p["Radius"] = r;
        if (intelChannels is not null)
            p["IntelChannels"] = new JsonArray(intelChannels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => (JsonNode)x).ToArray());
        if (killfeed is { } k) p["Killfeed"] = k;
        if (chatIntel is { } ci) p["ChatIntel"] = ci;
        if (combatAlerts is { } ca) p["CombatAlerts"] = ca;
        if (systemReports is { } sr) p["SystemReports"] = sr;
        if (watchers is { } w) p["Watchers"] = w;
        if (character is not null) p["Character"] = character;
        if (contractWatch is not null) p["ContractWatch"] = contractWatch;
        if (contractMinDiscount is { } md) p["ContractMinDiscount"] = md;
        if (contractMaxPrice is { } mp) p["ContractMaxPrice"] = mp > 0 ? mp : null;
        if (events is not null)
        {
            var modes = new JsonObject();
            foreach (var pair in events.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var kv = pair.Split('=', 2, StringSplitOptions.TrimEntries);
                if (kv.Length != 2)
                    throw new ArgumentException($"'{pair}': use type=mode with a type from {string.Join(", ", EventRule.Kinds.Select(x => x.Kind))}.", nameof(events));
                modes[kv[0].ToLowerInvariant()] = kv[1];
            }
            p["_events"] = modes;
        }
        return p;
    }

    /// <summary>Apply one of the trust feature's proposals (the pilot asked for it).</summary>
    private static async Task<object> Accept(IBoardComputerView computer, string? id, CancellationToken ct, string actor)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("accept needs text: the proposal's id (see action 'trust').");
        var trust = System.Text.Json.JsonSerializer.SerializeToElement(await computer.TrustAsync("trust", 10, ct));
        if (trust.TryGetProperty("proposals", out var proposals))
            foreach (var p in proposals.EnumerateArray())
                if (p.TryGetProperty("id", out var pid) && pid.GetString() == id.Trim() && p.TryGetProperty("setting", out var setting) && p.TryGetProperty("to", out var to))
                {
                    await computer.ConfigureAsync(new JsonObject { [setting.GetString()!] = JsonNode.Parse(to.GetRawText()) }, ct, actor);
                    return new { accepted = id.Trim(), setting = setting.GetString(), to = JsonNode.Parse(to.GetRawText()) };
                }
        throw new ArgumentException($"No proposal '{id}' right now (see action 'trust').");
    }

    private static async Task<object> Say(IBoardComputerView computer, string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("say needs text.");
        await computer.SayAsync(text, 2, DateTime.UtcNow, ct);
        return new { speaking = text };
    }

    [McpServerTool(Name = "eve_session"), Description("Pilot location, autopilot, combat, current activity, recent game log sessions, usual bounty ISK/hour, and undock briefing. Uses ESI when the game log has no location.")]
    public static Task<string> Session(
        IBoardComputerView computer,
        HistoryStore history,
        CharacterDataService me,
        EveLogService logs,
        [Description("Optional: character name or ID (needed only when several are logged in)")] string? character = null,
        [Description("How many past sessions (default 10)")] int sessions = 10,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            PilotNow? live;
            try { live = await computer.PilotAsync(ct, who.CharacterId); }
            catch (EngineCharacterMismatchException) { live = null; }
            if (live?.CharacterId != who.CharacterId) live = null;

            var pilot = await SessionLocationAsync(live, me, who, ct);
            var limit = Math.Clamp(sessions, 1, 50);
            var recent = RecentSessions(logs, who, limit, ct).ToList();
            if (recent.Count == 0)
                recent = history.Sessions(who.CharacterId).TakeLast(limit).Reverse().ToList();
            return new
            {
                character = who.Name,
                pilot = pilot is null ? null : new
                {
                    where = pilot.Where,
                    system = pilot.System,
                    station = pilot.Station,
                    autopilot = pilot.Autopilot,
                    in_combat = pilot.InCombat,
                    last_log_line = pilot.LastLogLine
                },
                current_session = live?.Session is { } r ? Describe(r) : null,
                usual_isk_per_hour = history.UsualIskPerHour(who.CharacterId) is { } usual ? Math.Round(usual) : (double?)null,
                recent_sessions = recent.Select(Describe).ToList(),
                briefing = await computer.BriefingAsync(who.CharacterId, ct),
                note = live is null ? "Live tracking is unavailable for this pilot."
                    : live.LastLogLine is null ? "No live game log lines yet." : null
            };
        });

    private static async Task<PilotNow?> SessionLocationAsync(PilotNow? live, CharacterDataService me, StoredCharacter who, CancellationToken ct)
    {
        if (live is { LastLogLine: not null, Where: nameof(PilotSession.Where.Docked) or nameof(PilotSession.Where.InSpace) })
            return live;
        var location = await CharacterDataService.TryReadAsync(() => me.GetAsync<CharLocation>(who, "location", ct), ct);
        if (location is not { SolarSystemId: > 0 })
            return live?.LastLogLine is not null ? live : null;

        var dock = location.StationId ?? location.StructureId;
        var ids = dock is { } dockId ? new[] { location.SolarSystemId, dockId } : [location.SolarSystemId];
        var names = await CharacterDataService.TryReadAsync(() => me.LookupNamesAsync(who, ids, ct), ct);
        string DisplayName(long id) => names?.DisplayName(id) ?? $"Unknown (ID {id})";
        return new PilotNow(who.Name, dock.HasValue ? nameof(PilotSession.Where.Docked) : nameof(PilotSession.Where.InSpace),
            DisplayName(location.SolarSystemId), dock is { } station ? DisplayName(station) : null,
            live?.LastLogLine is not null ? live.Autopilot : null, live?.LastLogLine is not null ? live.InCombat : null,
            live?.LastLogLine, live?.Session, who.CharacterId);
    }

    private static IEnumerable<PilotSession.Report> RecentSessions(EveLogService logs, StoredCharacter who, int limit, CancellationToken ct)
    {
        var files = logs.ListFiles([LogKind.Game], 1000)
            .Where(f => f.CharacterId is { } id ? id == who.CharacterId : string.Equals(f.Listener, who.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.SessionStarted ?? f.LastWriteUtc);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string? from = null;
            var jumps = 0;
            var summary = GamelogAnalyzer.Analyze(logs.ReadEntries(logs.Resolve(LogKind.Game, file.File), LogKind.Game).Select(line =>
            {
                var origin = PilotSession.JumpFromText(line.Text);
                if (origin is not null) jumps++;
                from ??= PilotSession.UndockSystem(line.Text) ?? origin;
                return line;
            }));
            if (summary.From is not { } start || summary.To is not { } end)
                continue;
            yield return new PilotSession.Report(start, end, from, summary.BountyIsk, summary.BountyEvents,
                summary.DamageTaken.Total, summary.DamageDealt.Total, summary.DamageTaken.ByCounterparty.Keys.FirstOrDefault(),
                jumps, summary.MinedUnits.Values.Sum(), summary.Lines);
            if (--limit == 0) yield break;
        }
    }

    private static object Describe(PilotSession.Report r) => new
    {
        start = r.Start,
        minutes = (int)Math.Round((r.End - r.Start).TotalMinutes),
        from_system = r.StartSystem,
        bounty_isk = Math.Round(r.BountyIsk),
        isk_per_hour = r.IskPerHour is { } h ? Math.Round(h) : (double?)null,
        damage_taken = r.DamageTaken,
        damage_dealt = r.DamageDealt,
        top_attacker = r.TopAttacker,
        jumps = r.Jumps,
        ore_units = r.OreUnits
    };
}
