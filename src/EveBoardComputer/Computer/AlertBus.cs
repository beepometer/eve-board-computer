using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Where every alert goes: the per-event rules (off, silent, priority), cooldowns per key, the
/// event journal (<see cref="AlertJournal"/>, which also holds the recent list), the human-readable
/// alerts.log, the speech queue and the listeners (tray, web stream). Features raise here and know
/// nothing about who reads the result.
/// </summary>
public sealed class AlertBus
{
    private readonly SettingsStore _settings;
    private readonly string _folder;
    private readonly ISpeechOutput _speech;
    private readonly AlertJournal _journal;
    private readonly IAlertSink[] _sinks;
    private readonly ILogger<AlertBus>? _logger;
    private readonly IPilotContext? _pilot;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTime> _cooldowns = new();

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <param name="sinks">Written after the journal, in order (alerts.log in the app).</param>
    public AlertBus(SettingsStore settings, ComputerOptions options, ISpeechOutput speech, AlertJournal journal,
        IEnumerable<IAlertSink> sinks, TimeProvider? time = null, ILogger<AlertBus>? logger = null, IPilotContext? pilot = null)
    {
        _pilot = pilot;
        _sinks = sinks.ToArray();
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _settings = settings;
        _folder = options.Folder;
        _speech = speech;
        _journal = journal;
    }

    public string LogPath => Path.Combine(_folder, AlertTextLog.FileName);

    /// <summary>The structured journal (events.jsonl) the recent list is read from.</summary>
    public AlertJournal Journal => _journal;

    /// <summary>
    /// Adjusts the spoken form by rule ID (the trust feature softens the hedge word of a rule whose
    /// record is well under what it says). Returns the line to speak; the journal keeps what was said.
    /// </summary>
    public Func<string, double?, string, string>? Wording { get; set; }

    /// <summary>Raised for every alert that passed its rules and cooldown, once it is in the journal.</summary>
    public event Action<Alert>? Raised;

    /// <summary>An urgent alert (priority 2 or more), with its cooldown key (the kind when it has none): for the phone and the lights.</summary>
    public event Action<Alert, string>? Urgent;

    /// <summary>Record an alert; speak it if loud enough and not a repeat of the same key within the cooldown.</summary>
    /// <param name="facts">The structured side for the journal (rule, confidence, system, subject, numbers).</param>
    /// <returns>The alert, or null when a rule switched it off or the cooldown held it back.</returns>
    public Alert? Raise(int priority, string kind, string text, string? speech = null, string? key = null, TimeSpan? cooldown = null, string? url = null,
        AlertFacts? facts = null)
    {
        var characterId = facts?.CharacterId ?? _pilot?.Now.Who?.CharacterId;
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
                if (_cooldowns.TryGetValue(key, out var until) && until > Now)
                    return null;
                _cooldowns[key] = Now + (cooldown ?? TimeSpan.FromMinutes(2));
            }
        }
        var spoken = config.Voice && speak && priority >= config.SpeakPriority;
        var said = speech ?? text;
        if (Wording is { } wording)
            Deliver("wording", kind, () => said = wording(facts?.RuleId ?? kind, facts?.Confidence, said));
        var alert = new Alert(Now, priority, kind, text, url,
            facts?.RuleId ?? kind, facts?.Confidence, facts?.SystemId, facts?.Subject,
            facts?.Payload is { } payload ? JsonSerializer.SerializeToElement(payload, AlertJournal.LineJson) : null,
            said != text ? said : null, spoken) { CharacterId = characterId };
        Deliver("journal", kind, () => _journal.Append(alert));
        foreach (var sink in _sinks)
            Deliver(sink.GetType().Name, kind, () => sink.Write(alert));
        if (spoken)
            // "Everything" also speaks info items, at quiet moments like notable ones
            Deliver("speech", kind, () => _speech.Enqueue(new SpeechArbiter.Item(said, Math.Max(priority, config.SpeakPriority == 0 ? 1 : 0), kind, alert.Time)));
        if (Raised is { } raised)
            foreach (Action<Alert> listener in raised.GetInvocationList())
                Deliver(listener.Method.Name, kind, () => listener(alert));
        if (priority >= 2 && Urgent is { } urgent)
            foreach (Action<Alert, string> listener in urgent.GetInvocationList())
                Deliver(listener.Method.Name, kind, () => listener(alert, key ?? kind));
        return alert;
    }

    private void Deliver(string sink, string kind, Action write)
    {
        try { write(); }
        catch (Exception ex) { _logger?.LogWarning(ex, "Alert {Kind} delivery to {Sink} failed", kind, sink); }
    }

    public List<Alert> Recent(int count, DateTime? since = null) => _journal.Recent(count, since);

    /// <summary>Screenshots only: replace the recent list (nothing logged, spoken or sent).</summary>
    internal void ReplaceRecent(IEnumerable<Alert> alerts) => _journal.ReplaceRecent(alerts);

    internal static string PriorityName(int p) => p switch { >= 2 => "URGENT", 1 => "notable", _ => "info" };
}
