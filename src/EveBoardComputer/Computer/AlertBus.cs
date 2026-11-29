using System.Text.RegularExpressions;

namespace EveBoardComputer.Computer;

/// <summary>
/// Where every alert goes: the per-event rules (off, silent, priority), cooldowns per key, the
/// recent list, alerts.log, the speech queue and the listeners (tray, web stream). Features raise
/// here and know nothing about who reads the result.
/// </summary>
public sealed class AlertBus
{
    /// <summary>Alerts kept in memory for the tools, the tray and the web page.</summary>
    public const int Keep = 300;

    private readonly SettingsStore _settings;
    private readonly string _folder;
    private readonly SpeechService _speech;
    private readonly object _lock = new();
    private readonly LinkedList<Alert> _alerts = new();
    private readonly Dictionary<string, DateTime> _cooldowns = new();

    public AlertBus(SettingsStore settings, ComputerOptions options, SpeechService speech)
    {
        _settings = settings;
        _folder = options.Folder;
        _speech = speech;
    }

    public string LogPath => Path.Combine(_folder, "alerts.log");

    /// <summary>Raised for every alert that passed its rules and cooldown.</summary>
    public event Action<Alert>? Raised;

    /// <summary>An urgent alert (priority 2 or more), with its cooldown key (the kind when it has none): for the phone and the lights.</summary>
    public event Action<Alert, string>? Urgent;

    /// <summary>Record an alert; speak it if loud enough and not a repeat of the same key within the cooldown.</summary>
    /// <returns>The alert, or null when a rule switched it off or the cooldown held it back.</returns>
    public Alert? Raise(int priority, string kind, string text, string? speech = null, string? key = null, TimeSpan? cooldown = null, string? url = null)
    {
        var config = _settings.Current;
        // Per-event rules: switch an alert type off, keep it silent, or change its priority
        var speak = true;
        if (config.Events.TryGetValue(kind, out var rule))
        {
            if (!rule.Enabled) return null;
            speak = rule.Speak;
            priority = rule.Priority ?? priority;
        }
        if (key is not null)
        {
            lock (_lock)
            {
                if (_cooldowns.TryGetValue(key, out var until) && until > DateTime.UtcNow)
                    return null;
                _cooldowns[key] = DateTime.UtcNow + (cooldown ?? TimeSpan.FromMinutes(2));
            }
        }
        var alert = new Alert(DateTime.UtcNow, priority, kind, text, url);
        lock (_lock)
        {
            _alerts.AddLast(alert);
            while (_alerts.Count > Keep)
                _alerts.RemoveFirst();
        }
        try
        {
            Directory.CreateDirectory(_folder);
            // Control characters (from chat, names, modules) must not forge extra log lines
            var line = Regex.Replace($"{kind}: {text}{(url is null ? "" : " " + url)}", @"\p{Cc}", " ");
            File.AppendAllText(LogPath, $"{alert.Time:yyyy-MM-dd HH:mm:ss}Z [{PriorityName(priority)}] {line}{Environment.NewLine}");
        }
        catch (IOException) { /* log is best effort */ }
        if (config.Voice && speak && priority >= config.SpeakPriority)
            // "Everything" also speaks info items, at quiet moments like notable ones
            _speech.Enqueue(new SpeechArbiter.Item(speech ?? text, Math.Max(priority, config.SpeakPriority == 0 ? 1 : 0), kind, alert.Time));
        Raised?.Invoke(alert);
        if (priority >= 2)
            Urgent?.Invoke(alert, key ?? kind);
        return alert;
    }

    public List<Alert> Recent(int count, DateTime? since = null)
    {
        lock (_lock)
            return _alerts.Where(a => since is null || a.Time >= since).TakeLast(count).ToList();
    }

    /// <summary>Screenshots only: replace the recent list (nothing logged, spoken or sent).</summary>
    internal void ReplaceRecent(IEnumerable<Alert> alerts)
    {
        lock (_lock)
        {
            _alerts.Clear();
            foreach (var a in alerts)
                _alerts.AddLast(a);
        }
    }

    internal static string PriorityName(int p) => p switch { >= 2 => "URGENT", 1 => "notable", _ => "info" };
}
