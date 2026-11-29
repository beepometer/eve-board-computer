using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>Periodic checks of the character: skills, industry, notifications, market orders, PI, history snapshots, ESI's changelog.</summary>
public sealed class WatchersFeature : IBoardFeature
{
    private readonly CharacterDataService _me;
    private readonly HistoryStore _history;
    private readonly TradingOrderService _trading;
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly PositionFeature _position;
    private readonly GameLogFeature _gamelog;
    private readonly EveClientProbe _client;
    private readonly ComputerOptions _options;
    private readonly ILogger _logger;

    // Wakes the watchers for a round now (the pilot just came online)
    private readonly SemaphoreSlim _wake = new(0);
    private readonly HashSet<long> _seenJobs = [];
    private readonly HashSet<long> _seenNotifications = [];
    private volatile TradingInboxOrder[] _orderExceptions = [];

    internal sealed record TradingInboxOrder(long PilotId, string Pilot, long OrderId, string Item, string Station,
        string Status, decimal Price, decimal? RivalPrice, DateTimeOffset At, DateTimeOffset ExpiresAt);

    internal TradingInboxOrder[] OrderExceptions()
    {
        if (_settings.Current is not { Enabled: true, Watchers: true }) return [];
        var ids = _trading.TradingCharacters.Select(c => c.CharacterId).ToHashSet();
        var now = new DateTimeOffset(Now);
        return _orderExceptions.Where(o => o.ExpiresAt > now && o.At > now.AddHours(-1) && ids.Contains(o.PilotId)).ToArray();
    }
    private DateTime _queueWarned = DateTime.MinValue;
    private DateTime _notificationsAt = DateTime.MinValue, _ordersAt = DateTime.MinValue, _planetsAt = DateTime.MinValue;
    private DateTime _changelogChecked = DateTime.MinValue;

    private readonly TimeProvider _time;

    internal sealed record Deadline(string Kind, DateTime? At, int? Count = null);
    internal sealed record DeadlineCheck(long PilotId, DateTime At, IReadOnlyList<Deadline> Items, bool Partial = false);
    private volatile DeadlineCheck? _deadlines;
    private volatile DeadlineCheck? _extractors;

    internal object PhoneDeadlines(long? pilotId)
    {
        var deadlines = _deadlines is { } d && d.PilotId == pilotId ? d : null;
        var extractors = _extractors is { } e && e.PilotId == pilotId ? e : null;
        return new
        {
            Checked = deadlines?.At, Partial = deadlines?.Partial == true,
            Items = (deadlines?.Items ?? []).Concat(extractors?.Items ?? [])
                .Where(x => x.Kind != "extractor" || x.At > Now)
                .OrderBy(x => x.At ?? DateTime.MinValue).ToList()
        };
    }

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public WatchersFeature(CharacterDataService me, HistoryStore history, SettingsStore settings, AlertBus alerts, IPilotContext pilot,
        PositionFeature position, GameLogFeature gamelog, EveClientProbe client, ComputerOptions options, ILogger<WatchersFeature> logger,
        TradingOrderService trading, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _me = me;
        _history = history;
        _trading = trading;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _position = position;
        _gamelog = gamelog;
        _client = client;
        _options = options;
        _logger = logger;
        position.CameOnline += () => _wake.Release(); // back to the in-game pace now, with the ship profile
    }

    public string Name => "watchers";

    public async Task RunAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), _time, stop);
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            var config = _settings.Current;
            if (config.Enabled && config.Watchers && _position.PickCharacter() is { } who)
            {
                try
                {
                    await Watch(who, first, stop);
                    first = false; // only now is everything already there known as "seen"
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Watchers failed");
                }
            }
            if (_settings.Current.Enabled)
                await CheckEsiChangelogAsync(stop);
            // Every 5 minutes in game (or with a client open), every 20 otherwise; logging in wakes it at once
            await Cadence.WaitOrWake(_wake, Cadence.WatchRound(_pilot.Now.Online || _client.Running(Now)), stop, _time);
        }
    }

    /// <summary>
    /// Once a day: has CCP published breaking ESI changes since the date this build pins?
    /// Logged (not spoken) so a broken tool can be traced to its cause quickly.
    /// </summary>
    private async Task CheckEsiChangelogAsync(CancellationToken stop)
    {
        if (Now - _changelogChecked < TimeSpan.FromHours(24)) return;
        _changelogChecked = Now;
        try
        {
            var log = await _me.Client.GetAsync<JsonElement>("/meta/changelog", stop);
            if (log.ValueKind != JsonValueKind.Object || !log.TryGetProperty("changelog", out var days)) return;
            var pinned = _me.Client.CompatibilityDate;
            var marker = Path.Combine(_options.Folder, "esi-changelog-seen.txt");
            var seen = File.Exists(marker) ? File.ReadAllText(marker).Trim() : pinned;
            var newest = seen;
            var breaking = new List<string>();
            foreach (var day in days.EnumerateObject().Where(d => string.CompareOrdinal(d.Name, seen) > 0))
            {
                if (string.CompareOrdinal(day.Name, newest) > 0) newest = day.Name;
                foreach (var e in day.Value.EnumerateArray())
                    if (e.TryGetProperty("is_breaking", out var b) && b.ValueKind == JsonValueKind.True
                        && e.TryGetProperty("compatibility_date", out var cd) && string.CompareOrdinal(cd.GetString(), pinned) > 0)
                        breaking.Add($"{e.GetProperty("method").GetString()} {e.GetProperty("path").GetString()}");
            }
            if (breaking.Count > 0)
            {
                _logger.LogWarning("ESI published breaking changes after our pinned date {Pinned}: {Routes}", pinned, string.Join("; ", breaking.Take(20)));
                _alerts.Raise(0, "system", facts: new AlertFacts("esi.changelog", Payload: new { pinned, breaking = breaking.Take(20).ToList() }), text: $"CCP published {breaking.Count} breaking ESI change(s) newer than this build ({string.Join(", ", breaking.Take(3))}{(breaking.Count > 3 ? ", …" : "")}). Tools keep working until an update moves to them.");
            }
            if (newest != seen)
            {
                Directory.CreateDirectory(_options.Folder);
                File.WriteAllText(marker, newest);
            }
        }
        catch (Exception ex) when (ex is EsiApiException or HttpRequestException or IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            _logger.LogDebug(ex, "ESI changelog check failed");
        }
    }

    private async Task Watch(StoredCharacter who, bool first, CancellationToken stop)
    {
        var now = Now;
        var online = _pilot.Now.Online;
        // The flown ship's profile for the fight estimate (every 15 minutes, only in game: the fit cannot change otherwise)
        if (Cadence.ProfileWanted(online))
            await _gamelog.RefreshShipProfileAsync(stop);

        // Long-term history: hourly snapshot + journal merge in game, every 6 hours otherwise
        if (Cadence.SnapshotDue(_history.LastSnapshot(who.CharacterId), now, online))
            await HistoryStore.CaptureAsync(_history, _me, who, stop);

        var sde = _pilot.Now.Sde;
        string Name(long id) => sde?.Types.GetValueOrDefault(id)?.Name ?? id.ToString();

        // Skill queue
        var queueRead = await _me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", stop);
        var queue = queueRead ?? [];
        var timed = queue.Where(q => q.FinishDate is not null).ToList();
        var queuePartial = timed.Count > 0 && timed.Count != queue.Count;
        var end = queuePartial ? null : timed.Select(q => q.FinishDate).DefaultIfEmpty(null).Max();
        if (Now - _queueWarned > TimeSpan.FromHours(12))
        {
            if (queueRead is { Count: 0 })
            {
                _alerts.Raise(1, "skills", "Skill queue is empty: no skills are training.", "Your skill queue is empty.", facts: new AlertFacts("skills.empty", Subject: who.Name, CharacterId: who.CharacterId));
                _queueWarned = Now;
            }
        }
        if (end is { } e && e <= now.AddHours(24) && e > Now)
            _alerts.Raise(1, "skills", $"Skill queue ends {e:yyyy-MM-dd HH:mm} UTC.",
                facts: new AlertFacts("skills.ending", Subject: who.Name, Payload: new { ends = e }, CharacterId: who.CharacterId),
                delivery: DeadlineDelivery(who, "training", "Training ends", e, now));

        // Industry jobs finished
        var jobsRead = await _me.GetAsync<List<IndustryJob>>(who, "industry/jobs", stop);
        var jobs = jobsRead ?? [];
        foreach (var j in jobs.Where(j => j.Status == "active" && j.EndDate <= Now))
            if (_seenJobs.Add(j.JobId) && !first)
                _alerts.Raise(1, "industry", $"Industry job ready: {Name(j.ProductTypeId ?? j.BlueprintTypeId)} ({j.Runs} runs).",
                    $"Industry job complete. {Name(j.ProductTypeId ?? j.BlueprintTypeId)}.",
                    facts: new AlertFacts("industry.ready", Subject: Name(j.ProductTypeId ?? j.BlueprintTypeId), Payload: new { job_id = j.JobId, runs = j.Runs }, CharacterId: who.CharacterId));

        var deadlines = new List<Deadline>();
        if (queueRead is not null && !queuePartial)
        {
            if (queue.Count == 0) deadlines.Add(new("queue_empty", null));
            else if (end is null) deadlines.Add(new("training_paused", null));
            else if (end <= Now.AddHours(24)) deadlines.Add(new("training", end));
        }
        var activeJobs = jobs.Where(j => j.Status == "active").ToList();
        var ready = activeJobs.Count(j => j.EndDate <= now);
        if (ready > 0) deadlines.Add(new("jobs_ready", null, ready));
        if (activeJobs.Where(j => j.EndDate > now).MinBy(j => j.EndDate) is { } next)
            deadlines.Add(new("job_due", next.EndDate));
        _deadlines = new DeadlineCheck(who.CharacterId, now, deadlines, queueRead is null || queuePartial || jobsRead is null);

        // Important notifications (every 10 minutes: ESI caches them that long and rate-limits this route tightly)
        List<NotificationRow> notes = [];
        if (Cadence.JobDue(_notificationsAt, now, Cadence.NotificationsEvery))
        {
            _notificationsAt = now;
            notes = await _me.GetAsync<List<NotificationRow>>(who, "notifications", stop) ?? [];
        }
        foreach (var n in notes.OrderBy(n => n.Timestamp))
            if (_seenNotifications.Add(n.NotificationId) && !first && n.Timestamp > Now.AddHours(-2))
            {
                var important = n.Type.Contains("War") || n.Type.Contains("Attack") || n.Type.Contains("Kill") || n.Type.Contains("Structure");
                if (important)
                    _alerts.Raise(2, "notification", $"{n.Type} at {n.Timestamp:HH:mm} UTC.", $"Alert. {Humanize(n.Type)}.",
                        facts: new AlertFacts("notification.important", Subject: n.Type, Payload: new { notification_id = n.NotificationId, at = n.Timestamp }, CharacterId: who.CharacterId));
            }

        // Market orders undercut (every 15 minutes)
        if (Cadence.JobDue(_ordersAt, now, Cadence.OrdersEvery))
        {
            _ordersAt = now;
            var report = await _trading.ReviewAsync(_trading.TradingCharacters, stop, includePricing: false);
            var previous = _orderExceptions.Select(o => (o.PilotId, o.OrderId)).ToHashSet();
            var exceptions = report.Orders.Where(o => o.Beaten).Select(o =>
                new TradingInboxOrder(o.PilotId, o.Pilot, o.OrderId, o.Item, o.Station, o.Buy ? "Outbid" : "Undercut",
                    o.Price, o.RivalPrice, o.BookAt ?? new DateTimeOffset(now), o.ExpiresAt)).ToArray();
            _orderExceptions = exceptions;
            foreach (var order in exceptions.Where(o => !previous.Contains((o.PilotId, o.OrderId))))
            {
                _alerts.Raise(1, "market", $"{order.Pilot} · {order.Item} · {order.Status}",
                    facts: new AlertFacts(order.Status == "Outbid" ? "market.outbid" : "market.undercut",
                        Subject: order.Item, Payload: new { pilot_id = order.PilotId, order_id = order.OrderId },
                        CharacterId: order.PilotId));
            }
        }

        // Planetary extractors expiring within 2 hours (every 30 minutes)
        if (Cadence.JobDue(_planetsAt, now, Cadence.PlanetsEvery))
        {
            _planetsAt = now;
            var extractors = new List<Deadline>();
            foreach (var p in await _me.GetAsync<List<PlanetRow>>(who, "planets", stop) ?? [])
            {
                var detail = await _me.GetAsync<PlanetDetail>(who, $"planets/{p.PlanetId}", stop);
                foreach (var pin in detail?.Pins ?? [])
                    if (pin.ExpiryTime is { } exp && exp > Now && exp < Now.AddHours(2))
                    {
                        extractors.Add(new("extractor", exp));
                        _alerts.Raise(1, "planets", $"Extractor on planet {p.PlanetId} stops at {exp:HH:mm} UTC.", "Planetary extractor expiring soon.",
                            facts: new AlertFacts("planets.extractor", Subject: p.PlanetId.ToString(), Payload: new { planet_id = p.PlanetId, pin_id = pin.PinId, expires = exp }, CharacterId: who.CharacterId),
                            delivery: DeadlineDelivery(who, $"extractor:{pin.PinId}", "Extractor expires", exp, now, Name(p.PlanetId)));
                    }
            }
            _extractors = new DeadlineCheck(who.CharacterId, now, extractors);
        }
    }

    private static AlertDelivery DeadlineDelivery(StoredCharacter who, string key, string title, DateTime due, DateTime observed, string? place = null)
        => new($"deadline:{who.CharacterId}:{key}:{due.Ticks}", 1, title, who.CharacterId, who.Name,
            place, observed, due, due, AwayAlerts.Deadlines, Deadline: due);

    private static string Humanize(string type) => Regex.Replace(type, "(?<=[a-z])(?=[A-Z])", " ");
}
