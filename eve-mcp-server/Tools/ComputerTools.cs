using System.ComponentModel;
using eve_mcp_server.Computer;
using ModelContextProtocol.Server;

namespace eve_mcp_server.Tools;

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
        [Description("configure: always-on-top overlay on/off (EVE windowed/borderless)")] bool? overlay = null,
        [Description("configure: overlay corner top-left|top-right|bottom-left|bottom-right")] string? overlayCorner = null,
        [Description("configure: overlay opacity 0.3-1.0")] double? overlayOpacity = null)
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
                    if (overlay is { } ov) c.Overlay = ov;
                    if (overlayCorner is not null && overlayCorner.Trim().ToLowerInvariant() is "top-left" or "top-right" or "bottom-left" or "bottom-right")
                        c.OverlayCorner = overlayCorner.Trim().ToLowerInvariant();
                    if (overlayOpacity is { } op) c.OverlayOpacity = Math.Clamp(op, 0.3, 1.0);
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
}
