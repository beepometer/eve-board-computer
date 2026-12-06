using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// The one place board-computer settings change. Every change is made on a copy, checked and
/// clamped by <see cref="Normalize"/>, then swapped in whole (copy-on-write): readers always see
/// a complete snapshot, and a change that throws leaves the current settings untouched.
/// Only the engine host (desktop or --computer) has a store that writes computer.json; the MCP
/// process sends its changes to the engine host over the engine channel, so the desktop always wins.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    private static readonly JsonSerializerOptions FileJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions PatchJson = new() { PropertyNamingPolicy = null };

    /// <summary>Next to computer.json: the settings that are secrets or grant trust (<see cref="PrivateKeys"/>).</summary>
    public const string PrivateFileName = "computer-private.json";

    /// <summary>
    /// Settings kept out of computer.json, which is shared in bug reports: the push URL, Web Push signing key
    /// and optional-module approvals.
    /// </summary>
    public static readonly string[] PrivateKeys = ["PushUrl", "VapidPrivateKey", "ApprovedModules"];

    private readonly string? _path;
    private readonly string? _privatePath;
    private readonly string? _pendingPath;
    private readonly ILogger? _logger;
    private readonly object _write = new();
    private readonly bool _engineOwned;
    private volatile ComputerConfig _current;
    private FileSystemWatcher? _watcher;
    private Timer? _reloadDebounce;
    private Timer? _reloadPoll;
    private string? _lastWritten;
    private string? _lastWrittenPrivate;
    private bool _loadFailed;
    private bool _readFailed;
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
    internal event Action<string, WriteSource, ComputerConfig, ComputerConfig, string>? Written;

    /// <summary>Change settings: <paramref name="change"/> runs on a copy, which replaces the current settings when it succeeds.</summary>
    public ComputerConfig Update(Action<ComputerConfig> change, string actor = "You", WriteSource source = WriteSource.Manual)
    {
        using var owner = _engineOwned && !_frozen ? Ownership.TryEnter() ?? throw new EngineInactiveException() : null;
        var changed = false;
        try
        {
            lock (_write)
            {
                if (!_frozen && (_loadFailed || _readFailed))
                {
                    try { changed = ReloadCore(canRecover: true); }
                    catch (Exception ex) when (IsConfigError(ex))
                    {
                        RecordLoadFailure(ex);
                        throw new SettingsLoadException(ex);
                    }
                }
                var previous = _current;
                var next = Clone(previous);
                change(next);
                Normalize(next);
                try { Save(next); }
                catch (IOException)
                {
                    Written?.Invoke(actor, source, previous, next, "Failed");
                    throw;
                }
                _current = next;
                if (!_frozen) Written?.Invoke(actor, source, previous, next, "Changed");
                changed = true;
                return next;
            }
        }
        finally { if (changed) Changed?.Invoke(); }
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
    /// "_redlistRemove": [names]). Any key outside the MCP allowlist or any bad value fails the whole patch.
    /// </summary>
    public ComputerConfig Apply(JsonObject patch, string actor = "You", WriteSource source = WriteSource.Manual)
        => Update(c =>
        {
            var problems = ApplyPatch(c, patch);
            if (problems.Count > 0)
                throw new ArgumentException(string.Join(" ", problems));
        }, actor, source);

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

    /// <summary>What MCP tools may change (eve_computer_write configure, eve_redlist).</summary>
    public static readonly string[] ClaudeKeys =
    [
        "Radius", "IntelChannels", "Killfeed", "ChatIntel", "CombatAlerts",
        "SystemReports", "Watchers", "Character", "CampBrake", "MaxDetourExtraJumps",
        "ContractSource", "ContractWatch", "ContractMinDiscount", "ContractMaxPrice", "RedList", "ReactionSeconds",
        "_events", "_redlistAdd", "_redlistRemove"
    ];

    /// <summary>Apply a patch to <paramref name="c"/> (no clamping); returns what was refused.</summary>
    private static List<string> ApplyPatch(ComputerConfig c, JsonObject patch)
    {
        var problems = new List<string>();
        foreach (var (key, value) in patch)
        {
            if (!ClaudeKeys.Contains(key))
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
        c.MaxDetourExtraJumps = Math.Max(0, c.MaxDetourExtraJumps);
        c.AutopilotReminderSeconds = Math.Clamp(c.AutopilotReminderSeconds, 120, 600);
        c.Volume = double.IsFinite(c.Volume) ? Math.Clamp(c.Volume, 0, 1) : 0.8;
        c.SpeechVoice = KokoroVoice.Normalize(c.SpeechVoice);
        c.PushEvents &= AwayAlerts.Gate | AwayAlerts.Tackle | AwayAlerts.Deadlines | AwayAlerts.Autopilot;
        c.ContractMinDiscount = double.IsFinite(c.ContractMinDiscount) ? Math.Clamp(c.ContractMinDiscount, 0, 95) : 15;
        if (c.ContractMaxPrice is { } mp && !(mp > 0 && double.IsFinite(mp))) c.ContractMaxPrice = null;
        if (!Enum.IsDefined(c.ContractSource)) throw new ArgumentException("Contract source must be EveRef or Esi.");
        c.ContractJumps = Math.Clamp(c.ContractJumps, 0, 30);
        if (c.ReactionSeconds is { } rs) c.ReactionSeconds = double.IsFinite(rs) ? Math.Clamp(rs, 0.5, 20) : null;
        c.WebUiPort = Math.Clamp(c.WebUiPort, 1024, 65535);
        c.Character = Blank(c.Character);
        c.ShortestRoutePilots = (c.ShortestRoutePilots ?? []).Where(id => id > 0).ToHashSet();
        c.TradingAlts = (c.TradingAlts ?? []).Where(id => id > 0).Distinct().ToList();
        c.ContractWatch = Blank(c.ContractWatch) is { } cw && !cw.Equals("none", StringComparison.OrdinalIgnoreCase) ? cw : null;
        c.IntelChannels = (c.IntelChannels ?? []).Select(s => s?.Trim() ?? "").Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
        c.IntelExpiryMinutes = Math.Clamp(c.IntelExpiryMinutes, 1, 120);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, target) in c.IntelAliases ?? [])
        {
            var key = alias.Trim();
            if (!ChatIntelFeature.ValidAlias(key) || Blank(target) is not { } system)
                throw new ArgumentException($"Invalid intel alias '{alias}'.");
            if (!aliases.TryAdd(key, system))
                throw new ArgumentException($"Duplicate intel alias '{key}'.");
        }
        c.IntelAliases = aliases;
        c.RedList = (c.RedList ?? []).Select(s => s?.Trim() ?? "").Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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
        r.VapidPrivateKey = null;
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
        public string? VapidPrivateKey { get; set; }
        public string? PushUrl { get; set; }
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
            if (!TryReadSettings(canRecover, out var main, out var secret))
                return new ComputerConfig();
            var config = Parse(main, secret);
            _loadFailed = _readFailed = false;
            return config;
        }
        catch (Exception ex) when (IsConfigError(ex))
        {
            MarkLoadFailure(ex);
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
        c.VapidPrivateKey = p?.VapidPrivateKey;
        c.ApprovedModules = p?.ApprovedModules ?? [];
        Normalize(c);
        return c;
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException;
    private static bool IsParseError(Exception ex) => ex is JsonException or ArgumentException;
    private static bool IsConfigError(Exception ex) => IsFileError(ex) || IsParseError(ex);

    private void MarkLoadFailure(Exception ex)
    {
        if (IsParseError(ex)) _loadFailed = true;
        else _readFailed = true;
    }

    private void RecordLoadFailure(Exception ex)
    {
        MarkLoadFailure(ex);
        _logger?.LogWarning(ex, "{Message}", SettingsLoadException.Describe(ex));
    }

    private void Save(ComputerConfig c)
    {
        if (_path is null || _privatePath is null || _pendingPath is null || _frozen) return;
        string? previous, previousPrivate;
        try
        {
            RecoverSave();
            previous = ReadText(_path);
            previousPrivate = ReadText(_privatePath);
            // A hand edit can reach disk before the reload watcher reports it.
            if (previous != _lastWritten || previousPrivate != _lastWrittenPrivate)
                Parse(previous, previousPrivate);
        }
        catch (Exception ex) when (IsConfigError(ex))
        {
            RecordLoadFailure(ex);
            throw new SettingsLoadException(ex);
        }
        try
        {
            var main = JsonSerializer.SerializeToNode(c, FileJson)!.AsObject();
            foreach (var key in PrivateKeys)
                main.Remove(key);
            var json = main.ToJsonString(FileJson);
            var secret = JsonSerializer.Serialize(new PrivateSettings
            {
                PushUrl = c.PushUrl, VapidPrivateKey = c.VapidPrivateKey, ApprovedModules = c.ApprovedModules
            }, FileJson);
            var writePublic = previous != json;
            var writePrivate = previousPrivate != secret;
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
        {
            Parse(ReadText(_path), secret);
            RestorePublic(_path, pending.PreviousPublic);
        }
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
        DataPathOptions.CreatePrivateDirectory(Path.GetDirectoryName(path)!);
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            if (Path.GetFileName(path) == PrivateFileName) DataPathOptions.WritePrivateText(tmp, text);
            else File.WriteAllText(tmp, text);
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
            DataPathOptions.CreatePrivateDirectory(dir);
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
            if (OperatingSystem.IsMacOS())
                _watcher.Error += (_, _) => StartPolling();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            if (OperatingSystem.IsMacOS()) StartPolling();
            else _logger?.LogWarning(ex, "Cannot watch the config file; hand edits apply after restart");
        }
    }

    // FSEvents can be unavailable to a sandboxed launch. Keep hand edits working there.
    private void StartPolling()
    {
        lock (_write)
        {
            if (_disposed || _reloadPoll is not null) return;
            var stamp = Stamp();
            _reloadPoll = new Timer(_ =>
            {
                lock (_write)
                {
                    if (_disposed) return;
                    var current = Stamp();
                    if (current == stamp) return;
                    stamp = current;
                }
                Reload();
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        (string? Main, string? Private, string? Pending) Stamp()
            => (Sde.FileStamp.Of(_path!), Sde.FileStamp.Of(_privatePath!), Sde.FileStamp.Of(_pendingPath!));
    }

    internal void Reload(Action? afterRead = null)
    {
        using var owner = _engineOwned ? Ownership.TryEnter() : null;
        lock (_write)
        {
            if (_path is null || _frozen || _disposed) return;
            try { if (!ReloadCore(!_engineOwned || owner is not null, afterRead)) return; }
            catch (Exception ex) when (IsConfigError(ex))
            {
                RecordLoadFailure(ex);
                return;
            }
        }
        Changed?.Invoke();
    }

    private bool ReloadCore(bool canRecover, Action? afterRead = null)
    {
        if (!TryReadSettings(canRecover, out var text, out var secret)
            || !_loadFailed && !_readFailed && (text is null || text == _lastWritten && secret == _lastWrittenPrivate))
            return false;
        afterRead?.Invoke();
        var next = Parse(text, secret);
        _loadFailed = _readFailed = false;
        _lastWritten = text;
        _lastWrittenPrivate = secret;
        var previous = _current;
        _current = next;
        if (canRecover) Written?.Invoke("You", WriteSource.Manual, previous, next, "Changed");
        return true;
    }

    public void Dispose()
    {
        lock (_write)
        {
            _disposed = true;
            _reloadDebounce?.Dispose();
            _reloadPoll?.Dispose();
        }
        _watcher?.Dispose();
    }
}

internal sealed class EngineInactiveException() : InvalidOperationException("Engine is inactive. Try again when it starts.") { }

internal sealed class SettingsLoadException(Exception cause) : IOException(Describe(cause), cause)
{
    internal static string Describe(Exception cause) => cause is JsonException or ArgumentException
        ? "Fix computer.json or computer-private.json and save it; changes apply automatically."
        : "Settings files could not be read. Try again shortly.";
}
