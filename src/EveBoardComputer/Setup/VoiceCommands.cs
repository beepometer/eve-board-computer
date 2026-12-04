#if WINDOWS
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using Avalonia.Input;
using Avalonia.Win32.Input;
using EveBoardComputer.Desktop;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Setup;

/// <summary>
/// Opt-in voice commands: press the hotkey (it goes to this app, never to EVE), say a short
/// command, the board computer answers. Recognition is Windows' offline recognizer with a fixed
/// grammar of known phrases, so it is fast, private and never mishears free text as an order.
/// Nothing here acts in the game: the commands only ask the computer for information or mute it.
/// </summary>
internal sealed class VoiceCommands : IVoiceCommands
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0xEBC1;
    private readonly WindowsMessageWindow _window;
    private readonly BoardComputer _computer;
    private readonly IServiceProvider _services;
    private SpeechRecognitionEngine? _engine;
    private bool _listening;
    private volatile bool _disposed;
    private string? _hotkey;

    /// <summary>Spoken phrase → command.</summary>
    internal static readonly Dictionary<string, string> Phrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["status"] = "status", ["status report"] = "status", ["report"] = "status", ["where am I"] = "status",
        ["repeat"] = "repeat", ["say again"] = "repeat", ["repeat that"] = "repeat",
        ["mute"] = "mute", ["silence"] = "mute", ["quiet"] = "mute", ["mute for ten minutes"] = "mute",
        ["unmute"] = "unmute", ["resume"] = "unmute",
        ["session"] = "session", ["how am I doing"] = "session", ["session report"] = "session", ["isk this session"] = "session",
        ["briefing"] = "briefing", ["brief me"] = "briefing",
        ["danger"] = "danger", ["is it safe"] = "danger", ["threat level"] = "danger",
        ["what should I do"] = "work", ["opportunities"] = "work", ["best work"] = "work",
        ["time"] = "time", ["eve time"] = "time",
        ["threats"] = "threats", ["any camps"] = "threats", ["any gangs"] = "threats", ["who is around"] = "threats",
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
        _window = new((message, param, _) =>
        {
            if (message == WmHotkey && param == HotkeyId) Listen();
        });
        Rebind();
    }

    /// <summary>Register (or drop) the hotkey to match the settings.</summary>
    public void Rebind()
    {
        var c = _computer.Config;
        if (_window.Handle == IntPtr.Zero || _hotkey == c.VoiceCommandHotkey) return;
        UnregisterHotKey(_window.Handle, HotkeyId);
        _hotkey = c.VoiceCommandHotkey;
        if (ParseHotkey(_hotkey) is not { } hk)
        {
            _computer.Announce(1, "status", "Invalid push-to-talk hotkey.");
            return;
        }
        if (!RegisterHotKey(_window.Handle, HotkeyId, hk.Modifiers | 0x4000 /* MOD_NOREPEAT */, hk.Key))
            _computer.Announce(1, "status", $"{_hotkey} is in use. Choose another shortcut.");
    }

    private void Listen()
    {
        if (_disposed || !_computer.Config.VoiceCommands || _listening) return;
        try
        {
            _engine ??= CreateEngine();
        }
        catch (MicrophoneUnavailableException ex)
        {
            _computer.Announce(1, "status", ex.Message);
            return;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PlatformNotSupportedException)
        {
            _computer.Announce(1, "status", "Install English speech recognition in Windows Settings → Time & language → Speech.");
            return;
        }
        _listening = true;
        try { _engine.RecognizeAsync(RecognizeMode.Single); }
        catch (InvalidOperationException) { _listening = false; }
    }

    private SpeechRecognitionEngine CreateEngine()
    {
        var culture = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en")
                      ?? throw new InvalidOperationException("No English recognizer.");
        return ConfigureRecognizer(new SpeechRecognitionEngine(culture), engine =>
        {
            var phrases = new GrammarBuilder { Culture = culture.Culture };
            phrases.Append(new GrammarBuilder("computer"), 0, 1); // "computer, status" or just "status"
            phrases.Append(new Choices([.. Phrases.Keys]));
            engine.LoadGrammar(new Grammar(phrases));
            engine.InitialSilenceTimeout = TimeSpan.FromSeconds(4);
            engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(500);
            engine.RecognizeCompleted += (_, e) =>
            {
                _listening = false;
                if (e.Result is { Confidence: >= 0.55f } r)
                    Run(Command(r.Text));
            };
        }, static engine => engine.SetInputToDefaultAudioDevice());
    }

    internal static T ConfigureRecognizer<T>(T engine, Action<T> configure, Action<T> connectAudio) where T : IDisposable
    {
        try
        {
            configure(engine);
            try { connectAudio(engine); }
            catch (InvalidOperationException ex) { throw new MicrophoneUnavailableException(ex); }
            return engine;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    internal sealed class MicrophoneUnavailableException(InvalidOperationException cause)
        : InvalidOperationException("No microphone available.", cause);

    /// <summary>Recognised text → command key (strips the optional "computer").</summary>
    internal static string? Command(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("computer", StringComparison.OrdinalIgnoreCase)) t = t[8..].TrimStart(' ', ',');
        return Phrases.GetValueOrDefault(t);
    }

    private void Run(string? command)
    {
        if (command is null || _disposed || !_computer.Config.VoiceCommands) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await ReplyAsync(command);
                if (reply is not null && !_disposed && _computer.Config.Voice)
                    _computer.Say(reply, 2);
            }
            catch (ToolUserException)
            {
                // Push-to-talk can run without speech output.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _computer.Announce(0, "status", "Command failed.");
                System.Diagnostics.Debug.WriteLine(ex);
            }
        });
    }

    private async Task<string?> ReplyAsync(string command)
    {
        var now = DateTime.UtcNow;
        var session = _computer.Session;
        if (command.Split(':') is [var layer and ("armor" or "shield"), var pct])
        {
            var f = double.Parse(pct, System.Globalization.CultureInfo.InvariantCulture) / 100;
            if (layer == "armor") _computer.FightAnchor(null, f, null, $"Armor set to {pct}%");
            else _computer.FightAnchor(f, null, null, $"Shield set to {pct}%");
            return "Copy.";
        }
        switch (command)
        {
            case "threats":
                return _computer.ThreatSpoken();
            case "status":
            {
                var s = _computer.Summary;
                var where = session?.State == PilotSession.Where.Docked ? $"docked{(session.Station is { } st ? $" at {st}" : "")}"
                    : s.System ?? session?.System ?? "location unknown";
                var run = session?.Current(now) is { BountyIsk: > 0 } r ? $" {PilotSession.Millions(r.BountyIsk)} in bounties this session." : "";
                return $"{s.Character ?? "No pilot"}, {where}.{run}";
            }
            case "repeat":
                return _computer.Recent(20).LastOrDefault(a => a.Priority >= 1 && a.Kind != "say")?.Text ?? "Nothing to repeat.";
            case "mute":
                _computer.MuteSpeechFor(TimeSpan.FromMinutes(10));
                return null;
            case "unmute":
                _computer.ResumeSpeech();
                return "Speech resumed.";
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
                var universe = _services.GetRequiredService<UniverseService>();
                return await DangerReplyAsync(system, id, now.Hour, DangerBaseline.Load(),
                    () => universe.GetSystemKillsPageAsync(CancellationToken.None));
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

    internal static async Task<string> DangerReplyAsync(string system, long id, int hour, DangerBaseline? baseline,
        Func<Task<EsiPage<List<SystemKills>>>> read)
    {
        var activity = await UniverseService.ActivityAsync(read, k => k.SystemId, CancellationToken.None);
        if (activity is null) return $"{system}: activity unavailable.";
        var kills = activity.GetValueOrDefault(id)?.ShipKills ?? 0;
        var judgement = baseline is null ? "" : $", {baseline.Compare(id, kills, hour) ?? "normal for the hour"}";
        return $"{system}: {kills} ship {(kills == 1 ? "kill" : "kills")} in the last hour{judgement}.";
    }

    internal static (uint Modifiers, uint Key)? ParseHotkey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        uint mods = 0;
        uint? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= 0x2; break;
                case "alt": mods |= 0x1; break;
                case "shift": mods |= 0x4; break;
                case "win": mods |= 0x8; break;
                default:
                    if (key is not null) return null;
                    if (part.Length == 1 && char.IsAsciiDigit(part[0]))
                        key = part[0];
                    else if (!char.IsAsciiLetter(part[0]) || part.Contains(',') || !Enum.TryParse<Key>(part, true, out var k)
                        || !Enum.IsDefined(k)) return null;
                    else
                    {
                        var vk = KeyInterop.VirtualKeyFromKey(k);
                        if (vk is <= 6 or > 255 or 0x10 or 0x11 or 0x12 or 0x5b or 0x5c or (>= 0xa0 and <= 0xa5)) return null;
                        key = (uint)vk;
                    }
                    break;
            }
        }
        return key is { } kk && mods != 0 ? (mods, (uint)kk) : null;
    }

    public void Dispose()
    {
        _disposed = true;
        _engine?.Dispose();
        if (_window.Handle != IntPtr.Zero)
        {
            UnregisterHotKey(_window.Handle, HotkeyId);
            _window.Dispose();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
#endif
