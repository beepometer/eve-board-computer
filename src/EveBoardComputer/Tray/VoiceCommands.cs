using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

/// <summary>
/// Opt-in voice commands: press the hotkey (it goes to this app, never to EVE), say a short
/// command, the board computer answers. Recognition is Windows' offline recognizer with a fixed
/// grammar of known phrases, so it is fast, private and never mishears free text as an order.
/// Nothing here acts in the game: the commands only ask the computer for information or mute it.
/// </summary>
internal sealed class VoiceCommands : NativeWindow, IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0xEBC1;
    private readonly BoardComputer _computer;
    private readonly IServiceProvider _services;
    private SpeechRecognitionEngine? _engine;
    private bool _listening;
    private System.Threading.Timer? _unmute;

    /// <summary>Spoken phrase → command.</summary>
    internal static readonly Dictionary<string, string> Phrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["status"] = "status", ["status report"] = "status", ["report"] = "status", ["where am I"] = "status",
        ["repeat"] = "repeat", ["say again"] = "repeat", ["repeat that"] = "repeat",
        ["mute"] = "mute", ["silence"] = "mute", ["quiet"] = "mute", ["mute for ten minutes"] = "mute",
        ["unmute"] = "unmute", ["voice on"] = "unmute", ["resume"] = "unmute",
        ["session"] = "session", ["how am I doing"] = "session", ["session report"] = "session", ["isk this session"] = "session",
        ["briefing"] = "briefing", ["brief me"] = "briefing",
        ["danger"] = "danger", ["is it safe"] = "danger", ["threat level"] = "danger",
        ["what should I do"] = "work", ["opportunities"] = "work", ["best work"] = "work",
        ["time"] = "time", ["eve time"] = "time",
        // Fight (flight assistant): the pilot as a sensor, and quick questions
        ["why"] = "why", ["why is that"] = "why",
        ["threats"] = "threats", ["any camps"] = "threats", ["any gangs"] = "threats", ["who is around"] = "threats",
        ["stay or go"] = "stay", ["can I stay"] = "stay", ["should I leave"] = "stay",
        ["who's on me"] = "who", ["who is on me"] = "who", ["who is shooting me"] = "who",
        ["rep on"] = "rep:on", ["repairer on"] = "rep:on", ["rep off"] = "rep:off", ["repairer off"] = "rep:off",
        ["armor full"] = "armor:100", ["shield full"] = "shield:100", ["shields full"] = "shield:100",
        ["armor empty"] = "armor:0", ["shield empty"] = "shield:0", ["shields down"] = "shield:0",
    };

    private static readonly string[] Tens = ["ten", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    static VoiceCommands()
    {
        // "armor sixty", "shield forty": the pilot reads the HUD out loud and pins the estimate
        for (var i = 0; i < Tens.Length; i++)
        {
            Phrases[$"armor {Tens[i]}"] = $"armor:{(i + 1) * 10}";
            Phrases[$"shield {Tens[i]}"] = $"shield:{(i + 1) * 10}";
            Phrases[$"shields {Tens[i]}"] = $"shield:{(i + 1) * 10}";
        }
    }

    public VoiceCommands(IServiceProvider services)
    {
        _services = services;
        _computer = services.GetRequiredService<BoardComputer>();
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
        _computer.ConfigChanged += Rebind;
        Rebind();
    }

    /// <summary>Register (or drop) the hotkey to match the settings.</summary>
    private void Rebind()
    {
        if (Handle == IntPtr.Zero) return;
        if (InvokeRequiredOffThread()) return;
        UnregisterHotKey(Handle, HotkeyId);
        var c = _computer.Config;
        if (!c.VoiceCommands) return;
        if (ParseHotkey(c.VoiceCommandHotkey) is not { } hk)
            return;
        if (!RegisterHotKey(Handle, HotkeyId, hk.Modifiers | 0x4000 /* MOD_NOREPEAT */, hk.Key))
            _computer.Announce(1, "status", $"Voice commands: the hotkey {c.VoiceCommandHotkey} is taken by another program. Pick another one in the window.");
    }

    // ConfigChanged can fire from another thread: hop to the UI thread
    private bool InvokeRequiredOffThread()
    {
        if (SynchronizationContext.Current is WindowsFormsSynchronizationContext) return false;
        _ui?.Post(_ => Rebind(), null);
        return true;
    }

    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && (int)m.WParam == HotkeyId)
            Listen();
        base.WndProc(ref m);
    }

    private void Listen()
    {
        if (_listening) return;
        try
        {
            _engine ??= CreateEngine();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PlatformNotSupportedException)
        {
            _computer.Announce(1, "status", "Voice commands need an English Windows speech recognizer (Settings → Time & language → Speech).");
            return;
        }
        _listening = true;
        System.Media.SystemSounds.Asterisk.Play(); // "listening"
        try { _engine.RecognizeAsync(RecognizeMode.Single); }
        catch (InvalidOperationException) { _listening = false; }
    }

    private SpeechRecognitionEngine CreateEngine()
    {
        var culture = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en")
                      ?? throw new InvalidOperationException("No English recognizer.");
        var engine = new SpeechRecognitionEngine(culture);
        var phrases = new GrammarBuilder { Culture = culture.Culture };
        phrases.Append(new GrammarBuilder("computer"), 0, 1); // "computer, status" or just "status"
        phrases.Append(new Choices([.. Phrases.Keys]));
        engine.LoadGrammar(new Grammar(phrases));
        engine.SetInputToDefaultAudioDevice();
        engine.InitialSilenceTimeout = TimeSpan.FromSeconds(4);
        engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(500);
        engine.RecognizeCompleted += (_, e) =>
        {
            _listening = false;
            if (e.Result is { Confidence: >= 0.55f } r)
                Run(Command(r.Text));
        };
        return engine;
    }

    /// <summary>Recognised text → command key (strips the optional "computer").</summary>
    internal static string? Command(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("computer", StringComparison.OrdinalIgnoreCase)) t = t[8..].TrimStart(' ', ',');
        return Phrases.GetValueOrDefault(t);
    }

    private void Run(string? command)
    {
        if (command is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await ReplyAsync(command);
                if (reply is not null) _computer.Say(reply, 2);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _computer.Say("Sorry, that didn't work.", 2);
                System.Diagnostics.Debug.WriteLine(ex);
            }
        });
    }

    private async Task<string?> ReplyAsync(string command)
    {
        var now = DateTime.UtcNow;
        var session = _computer.Session;
        var fight = _computer.FightNow(); // one consistent copy for the whole answer
        if (command.Split(':') is [var layer and ("armor" or "shield"), var pct])
        {
            var f = double.Parse(pct, System.Globalization.CultureInfo.InvariantCulture) / 100;
            if (layer == "armor") _computer.FightAnchor(null, f, null, "pilot said armor " + pct);
            else _computer.FightAnchor(f, null, null, "pilot said shield " + pct);
            return "Copy.";
        }
        switch (command)
        {
            case "rep:on":
                _computer.FightRepairer(true);
                return "Copy. Repairer on.";
            case "rep:off":
                _computer.FightRepairer(false);
                return "Copy. Repairer off.";
            case "threats":
                return _computer.ThreatSpoken();
            case "why":
                return fight.Why ?? "Nothing to explain yet.";
            case "stay":
            {
                if (!fight.Active) return "No fight.";
                var ttl = fight.TimeToHull;
                return fight.Verdict switch
                {
                    FightState.Verdict.Tackled => "You are tackled. Kill the tackler.",
                    FightState.Verdict.Leave => "Go. Warp out now.",
                    FightState.Verdict.Thinning => $"Go soon. About {ttl:0} seconds of tank.",
                    _ => ttl is { } t ? $"Stay. About {t:0} seconds of tank, probably." : "Stay. Holding."
                };
            }
            case "who":
            {
                var on = fight.Attackers;
                if (on.Count == 0) return "Nobody is shooting you.";
                var tackle = fight.Tackles.Select(t => t.Kind).Distinct().ToList();
                var top = on[0];
                return $"{(fight.OnYou > on.Count ? "About " : "")}{fight.OnYou}. Most damage from {top.Ship ?? fight.Label(top)}." + (tackle.Count > 0 ? $" Tackle: {string.Join(", ", tackle)}." : "");
            }
            case "status" when fight.Active:
                return fight.Spoken;
            case "status":
            {
                var s = _computer.Summary;
                var where = session?.State == PilotSession.Where.Docked ? $"docked{(session.Station is { } st ? $" at {st}" : "")}"
                    : s.System ?? session?.System ?? "location unknown";
                var combat = session?.InCombat(now) == true ? " In combat." : "";
                var run = session?.Current(now) is { BountyIsk: > 0 } r ? $" {PilotSession.Millions(r.BountyIsk)} in bounties this session." : "";
                return $"{s.Character ?? "No pilot"}, {where}.{combat}{run}";
            }
            case "repeat":
                return _computer.Recent(20).LastOrDefault(a => a.Priority >= 1 && a.Kind != "say")?.Text ?? "Nothing to repeat.";
            case "mute":
                _computer.Configure(c => c.Voice = false);
                _unmute?.Dispose();
                _unmute = new System.Threading.Timer(_ =>
                {
                    try { _computer.Configure(c => c.Voice = true); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                }, null, TimeSpan.FromMinutes(10), Timeout.InfiniteTimeSpan);
                System.Media.SystemSounds.Hand.Play();
                return null; // muted: nothing to say
            case "unmute":
                _unmute?.Dispose();
                _computer.Configure(c => c.Voice = true);
                return "Voice on.";
            case "session":
                if (session?.Current(now) is not { } cur) return "No session running.";
                return PilotSession.Speak(cur, null).Replace("Session report. ", "So far: ");
            case "briefing":
                var lines = await _computer.BriefingAsync(null, CancellationToken.None);
                return lines.Count == 0 ? "Nothing to report." : string.Join(" ", lines);
            case "danger":
            {
                var system = _computer.Summary.System ?? session?.System;
                if (system is null) return "I don't know where you are.";
                var sde = await _services.GetRequiredService<SdeService>().GetAsync();
                if (!sde.SystemByName.TryGetValue(system, out var id)) return $"{system}: no data.";
                var live = (await _services.GetRequiredService<Services.UniverseService>().GetSystemKillsAsync() ?? []).FirstOrDefault(k => k.SystemId == id);
                var kills = live?.ShipKills ?? 0;
                var judgement = DangerBaseline.Load()?.Compare(id, kills, now.Hour);
                return $"{system}: {kills} ship {(kills == 1 ? "kill" : "kills")} in the last hour{(judgement is null ? ", normal for the hour" : $", {judgement}")}.";
            }
            case "work":
                var brief = await _computer.BriefingAsync(null, CancellationToken.None);
                return brief.FirstOrDefault(l => l.StartsWith("Best paying", StringComparison.Ordinal)) ?? "No standout work right now.";
            case "time":
                return $"EVE time {now:HH:mm}.";
            default:
                return null;
        }
    }

    internal static (uint Modifiers, uint Key)? ParseHotkey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        uint mods = 0;
        Keys? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= 0x2; break;
                case "alt": mods |= 0x1; break;
                case "shift": mods |= 0x4; break;
                case "win": mods |= 0x8; break;
                default:
                    if (Enum.TryParse<Keys>(part, true, out var k)) key = k;
                    else return null;
                    break;
            }
        }
        return key is { } kk && mods != 0 ? (mods, (uint)kk) : null;
    }

    public void Dispose()
    {
        _computer.ConfigChanged -= Rebind;
        _unmute?.Dispose();
        _engine?.Dispose();
        if (Handle != IntPtr.Zero)
        {
            UnregisterHotKey(Handle, HotkeyId);
            DestroyHandle();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
