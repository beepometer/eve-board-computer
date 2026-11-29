using System.Security.Cryptography;
using System.Text;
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

    /// <summary>Next to computer.json: the settings that are secrets or grant trust (<see cref="PrivateKeys"/>).</summary>
    public const string PrivateFileName = "computer-private.json";

    /// <summary>
    /// Settings kept out of computer.json (which is shared in bug reports and hand-edited): the push URL and
    /// the Hue bridge and key are secrets, module approvals decide what code runs. Same names in both files.
    /// </summary>
    public static readonly string[] PrivateKeys = ["PushUrl", "HueBridge", "HueKey", "ApprovedModules"];

    private readonly string? _path;
    private readonly string? _privatePath;
    private readonly string? _pendingPath;
    private readonly ILogger? _logger;
    private readonly object _write = new();
    private readonly bool _engineOwned;
    private volatile ComputerConfig _current;
    private FileSystemWatcher? _watcher;
    private Timer? _reloadDebounce;
    private string? _lastWritten;
    private string? _lastWrittenPrivate;
    private volatile bool _frozen;
    private bool _disposed;

    internal EngineOwnership Ownership { get; } = new();

    /// <param name="path">computer.json (<see cref="PrivateFileName"/> lives next to it); null keeps the settings in memory only (tests, demo).</param>
    public SettingsStore(string? path, ILogger? logger = null, bool watch = true, bool engineOwned = false)
    {
        _path = path is null ? null : Path.GetFullPath(path);
        _privatePath = _path is null ? null : Path.Combine(Path.GetDirectoryName(_path)!, PrivateFileName);
        _pendingPath = _path is null ? null : _path + ".pending";
        _logger = logger;
        _engineOwned = engineOwned;
        _current = Load(canRecover: !engineOwned);
        if (watch && path is not null)
            Watch();
    }

    /// <summary>The file holding <see cref="PrivateKeys"/>, or null for an in-memory store.</summary>
    public string? PrivatePath => _privatePath;

    /// <summary>The current settings. A snapshot: never change it, use <see cref="Update"/>.</summary>
    public ComputerConfig Current => _current;

    /// <summary>Raised after the settings changed (here, or by hand in the file).</summary>
    public event Action? Changed;

    /// <summary>Change settings: <paramref name="change"/> runs on a copy, which replaces the current settings when it succeeds.</summary>
    public ComputerConfig Update(Action<ComputerConfig> change)
    {
        using var owner = _engineOwned && !_frozen ? Ownership.TryEnter() ?? throw new EngineInactiveException() : null;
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

    internal void LoadForOwner()
    {
        lock (_write)
        {
            if (_frozen || _disposed) return;
            _lastWritten = _lastWrittenPrivate = null;
            _current = Load(canRecover: true);
        }
    }

    internal bool TryStartEngineWork(Func<CancellationToken, Task> work, ILogger logger)
        => Ownership.TryStart(work, logger, withoutOwnership: !_engineOwned || _frozen);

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
        "Enabled", "Killfeed", "ChatIntel", "CombatAlerts", "SystemReports", "Watchers", "DangerBaseline",
        "Radius", "IntelChannels", "Notifications", "PushIdleMinutes", "ContractWatch", "ContractMinDiscount", "ContractMaxPrice", "ContractJumps",
        "_events"
    ];

    /// <summary>What Claude's tools may change (eve_computer configure/mute, eve_redlist).</summary>
    public static readonly string[] ClaudeKeys =
    [
        "Radius", "IntelChannels", "SpeakPriority", "VoiceRate", "VoiceName", "Killfeed", "ChatIntel", "CombatAlerts",
        "SystemReports", "Watchers", "Character", "VoiceEngine", "PiperVoice", "Chimes", "Volume", "Voice",
        "ContractWatch", "ContractMinDiscount", "ContractMaxPrice", "RedList", "ReactionSeconds",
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
                        if (DuplicateKey(modes.Select(kv => kv.Key)) is { } duplicate)
                        {
                            problems.Add($"Duplicate event setting '{duplicate}'.");
                            break;
                        }
                        foreach (var (kind, mode) in modes)
                        {
                            var known = EventRule.Kinds.FirstOrDefault(k => k.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)).Kind;
                            var m = mode is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim().ToLowerInvariant() : null;
                            if (scope == SettingsScope.Web && known == "instructor")
                            {
                                problems.Add($"'{kind}' cannot be changed from here.");
                                continue;
                            }
                            if (known is null || m is null || !EventRule.Modes.Contains(m))
                            {
                                problems.Add($"'{kind}={mode}': use type=mode with a type from {string.Join(", ", EventRule.Kinds.Select(k => k.Kind))} and a mode from {string.Join(", ", EventRule.Modes)}.");
                                continue;
                            }
                            var speak = c.Events.GetValueOrDefault(known)?.Speak ?? true;
                            if (EventRule.FromMode(m, speak) is { } rule) c.Events[known] = rule;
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
        if (c.ReactionSeconds is { } rs) c.ReactionSeconds = double.IsFinite(rs) ? Math.Clamp(rs, 0.5, 20) : null;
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
        if (DuplicateKey(c.Events?.Keys ?? Enumerable.Empty<string>()) is { } duplicate)
            throw new ArgumentException($"Duplicate event setting '{duplicate}'.");
        if (DuplicateKey(c.ApprovedModules?.Keys ?? Enumerable.Empty<string>()) is { } module)
            throw new ArgumentException($"Duplicate module approval '{module}'.");

        // Loaded or patched dictionaries come back case-sensitive: settings keys never are
        c.Events = new Dictionary<string, EventRule>((c.Events ?? []).Where(kv => kv.Value is not null), StringComparer.OrdinalIgnoreCase);
        foreach (var rule in c.Events.Values)
            if (rule.Priority is not (1 or 2)) rule.Priority = null;
        c.ApprovedModules = new Dictionary<string, string>(c.ApprovedModules ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private static string? DuplicateKey(IEnumerable<string> keys)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return keys.FirstOrDefault(key => !seen.Add(key));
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

    /// <summary>What <see cref="PrivateFileName"/> holds (the same names as in <see cref="ComputerConfig"/>).</summary>
    private sealed class PrivateSettings
    {
        public string? PushUrl { get; set; }
        public string? HueBridge { get; set; }
        public string? HueKey { get; set; }
        public Dictionary<string, string>? ApprovedModules { get; set; }
    }

    private sealed record PendingSave(string? PreviousPublic, string PrivateHash);

    private static string? ReadText(string? path)
    {
        if (path is null) return null;
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private ComputerConfig Load(bool canRecover)
    {
        try
        {
            return TryReadSettings(canRecover, out var main, out var secret)
                ? Parse(main, secret) : new ComputerConfig();
        }
        catch (Exception ex) when (IsConfigError(ex))
        {
            _logger?.LogWarning(ex, "Settings rejected at startup; using defaults. Fix the settings files to reload them");
            return new ComputerConfig();
        }
    }

    private bool TryReadSettings(bool canRecover, out string? main, out string? secret)
    {
        main = secret = null;
        if (canRecover)
            RecoverSave();
        else if (File.Exists(_pendingPath))
            return false;

        main = ReadText(_path);
        secret = ReadText(_privatePath);
        // The owner can start or finish a save while a passive engine is reading.
        return canRecover || (!File.Exists(_pendingPath) && main == ReadText(_path));
    }

    private static ComputerConfig Parse(string? main, string? secret)
    {
        var c = new ComputerConfig();
        if (main is not null)
        {
            using var doc = JsonDocument.Parse(main);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("computer.json must contain an object.");
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.NameEquals("Events") && property.Value.ValueKind == JsonValueKind.Object
                    && DuplicateKey(property.Value.EnumerateObject().Select(e => e.Name)) is { } duplicate)
                    throw new JsonException($"Duplicate event setting '{duplicate}'.");
            }
            c = doc.RootElement.Deserialize<ComputerConfig>()!;
        }
        var p = secret is null ? null : (JsonSerializer.Deserialize<PrivateSettings>(secret)
            ?? throw new JsonException($"{PrivateFileName} must contain an object."));
        c.PushUrl = p?.PushUrl;
        c.HueBridge = p?.HueBridge;
        c.HueKey = p?.HueKey;
        c.ApprovedModules = p?.ApprovedModules ?? [];
        Normalize(c);
        return c;
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException;
    private static bool IsConfigError(Exception ex) => IsFileError(ex) || ex is JsonException or ArgumentException;

    private void Save(ComputerConfig c)
    {
        if (_path is null || _privatePath is null || _pendingPath is null || _frozen) return;
        try
        {
            RecoverSave();
            var main = JsonSerializer.SerializeToNode(c, FileJson)!.AsObject();
            foreach (var key in PrivateKeys)
                main.Remove(key);
            var json = main.ToJsonString(FileJson);
            var secret = JsonSerializer.Serialize(new PrivateSettings
            {
                PushUrl = c.PushUrl, HueBridge = c.HueBridge, HueKey = c.HueKey, ApprovedModules = c.ApprovedModules
            }, FileJson);
            var previous = ReadText(_path);
            var writePublic = previous != json;
            var writePrivate = ReadText(_privatePath) != secret;
            if (writePublic && writePrivate)
                SaveBoth(_path, _privatePath, _pendingPath, previous, json, secret);
            else if (writePublic)
                WriteFile(_path, json);
            else if (writePrivate)
                WriteFile(_privatePath, secret);

            _lastWritten = json;
            _lastWrittenPrivate = secret;
        }
        catch (Exception ex) when (IsConfigError(ex))
        {
            _logger?.LogWarning(ex, "Settings could not be saved");
            throw new IOException("Settings could not be saved. Check both settings files and try again.", ex);
        }
    }

    // Write the public file first. The private write is the commit point; until then the journal
    // lets us restore the public file even if the process exits before it can roll back.
    private void SaveBoth(string path, string privatePath, string pendingPath, string? previous, string json, string secret)
    {
        WriteFile(pendingPath, JsonSerializer.Serialize(new PendingSave(previous, Hash(secret))));
        var publicWritten = false;
        try
        {
            WriteFile(path, json);
            publicWritten = true;
            WriteFile(privatePath, secret);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            if (publicWritten) RestorePublic(path, previous);
            DeleteJournal(pendingPath);
            throw;
        }
        DeleteJournal(pendingPath);
    }

    private void RecoverSave()
    {
        if (_path is null || _pendingPath is null || ReadText(_pendingPath) is not { } journal)
            return;
        var pending = JsonSerializer.Deserialize<PendingSave>(journal) ?? throw new JsonException("Invalid settings journal.");
        var secret = ReadText(_privatePath);
        if (secret is null || Hash(secret) != pending.PrivateHash)
            RestorePublic(_path, pending.PreviousPublic);
        // Fail before a new save if the old journal cannot be removed.
        File.Delete(_pendingPath);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void RestorePublic(string path, string? previous)
    {
        if (ReadText(path) == previous) return;
        if (previous is null) File.Delete(path);
        else WriteFile(path, previous);
    }

    private void DeleteJournal(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (IsFileError(ex))
        {
            _logger?.LogWarning(ex, "Settings journal cleanup will be retried");
        }
    }

    /// <summary>Write-then-rename so a reader never sees half a file.</summary>
    private static void WriteFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllText(tmp, text);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when (IsFileError(ex) && attempt < 3)
                {
                    Thread.Sleep(100 * attempt);
                }
            }
        }
        finally
        {
            try { File.Delete(tmp); } catch (Exception ex) when (IsFileError(ex)) { }
        }
    }

    /// <summary>Hand edits of computer.json (and the private file) apply without a restart.</summary>
    private void Watch()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(dir);
            _watcher = new FileSystemWatcher(dir)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
            };
            _watcher.Filters.Add(Path.GetFileName(_path!));
            _watcher.Filters.Add(PrivateFileName);
            var timer = _reloadDebounce = new Timer(_ => Reload());
            void OnChange(object? _, FileSystemEventArgs __)
            {
                lock (_write)
                {
                    if (!_disposed) timer.Change(300, Timeout.Infinite);
                }
            }
            _watcher.Changed += OnChange;
            _watcher.Created += OnChange;
            _watcher.Deleted += OnChange;
            _watcher.Renamed += (s, e) => OnChange(s, e);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            _logger?.LogWarning(ex, "Cannot watch the config file; hand edits apply after restart");
        }
    }

    internal void Reload(Action? afterRead = null)
    {
        using var owner = _engineOwned ? Ownership.TryEnter() : null;
        lock (_write)
        {
            if (_path is null || _frozen || _disposed) return;
            try
            {
                if (!TryReadSettings(!_engineOwned || owner is not null, out var text, out var secret)
                    || text is null || text == _lastWritten && secret == _lastWrittenPrivate)
                    return;
                afterRead?.Invoke();
                var next = Parse(text, secret);
                _lastWritten = text;
                _lastWrittenPrivate = secret;
                _current = next;
            }
            catch (Exception ex) when (IsConfigError(ex))
            {
                _logger?.LogWarning(ex, "Settings reload rejected; fix the settings files and save them again");
                return;
            }
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (_write)
        {
            _disposed = true;
            _reloadDebounce?.Dispose();
        }
        _watcher?.Dispose();
    }
}

internal sealed class EngineInactiveException() : InvalidOperationException("Engine is inactive. Try again when it starts.") { }
