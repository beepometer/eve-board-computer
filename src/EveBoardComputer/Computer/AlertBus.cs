using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>Records events and admits fresh actionable incidents to delivery.</summary>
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
    private readonly Dictionary<(long? CharacterId, string Key), DateTime> _cooldowns = new();
    private readonly Dictionary<string, (Alert Alert, DateTime Until)> _incidents = [];
    private readonly Dictionary<long, Alert> _live = [];
    private DateTime _pruneAt;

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
    internal Func<Alert, bool>? CanDispatchAlert { get; set; }

    /// <summary>Raised for every alert that passed its rules and cooldown, once it is in the journal.</summary>
    public event Action<Alert>? Raised;

    /// <summary>A new incident or escalation, after it is journaled.</summary>
    internal event Action<Alert>? Interrupt;

    /// <summary>An actionable event, including deadline checks that can be sent once the PC is away.</summary>
    internal event Action<Alert>? OfferPush;

    internal Alert? Live => LiveAlerts().MaxBy(alert => alert.Time);

    internal Alert[] LiveAlerts()
    {
        lock (_lock) return _speech.AlertsMuted ? [] : _live.Values.Where(alert => alert.Delivery!.Fresh(Now)).ToArray();
    }

    internal void ClearLive()
    {
        lock (_lock) _live.Clear();
    }

    internal bool OnCooldown(long? characterId, string key, DateTime now)
    {
        lock (_lock)
            return _cooldowns.TryGetValue((characterId, key), out var until) && until > now;
    }

    /// <summary>Record an event. Delivery depends on its evidence and incident, independently of journal priority.</summary>
    public Alert? Raise(int priority, string kind, string text, string? speech = null, string? key = null, TimeSpan? cooldown = null, string? url = null,
        AlertFacts? facts = null, AlertDelivery? delivery = null, bool useFollowedPilot = true)
    {
        var characterId = facts?.CharacterId ?? delivery?.PilotId ?? (useFollowedPilot ? _pilot?.Now.Who?.CharacterId : null);
        var config = _settings.Current;
        config.Events.TryGetValue(kind, out var rule);
        if (rule?.Enabled == false) return null;
        priority = rule?.Priority ?? priority;

        Alert alert;
        bool interrupt;
        bool repeatDeadline;
        lock (_lock)
        {
            var now = Now;
            if (now >= _pruneAt)
            {
                foreach (var pilot in _live.Where(pair => !pair.Value.Delivery!.Fresh(now)).Select(pair => pair.Key).ToArray())
                    _live.Remove(pilot);
                foreach (var expired in _cooldowns.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                    _cooldowns.Remove(expired);
                foreach (var expired in _incidents.Where(kv => kv.Value.Until <= now).Select(kv => kv.Key).ToList())
                    _incidents.Remove(expired);
                _pruneAt = now.AddMinutes(1);
            }

            if (delivery is not null && !delivery.Fresh(now)) delivery = null;
            Alert? previous = null;
            if (delivery is { } candidate && _incidents.TryGetValue(candidate.Incident, out var incident)
                && now < incident.Until && candidate.Stage <= incident.Alert.Delivery!.Stage)
            {
                _incidents[candidate.Incident] = (incident.Alert, candidate.IncidentUntil > incident.Until ? candidate.IncidentUntil : incident.Until);
                if (!candidate.Live) previous = incident.Alert;
                delivery = null;
            }

            repeatDeadline = previous is not null;
            if (previous is not null)
            {
                alert = previous;
                interrupt = false;
            }
            else
            {
                if (key is not null)
                {
                    var cooldownKey = (characterId, key);
                    if (delivery is null && _cooldowns.TryGetValue(cooldownKey, out var until) && until > now)
                        return null;
                    _cooldowns[cooldownKey] = now + (cooldown ?? TimeSpan.FromMinutes(2));
                }
                interrupt = delivery?.Live == true && !_speech.AlertsMuted;
                var spoken = interrupt && config.Voice && config.Volume > 0 && rule?.Speak != false;
                var said = speech ?? text;
                if (Wording is { } wording)
                    Deliver("wording", kind, () => said = wording(facts?.RuleId ?? kind, facts?.Confidence, said));
                alert = new Alert(now, priority, kind, text, url,
                    facts?.RuleId ?? kind, facts?.Confidence, facts?.SystemId, facts?.Subject,
                    facts?.Payload is { } payload ? JsonSerializer.SerializeToElement(payload, AlertJournal.LineJson) : null,
                    said != text ? said : null, spoken, delivery is null ? null : Guid.NewGuid(), delivery) { CharacterId = characterId };
                Deliver("journal", kind, () => _journal.Append(alert));
                if (delivery is not null)
                    _incidents[delivery.Incident] = (alert, delivery.IncidentUntil);
                if (interrupt && delivery is { } live
                    && (_live.GetValueOrDefault(live.PilotId) is not { Delivery: { } current } existing || !current.Fresh(now)
                        || alert.RuleId != ChatIntelFeature.HostileReport && (existing.RuleId == ChatIntelFeature.HostileReport
                            || current.NextSystem is not null || live.NextSystem is null && live.Stage >= current.Stage)))
                    _live[live.PilotId] = alert;
            }
        }

        if (repeatDeadline)
        {
            if (!_speech.AlertsMuted) Publish(OfferPush, alert);
            return null;
        }
        foreach (var sink in _sinks)
            Deliver(sink.GetType().Name, kind, () => sink.Write(alert));
        if (alert.Spoken)
            Deliver("speech", kind, () => _speech.Enqueue(new SpeechArbiter.Item(alert.Speech ?? text, 2, kind, alert.Delivery!.Observed)
            {
                Expires = alert.Delivery.Expires,
                IsCurrent = (alert.Delivery.NextSystem is not null || alert.RuleId == RouteFeature.AutopilotStopped
                    || alert.RuleId == ChatIntelFeature.HostileReport || GameLogFeature.IsAbyssAlert(alert.RuleId))
                    && CanDispatchAlert is { } check ? () => check(alert) : null,
                IsCurrentAtPlayback = kind == "combat" && CanDispatchAlert is { } checkCombat ? () => checkCombat(alert) : null
            }));
        Publish(Raised, alert);
        if (interrupt) Publish(Interrupt, alert);
        if (alert.Delivery is { Away: not AwayAlerts.None } && !_speech.AlertsMuted)
            Publish(OfferPush, alert);
        return alert;
    }

    private void Publish(Action<Alert>? listeners, Alert alert)
    {
        if (listeners is null) return;
        foreach (Action<Alert> listener in listeners.GetInvocationList())
            Deliver(listener.Method.Name, alert.Kind, () => listener(alert));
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
