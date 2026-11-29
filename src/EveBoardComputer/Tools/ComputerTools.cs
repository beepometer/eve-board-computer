using System.ComponentModel;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Control and read the board computer (live intel engine with voice).</summary>
[McpServerToolType]
public static class ComputerTools
{
    [McpServerTool(Name = "eve_computer"), Description("The board computer: a background intel engine that watches the live killfeed near you, intel chat channels, your combat log (tackle), system changes, skill queue, industry, notifications, undercut orders and PI extractors, and SPEAKS alerts. Actions: 'status', 'alerts' (recent alerts), 'configure' (set options), 'say' (speak text), 'voices' (installed voices), 'mute'/'unmute'.")]
    public static Task<string> Computer(
        BoardComputer computer,
        [Description("status | alerts | configure | say | test | voices | mute | unmute")] string action = "status",
        [Description("say: text to speak")] string? text = null,
        [Description("alerts: how many (default 20)")] int count = 20,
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
        [Description("configure: contract watch: also announce any watched contract at or under this price (ISK; 0 clears)")] double? contractMaxPrice = null)
        => ToolRunner.RunAsync<object>(() =>
        {
            object? result = action.Trim().ToLowerInvariant() switch
            {
                "status" => computer.Status(),
                "alerts" => computer.Recent(Math.Clamp(count, 1, 300)),
                "say" => Say(computer, text),
                "voices" => computer.Voices(),
                "test" => Test(computer),
                "mute" => Set(computer, c => c.Voice = false),
                "unmute" => Set(computer, c => c.Voice = true),
                "configure" => Set(computer, c =>
                {
                    if (radius is { } r) c.Radius = Math.Clamp(r, 0, 30);
                    if (intelChannels is not null) c.IntelChannels = intelChannels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    if (speakPriority is { } sp) c.SpeakPriority = Math.Clamp(sp, 0, 2);
                    if (voiceRate is { } vr) c.VoiceRate = Math.Clamp(vr, -10, 10);
                    if (voiceName is not null) c.VoiceName = voiceName.Length == 0 ? null : voiceName;
                    if (killfeed is { } k) c.Killfeed = k;
                    if (chatIntel is { } ci) c.ChatIntel = ci;
                    if (combatAlerts is { } ca) c.CombatAlerts = ca;
                    if (systemReports is { } sr) c.SystemReports = sr;
                    if (watchers is { } w) c.Watchers = w;
                    if (character is not null) c.Character = character.Length == 0 ? null : character;
                    if (voiceEngine is not null)
                        c.VoiceEngine = voiceEngine.Trim().ToLowerInvariant() is "piper" ? "piper" : "windows";
                    if (piperVoice is not null) c.PiperVoice = piperVoice.Trim();
                    if (chimes is { } ch) c.Chimes = ch;
                    if (volume is { } vol) c.Volume = Math.Clamp(vol, 0.05, 1.0);
                    if (contractWatch is { } cw) c.ContractWatch = cw.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) || cw.Trim().Length == 0 ? null : cw.Trim();
                    if (contractMinDiscount is { } md) c.ContractMinDiscount = Math.Clamp(md, 0, 95);
                    if (contractMaxPrice is { } mp) c.ContractMaxPrice = mp > 0 ? mp : null;
                    if (events is not null)
                        foreach (var pair in events.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var kv = pair.Split('=', 2, StringSplitOptions.TrimEntries);
                            if (kv.Length != 2 || !EventRule.Kinds.Any(k => k.Kind.Equals(kv[0], StringComparison.OrdinalIgnoreCase)))
                                throw new ArgumentException($"'{pair}': use type=mode with a type from {string.Join(", ", EventRule.Kinds.Select(k => k.Kind))}.", nameof(events));
                            if (EventRule.FromMode(kv[1]) is { } rule) c.Events[kv[0].ToLowerInvariant()] = rule;
                            else c.Events.Remove(kv[0].ToLowerInvariant());
                        }
                }),
                _ => throw new ArgumentException("action must be status, alerts, configure, say, test, voices, mute or unmute.", nameof(action))
            };
            return Task.FromResult<object?>(result);
        });

    private static object Test(BoardComputer computer)
    {
        computer.Say("Board computer online. All systems nominal.", 0);
        computer.Say("Intel. Tama, two jumps out.", 1);
        computer.Say("Warning. Warp scramble attempt from hostile frigate.", 2);
        return new { playing = "three sample alerts: info, notable, urgent" };
    }

    private static object Say(BoardComputer computer, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("say needs text.");
        computer.Say(text);
        return new { speaking = text };
    }

    private static object Set(BoardComputer computer, Action<ComputerConfig> change)
    {
        computer.Configure(change);
        return computer.Config;
    }

    [McpServerTool(Name = "eve_session"), Description("The pilot right now and recent play sessions, from the game log the client writes: docked or in space, current system, autopilot, in combat; the running session (bounty ISK and ISK/hour, damage taken and dealt, top attacker, jumps, ore); the last sessions with the pilot's usual ISK/hour; and the undock briefing (training, wallet since yesterday, best-paying solo work).")]
    public static Task<string> Session(
        BoardComputer computer,
        HistoryStore history,
        CharacterDataService me,
        [Description("Optional: character name or ID (needed only when several are logged in)")] string? character = null,
        [Description("How many past sessions (default 10)")] int sessions = 10,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var live = computer.Session;
            var now = DateTime.UtcNow;
            var past = history.Sessions(who.CharacterId).TakeLast(Math.Clamp(sessions, 1, 50)).Reverse().ToList();
            return new
            {
                pilot = live is null ? null : new
                {
                    where = live.State.ToString(),
                    system = live.System,
                    station = live.Station,
                    autopilot = live.Autopilot,
                    in_combat = live.InCombat(now),
                    last_log_line = live.LastLine == default ? (DateTime?)null : live.LastLine
                },
                current_session = live?.Current(now) is { } r ? Describe(r) : null,
                usual_isk_per_hour = history.UsualIskPerHour(who.CharacterId),
                recent_sessions = past.Select(Describe).ToList(),
                briefing = await computer.BriefingAsync(who.CharacterId, ct),
                note = live is null ? "No game log lines seen yet in this run (the game must be running and logging)." : null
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
