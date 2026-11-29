using System.ComponentModel;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Control and read the board computer (live intel engine with voice).</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class ComputerTools
{
    [McpServerTool(Name = "eve_computer"), ToolSafety(ToolSafety.Blocked, Destructive = false), Description("The board computer: a background intel engine that watches the live killfeed near you, intel chat channels, your combat log (tackle), system changes, skill queue, industry, notifications, undercut orders and PI extractors, and SPEAKS alerts. Actions: 'status', 'alerts' (recent alerts), 'configure' (set options), 'say' (speak text), 'voices' (installed voices), 'mute'/'unmute', 'route' (the route set with eve_set_destination it checks ahead for camps; 'route_clear' forgets it), 'intel' (how often each intel-channel reporter's reports were confirmed; the confidence intel alerts carry), 'trust' (how often each kind of call was right: calibration per rule and hedge word, rules speaking more carefully, proposed setting changes), 'debrief' (the last fights: duration, damage, closest call, the calls made and whether they were right, what to change), 'autopsy' (lost ships: the timeline before the loss and whether leaving at a call would have saved it, estimated), 'accept' (apply a proposal from 'trust' when the pilot says so; text = its id).")]
    public static Task<string> Computer(
        IBoardComputerView computer,
        [Description("status | alerts | configure | say | test | voices | mute | unmute | route | route_clear | intel | trust | debrief | autopsy | accept")] string action = "status",
        [Description("say: text to speak; accept: the proposal id")] string? text = null,
        [Description("alerts: how many (default 20); debrief/autopsy: how many")] int count = 20,
        [Description("configure: jumps around you that count as near (0-30)")] int? radius = null,
        [Description("configure: comma-separated intel channel names/substrings")] string? intelChannels = null,
        [Description("configure: minimum priority spoken (0 all, 1 notable, 2 urgent only)")] int? speakPriority = null,
        [Description("configure: voice rate -10..10")] int? voiceRate = null,
        [Description("configure: voice name (see 'voices')")] string? voiceName = null,
        [Description("configure: killfeed on/off")] bool? killfeed = null,
        [Description("configure: chat intel on/off")] bool? chatIntel = null,
        [Description("configure: tackle/combat alerts on/off")] bool? combatAlerts = null,
        [Description("configure: system entry reports on/off")] bool? systemReports = null,
        [Description("configure: skill/industry/market/PI watchers on/off")] bool? watchers = null,
        [Description("configure: character to follow")] string? character = null,
        [Description("configure: 'windows' or 'piper' (local neural voice)")] string? voiceEngine = null,
        [Description("configure: Piper voice name (see 'voices')")] string? piperVoice = null,
        [Description("configure: chime before alerts on/off")] bool? chimes = null,
        [Description("configure: volume 0.05-1.0")] double? volume = null,
        [Description("configure: per alert type, e.g. 'market=silent, kill=urgent, planets=off'. Types: combat, kill, intel, system, notification, skills, industry, market, planets, status. Modes: normal, urgent (interrupts), notable, briefing (never spoken, kept for briefings), silent (logged only), off")] string? events = null,
        [Description("configure: contract watch list, comma-separated ships/items (announced when one is up cheaply near you or at Jita/Amarr); 'none' clears it")] string? contractWatch = null,
        [Description("configure: contract watch minimum discount against the parts, %")] double? contractMinDiscount = null,
        [Description("configure: contract watch: also announce any watched contract at or under this price (ISK; 0 clears)")] double? contractMaxPrice = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            return action.Trim().ToLowerInvariant() switch
            {
                "status" => await computer.StatusAsync(ct),
                // Compact: the journal's facts without the payload and the spoken form
                "alerts" => (await computer.RecentAsync(Math.Clamp(count, 1, 300), ct))
                    .Select(a => new { a.Time, a.Priority, a.Kind, Rule = a.RuleId, a.Text, a.Url, a.SystemId, a.Subject, a.Confidence }).ToList(),
                "say" => await Say(computer, text, ct),
                "voices" => await computer.VoicesAsync(ct),
                "test" => await Test(computer, ct),
                "mute" => await computer.ConfigureAsync(new JsonObject { ["Voice"] = false }, ct),
                "unmute" => await computer.ConfigureAsync(new JsonObject { ["Voice"] = true }, ct),
                "trust" => await computer.TrustAsync("trust", Math.Clamp(count, 1, 50), ct),
                "debrief" or "debriefs" => await computer.TrustAsync("debriefs", Math.Clamp(count, 1, 50), ct),
                "autopsy" or "autopsies" => await computer.TrustAsync("autopsies", Math.Clamp(count, 1, 20), ct),
                "accept" => await Accept(computer, text, ct),
                "configure" => await computer.ConfigureAsync(Patch(radius, intelChannels, speakPriority, voiceRate, voiceName, killfeed, chatIntel,
                    combatAlerts, systemReports, watchers, character, voiceEngine, piperVoice, chimes, volume, events, contractWatch,
                    contractMinDiscount, contractMaxPrice), ct),
                "route" => await computer.RouteAsync(null, ct),
                "route_clear" => await computer.RouteAsync(new RouteRequest(0, Clear: true), ct),
                "intel" => await computer.IntelAsync(ct),
                _ => throw new ArgumentException("action must be status, alerts, configure, say, test, voices, mute, unmute, route, route_clear, intel, trust, debrief, autopsy or accept.", nameof(action))
            };
        });

    /// <summary>The tool's parameters as a settings patch (checked and clamped by the engine's <see cref="SettingsStore"/>).</summary>
    internal static JsonObject Patch(int? radius = null, string? intelChannels = null, int? speakPriority = null, int? voiceRate = null,
        string? voiceName = null, bool? killfeed = null, bool? chatIntel = null, bool? combatAlerts = null, bool? systemReports = null,
        bool? watchers = null, string? character = null, string? voiceEngine = null, string? piperVoice = null, bool? chimes = null,
        double? volume = null, string? events = null, string? contractWatch = null, double? contractMinDiscount = null, double? contractMaxPrice = null)
    {
        var p = new JsonObject();
        if (radius is { } r) p["Radius"] = r;
        if (intelChannels is not null)
            p["IntelChannels"] = new JsonArray(intelChannels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => (JsonNode)x).ToArray());
        if (speakPriority is { } sp) p["SpeakPriority"] = sp;
        if (voiceRate is { } vr) p["VoiceRate"] = vr;
        if (voiceName is not null) p["VoiceName"] = voiceName;
        if (killfeed is { } k) p["Killfeed"] = k;
        if (chatIntel is { } ci) p["ChatIntel"] = ci;
        if (combatAlerts is { } ca) p["CombatAlerts"] = ca;
        if (systemReports is { } sr) p["SystemReports"] = sr;
        if (watchers is { } w) p["Watchers"] = w;
        if (character is not null) p["Character"] = character;
        if (voiceEngine is not null) p["VoiceEngine"] = voiceEngine;
        if (piperVoice is not null) p["PiperVoice"] = piperVoice;
        if (chimes is { } ch) p["Chimes"] = ch;
        if (volume is { } vol) p["Volume"] = vol;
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

    /// <summary>Apply one of the trust feature's proposals (the pilot asked for it): the same settings change the phone's Accept makes.</summary>
    private static async Task<object> Accept(IBoardComputerView computer, string? id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("accept needs text: the proposal's id (see action 'trust').");
        var trust = System.Text.Json.JsonSerializer.SerializeToElement(await computer.TrustAsync("trust", 10, ct));
        if (trust.TryGetProperty("proposals", out var proposals))
            foreach (var p in proposals.EnumerateArray())
                if (p.TryGetProperty("id", out var pid) && pid.GetString() == id.Trim() && p.TryGetProperty("setting", out var setting) && p.TryGetProperty("to", out var to))
                {
                    await computer.ConfigureAsync(new JsonObject { [setting.GetString()!] = JsonNode.Parse(to.GetRawText()) }, ct);
                    return new { accepted = id.Trim(), setting = setting.GetString(), to = JsonNode.Parse(to.GetRawText()) };
                }
        throw new ArgumentException($"No proposal '{id}' right now (see action 'trust').");
    }

    private static async Task<object> Test(IBoardComputerView computer, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await computer.SayAsync("Board computer online. All systems nominal.", 0, now, ct);
        await computer.SayAsync("Intel. Tama, two jumps out.", 1, now, ct);
        await computer.SayAsync("Warning. Warp scramble attempt from hostile frigate.", 2, now, ct);
        return new { playing = "three sample alerts: info, notable, urgent" };
    }

    private static async Task<object> Say(IBoardComputerView computer, string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("say needs text.");
        await computer.SayAsync(text, 1, DateTime.UtcNow, ct);
        return new { speaking = text };
    }

    [McpServerTool(Name = "eve_session"), Description("The pilot right now and recent play sessions, from the game log the client writes: docked or in space, current system, autopilot, in combat; the running session (bounty ISK and ISK/hour, damage taken and dealt, top attacker, jumps, ore); the last sessions with the pilot's usual ISK/hour; and the undock briefing (training, wallet since yesterday, best-paying solo work).")]
    public static Task<string> Session(
        IBoardComputerView computer,
        HistoryStore history,
        CharacterDataService me,
        [Description("Optional: character name or ID (needed only when several are logged in)")] string? character = null,
        [Description("How many past sessions (default 10)")] int sessions = 10,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            PilotNow? live = null;
            string? problem = null;
            try { live = await computer.PilotAsync(ct, who.CharacterId); }
            catch (EngineCharacterMismatchException ex) { problem = ex.Message; }
            var past = history.Sessions(who.CharacterId).TakeLast(Math.Clamp(sessions, 1, 50)).Reverse().ToList();
            return new
            {
                pilot = live is { LastLogLine: not null } ? new
                {
                    where = live.Where,
                    system = live.System,
                    station = live.Station,
                    autopilot = live.Autopilot,
                    in_combat = live.InCombat,
                    last_log_line = live.LastLogLine
                } : null,
                current_session = live?.Session is { } r ? Describe(r) : null,
                usual_isk_per_hour = history.UsualIskPerHour(who.CharacterId),
                recent_sessions = past.Select(Describe).ToList(),
                briefing = await computer.BriefingAsync(who.CharacterId, ct),
                note = problem ?? (live?.LastLogLine is null ? "No game log lines seen yet." : null)
            };
        });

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
