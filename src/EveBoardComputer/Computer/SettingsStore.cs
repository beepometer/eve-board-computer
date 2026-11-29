using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>Who is changing settings: decides which keys a patch may touch.</summary>
public enum SettingsScope
{
    /// <summary>The tray window and menu: everything.</summary>
    Tray,
    /// <summary>The phone page: everyday settings only (see <see cref="SettingsStore.WebKeys"/>).</summary>
    Web,
    /// <summary>Claude's eve_computer / eve_redlist (see <see cref="SettingsStore.ClaudeKeys"/>).</summary>
    Claude
}

/// <summary>
/// The one place board-computer settings change. Every change is made on a copy, checked and
/// clamped by <see cref="Normalize"/>, then swapped in whole (copy-on-write): readers always see
/// a complete snapshot, and a change that throws leaves the current settings untouched.
/// Only the engine host (tray or --computer) has a store that writes computer.json; Claude's
/// process sends its changes to the engine host over the engine channel, so the tray always wins.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    private static readonly JsonSerializerOptions FileJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions PatchJson = new() { PropertyNamingPolicy = null };

    private readonly string? _path;
    private readonly ILogger? _logger;
    private readonly object _write = new();
    private volatile ComputerConfig _current;
    private FileSystemWatcher? _watcher;
    private Timer? _reloadDebounce;
    private string? _lastWritten;
    private bool _frozen;

    /// <param name="path">computer.json; null keeps the settings in memory only (tests, demo).</param>
    public SettingsStore(string? path, ILogger? logger = null, bool watch = true)
    {
        _path = path;
        _logger = logger;
        _current = Load();
        if (watch && path is not null)
            Watch();
    }

    /// <summary>The current settings. A snapshot: never change it, use <see cref="Update"/>.</summary>
    public ComputerConfig Current => _current;

    /// <summary>Raised after the settings changed (here, or by hand in the file).</summary>
    public event Action? Changed;

    /// <summary>Change settings: <paramref name="change"/> runs on a copy, which replaces the current settings when it succeeds.</summary>
    public ComputerConfig Update(Action<ComputerConfig> change)
    {
        ComputerConfig next;
        lock (_write)
        {
            next = Clone(_current);
            change(next);
            Normalize(next);
            Save(next);
            _current = next;
        }
        Changed?.Invoke();
        return next;
    }

    /// <summary>
    /// Apply a patch of computer.json property names (plus "_events": {kind: mode}, "_redlistAdd" and
    /// "_redlistRemove": [names]). Keys outside <paramref name="scope"/> are refused. Strict: any refused
    /// key or bad value fails the whole patch (ArgumentException, nothing applied); otherwise those keys are skipped.
    /// </summary>
    public ComputerConfig Apply(JsonObject patch, SettingsScope scope, bool strict)
        => Update(c =>
        {
            var problems = ApplyPatch(c, patch, scope);
            if (strict && problems.Count > 0)
                throw new ArgumentException(string.Join(" ", problems));
        });

    /// <summary>Screenshots: defaults in memory, never saved, the file no longer read.</summary>
    internal void Freeze(ComputerConfig settings)
    {
        lock (_write)
        {
            _frozen = true;
            if (_watcher is not null) _watcher.EnableRaisingEvents = false;
            _current = settings;
        }
    }

    // ---- the rules ----

    /// <summary>What the phone page may change. Anything that runs programs, loads code, sends data
    /// elsewhere or changes access (Piper path, optional modules, push URL, Hue bridge, the web
    /// server itself, voice-command hotkey, followed character) stays in the tray window.</summary>
    public static readonly string[] WebKeys =
    [
        "Enabled", "Killfeed", "ChatIntel", "CombatAlerts", "SystemReports", "Watchers", "DangerBaseline", "ClipboardIntel",
        "Radius", "IntelChannels", "Voice", "Chimes", "DuckEve", "SpeakPriority", "VoiceEngine", "VoiceName", "VoiceRate",
        "Volume", "DuckLevel", "Notifications", "PushIdleMinutes", "ContractWatch", "ContractMinDiscount", "ContractMaxPrice", "ContractJumps",
        "_events"
    ];

    /// <summary>What Claude's tools may change (eve_computer configure/mute, eve_redlist).</summary>
    public static readonly string[] ClaudeKeys =
    [
        "Radius", "IntelChannels", "SpeakPriority", "VoiceRate", "VoiceName", "Killfeed", "ChatIntel", "CombatAlerts",
        "SystemReports", "Watchers", "Character", "VoiceEngine", "PiperVoice", "Chimes", "Volume", "Voice",
        "ContractWatch", "ContractMinDiscount", "ContractMaxPrice", "RedList",
        "_events", "_redlistAdd", "_redlistRemove"
    ];

    private static bool Allowed(string key, SettingsScope scope) => scope switch
    {
        SettingsScope.Web => WebKeys.Contains(key),
        SettingsScope.Claude => ClaudeKeys.Contains(key),
        _ => true
    };

    /// <summary>Apply a patch to <paramref name="c"/> (no clamping); returns what was refused.</summary>
    internal static List<string> ApplyPatch(ComputerConfig c, JsonObject patch, SettingsScope scope)
    {
        var problems = new List<string>();
        foreach (var (key, value) in patch)
        {
            if (!Allowed(key, scope))
            {
                problems.Add($"'{key}' cannot be changed from here.");
                continue;
            }
            try
            {
                switch (key)
                {
                    case "_events":
                        if (value is not JsonObject modes) { problems.Add("_events must be an object of type: mode."); break; }
                        foreach (var (kind, mode) in modes)
                        {
                            var known = EventRule.Kinds.FirstOrDefault(k => k.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)).Kind;
                            var m = mode is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim().ToLowerInvariant() : null;
                            if (known is null || m is null || !(EventRule.Modes.Contains(m) || m is "default" or "info" or "log"))
                            {
                                problems.Add($"'{kind}={mode}': use type=mode with a type from {string.Join(", ", EventRule.Kinds.Select(k => k.Kind))} and a mode from {string.Join(", ", EventRule.Modes)}.");
                                continue;
                            }
                            if (EventRule.FromMode(m) is { } rule) c.Events[known] = rule;
                            else c.Events.Remove(known);
                        }
                        break;
                    case "_redlistAdd":
                        c.RedList = c.RedList.Concat(value.Deserialize<List<string>>(PatchJson) ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        break;
                    case "_redlistRemove":
                        var remove = value.Deserialize<List<string>>(PatchJson) ?? [];
                        c.RedList = c.RedList.Where(r => !remove.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
                        break;
                    default:
                        if (typeof(ComputerConfig).GetProperty(key) is not { CanWrite: true } prop)
                        {
                            problems.Add($"'{key}' is not a setting.");
                            break;
                        }
                        prop.SetValue(c, value.Deserialize(prop.PropertyType, PatchJson));
                        break;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NotSupportedException or ArgumentException)
            {
                problems.Add($"'{key}': wrong kind of value.");
            }
        }
        return problems;
    }

    /// <summary>Keep every number in its range and every choice to the known ones (all paths go through here).</summary>
    public static void Normalize(ComputerConfig c)
    {
        c.Radius = Math.Clamp(c.Radius, 0, 30);
        c.SpeakPriority = Math.Clamp(c.SpeakPriority, 0, 2);
        c.VoiceRate = Math.Clamp(c.VoiceRate, -10, 10);
        c.Volume = double.IsFinite(c.Volume) ? Math.Clamp(c.Volume, 0.05, 1) : 0.8;
        c.DuckLevel = double.IsFinite(c.DuckLevel) ? Math.Clamp(c.DuckLevel, 0, 1) : 0.35;
        c.PushIdleMinutes = Math.Clamp(c.PushIdleMinutes, 0, 120);
        c.ContractMinDiscount = double.IsFinite(c.ContractMinDiscount) ? Math.Clamp(c.ContractMinDiscount, 0, 95) : 15;
        if (c.ContractMaxPrice is { } mp && !(mp > 0 && double.IsFinite(mp))) c.ContractMaxPrice = null;
        c.ContractJumps = Math.Clamp(c.ContractJumps, 0, 30);
        c.WebUiPort = Math.Clamp(c.WebUiPort, 1024, 65535);
        c.VoiceEngine = c.VoiceEngine?.Trim().ToLowerInvariant() is "piper" ? "piper" : "windows";
        c.PiperVoice = string.IsNullOrWhiteSpace(c.PiperVoice) ? new ComputerConfig().PiperVoice : c.PiperVoice.Trim();
        c.VoiceName = Blank(c.VoiceName);
        c.Character = Blank(c.Character);
        c.ContractWatch = Blank(c.ContractWatch) is { } cw && !cw.Equals("none", StringComparison.OrdinalIgnoreCase) ? cw : null;
        c.IntelChannels = (c.IntelChannels ?? []).Select(s => s?.Trim() ?? "").Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
        c.RedList = (c.RedList ?? []).Select(s => s?.Trim() ?? "").Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        c.HueGroup = Blank(c.HueGroup) ?? "0";
        if (string.IsNullOrWhiteSpace(c.VoiceCommandHotkey)) c.VoiceCommandHotkey = new ComputerConfig().VoiceCommandHotkey;
        // Loaded or patched dictionaries come back case-sensitive: settings keys never are
        c.Events = new Dictionary<string, EventRule>((c.Events ?? []).Where(kv => kv.Value is not null), StringComparer.OrdinalIgnoreCase);
        c.ApprovedModules = new Dictionary<string, string>(c.ApprovedModules ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Settings safe to show in tool output and over the engine channel: secrets and approval hashes hidden.</summary>
    public static ComputerConfig Redacted(ComputerConfig c)
    {
        var r = Clone(c);
        r.PushUrl = c.PushUrl is { Length: > 0 } ? "(set)" : null;
        r.HueKey = c.HueKey is { Length: > 0 } ? "(set)" : null;
        r.ApprovedModules = c.ApprovedModules.ToDictionary(kv => kv.Key, _ => "(approved)", StringComparer.OrdinalIgnoreCase);
        return r;
    }

    internal static ComputerConfig Clone(ComputerConfig c)
    {
        var copy = JsonSerializer.Deserialize<ComputerConfig>(JsonSerializer.Serialize(c, PatchJson), PatchJson) ?? new ComputerConfig();
        Normalize(copy);
        return copy;
    }

    // ---- the file (engine host only) ----

    private ComputerConfig Load()
    {
        var c = new ComputerConfig();
        try
        {
            if (_path is not null && File.Exists(_path))
                c = JsonSerializer.Deserialize<ComputerConfig>(File.ReadAllText(_path)) ?? c;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogWarning(ex, "Board computer config unreadable; using defaults");
        }
        Normalize(c);
        return c;
    }

    private void Save(ComputerConfig c)
    {
        if (_path is null || _frozen) return;
        var json = JsonSerializer.Serialize(c, FileJson);
        _lastWritten = json;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Write-then-rename so a reader never sees half a file
        var tmp = $"{_path}.{Environment.ProcessId}.tmp";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.WriteAllText(tmp, json);
                File.Move(tmp, _path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 3)
                {
                    // Keep the setting in memory; the next change saves again
                    _logger?.LogWarning(ex, "Settings not saved");
                    return;
                }
                Thread.Sleep(100 * attempt);
            }
        }
    }

    /// <summary>Hand edits of computer.json apply without a restart.</summary>
    private void Watch()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(dir);
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(_path!))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            void OnChange(object? _, FileSystemEventArgs __) =>
                (_reloadDebounce ??= new Timer(_ => Reload())).Change(300, Timeout.Infinite);
            _watcher.Changed += OnChange;
            _watcher.Created += OnChange;
            _watcher.Renamed += (s, e) => OnChange(s, e);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            _logger?.LogWarning(ex, "Cannot watch the config file; hand edits apply after restart");
        }
    }

    internal void Reload()
    {
        if (_path is null) return;
        string text;
        try { text = File.ReadAllText(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // mid-rename: the next event retries
        lock (_write)
        {
            if (_frozen || text == _lastWritten) return; // our own write
            ComputerConfig next;
            try { next = JsonSerializer.Deserialize<ComputerConfig>(text) ?? _current; }
            catch (JsonException) { return; }
            Normalize(next);
            _lastWritten = text;
            _current = next;
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _reloadDebounce?.Dispose();
    }
}
