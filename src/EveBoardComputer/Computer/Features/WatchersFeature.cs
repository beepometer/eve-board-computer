using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class WatchersFeature : IBoardFeature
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
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly SemaphoreSlim _deadlineWake = new(0);
    private DateTime _changelogChecked;

    internal sealed record Deadline(string Kind, DateTime? At = null, int? Count = null, string? Subject = null,
        long? PlanetId = null);
    internal sealed record DeadlineCheck(string Source, [property: JsonIgnore] DateTime Attempted, DateTime? LastSuccess, string State,
        IReadOnlyList<Deadline> Items);
    internal sealed record PilotDeadlines(long PilotId, string Pilot, IReadOnlyList<DeadlineCheck> Checks);
    private readonly ConcurrentDictionary<(Guid Grant, string Source), DeadlineCheck> _deadlines = new();
    private readonly Dictionary<Guid, HashSet<long>> _seenNotifications = new();

    private static readonly Dictionary<string, string> RequiredScopes = new()
    {
        ["Skills"] = "esi-skills.read_skillqueue.v1",
        ["Industry"] = "esi-industry.read_character_jobs.v1",
        ["PI"] = "esi-planets.manage_planets.v1",
        ["Contracts"] = "esi-contracts.read_character_contracts.v1",
        ["War notices"] = "esi-characters.read_notifications.v1"
    };

    private static bool HasAccess(StoredCharacter who, string source) => who.Scopes.Contains(RequiredScopes[source]);

    internal PilotDeadlines[] Deadlines()
    {
        var watching = _settings.Current is { Enabled: true, Watchers: true };
        var now = Now;
        return _me.Characters.Select(who => new PilotDeadlines(who.CharacterId, who.Name, watching
            ? RequiredScopes.Keys.Select(source => DeadlineView(who, source, now)).ToArray() : [])).ToArray();
    }

    private DeadlineCheck DeadlineView(StoredCharacter who, string source, DateTime now)
    {
        if (!HasAccess(who, source)) return new(source, default, null, "permission_required", []);
        var check = _deadlines.GetValueOrDefault((who.GrantId, source));
        if (check is null) return new(source, default, null, "pending", []);
        var state = check.State;
        if (state is "ready" or "partial" && now - check.Attempted > Interval(source, who) + Cadence.WatchRound(false))
            state = "stale";
        var items = state == "stale" && source != "PI" ? []
            : check.Items.Select(item => AtTime(item, now)).OfType<Deadline>().ToList();
        if (source == "Industry" && items.Any(x => x.Kind == "job_ready"))
            items.RemoveAll(x => x.Kind == "jobs_ready");
        if (source == "PI")
        {
            var idle = items.Where(item => item.Kind == "extractor_idle").GroupBy(item => item.PlanetId)
                .Select(planet => planet.MinBy(item => item.At)! with { Count = planet.Count() }).ToArray();
            items.RemoveAll(item => item.Kind == "extractor_idle");
            items.AddRange(idle);
        }
        return check with { State = state, Items = items };
    }

    private static Deadline? AtTime(Deadline item, DateTime now)
    {
        if (item.At is null || item.At > now) return item;
        return item.Kind switch
        {
            "job_due" => item with { Kind = "job_ready", At = null },
            "contract_due" => item with { Kind = "courier_overdue" },
            "courier_overdue" => item,
            "extractor" => item with { Kind = "extractor_idle" },
            "war_starts" => item with { Kind = "war_active", At = null },
            _ => null
        };
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;
    private bool InGame => _pilot.Now.Online || _client.Running(Now);
    private TimeSpan DeadlineRound(StoredCharacter who) => Cadence.WatchRound(InGame
        || _pilot is PilotTracker tracker && tracker.FixFor(who.CharacterId).Online);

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
        position.CameOnline += () =>
        {
            _wake.Release();
            _deadlineWake.Release();
        };
    }

    public string Name => "watchers";

    public async Task RunAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), _time, stop);
        await Task.WhenAll(RunWorkerAsync("Deadline", PollDeadlinesAsync, stop),
            RunWorkerAsync("Order", PollTradingAsync, stop), RunWorkerAsync("Pilot maintenance", MaintainPilotsAsync, stop));
    }

    private async Task RunWorkerAsync(string name, Func<CancellationToken, Task> poll, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await poll(stop);
                return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Worker} checks failed", name);
                await Task.Delay(Cadence.PilotPollSpacing, _time, stop);
            }
        }
    }

    private async Task PollDeadlinesAsync(CancellationToken stop)
    {
        var attempted = new Dictionary<Guid, DateTime>();
        while (!stop.IsCancellationRequested)
        {
            var roster = _me.Characters;
            var grants = roster.Select(c => c.GrantId).ToHashSet();
            foreach (var key in _deadlines.Keys.Where(k => !grants.Contains(k.Grant))) _deadlines.TryRemove(key, out _);
            foreach (var key in attempted.Keys.Where(k => !grants.Contains(k)).ToArray()) attempted.Remove(key);
            foreach (var key in _seenNotifications.Keys.Where(k => !grants.Contains(k)).ToArray()) _seenNotifications.Remove(key);
            if (_settings.Current is { Enabled: true, Watchers: true } &&
                roster.MinBy(Due) is { } who && Due(who) <= Now)
            {
                attempted[who.GrantId] = Now;
                await CheckDeadlinesAsync(who, stop);
            }
            await Cadence.WaitOrWake(_deadlineWake, Cadence.PilotPollSpacing, stop, _time);
        }

        DateTime Due(StoredCharacter who) => attempted.GetValueOrDefault(who.GrantId) + DeadlineRound(who);
    }

    private async Task MaintainPilotsAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            if (_settings.Current is { Enabled: true } config)
            {
                if (config.Watchers) await CapturePilotHistoryAsync(stop);
                await CheckEsiChangelogAsync(stop);
            }
            await Cadence.WaitOrWake(_wake, Cadence.WatchRound(InGame), stop, _time);
        }
    }

    internal async Task CapturePilotHistoryAsync(CancellationToken stop)
    {
        var followed = _pilot.Now;
        var fixes = _pilot is PilotTracker tracker ? tracker.Pilots() : [followed];
        var traders = _position.TradingPilots().Select(p => p.CharacterId).ToHashSet();
        foreach (var fix in fixes)
        {
            if (fix.Who is not { } who || !fix.Online && who.CharacterId != followed.Who?.CharacterId
                && !traders.Contains(who.CharacterId)) continue;
            try
            {
                if (Cadence.ProfileWanted(fix.Online)) await _gamelog.RefreshShipProfileAsync(stop, character: who);
                if (Cadence.SnapshotDue(_history.LastSnapshot(who.CharacterId), Now, fix.Online))
                    await HistoryStore.CaptureAsync(_history, _me, who, stop);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "History check for {Pilot} failed", who.CharacterId);
            }
        }
    }

    /// <summary>
    /// Once a day: has CCP published breaking ESI changes since the date this build pins?
    /// Logged (not spoken) so a broken tool can be traced to its cause quickly.
    /// </summary>
    internal async Task CheckEsiChangelogAsync(CancellationToken stop)
    {
        if (Now - _changelogChecked < TimeSpan.FromHours(24)) return;
        _changelogChecked = Now;
        try
        {
            var log = await _me.Client.GetAsync<JsonElement>("/meta/changelog", stop);
            if (log.ValueKind != JsonValueKind.Object || !log.TryGetProperty("changelog", out var days)) return;
            var pinned = _me.Client.CompatibilityDate;
            var marker = Path.Combine(_options.Folder, "esi-changelog-checked.txt");
            var seen = File.Exists(marker) ? File.ReadAllText(marker).Trim() : pinned;
            var newest = seen;
            var breaking = new List<string>();
            foreach (var day in days.EnumerateObject().Where(d => string.CompareOrdinal(d.Name, seen) > 0))
            {
                if (string.CompareOrdinal(day.Name, newest) > 0) newest = day.Name;
                foreach (var e in day.Value.EnumerateArray())
                    if (e.TryGetProperty("type", out var type) && type.GetString() is "breaking" or "removed"
                        && e.TryGetProperty("compatibility_date", out var cd) && string.CompareOrdinal(cd.GetString(), pinned) > 0)
                        breaking.Add($"{e.GetProperty("method").GetString()} {e.GetProperty("path").GetString()}");
            }
            if (breaking.Count > 0)
            {
                _logger.LogWarning("ESI published breaking changes after our pinned date {Pinned}: {Routes}", pinned, string.Join("; ", breaking.Take(20)));
                _alerts.Raise(0, "system", facts: new AlertFacts("esi.changelog", Payload: new { pinned, breaking = breaking.Take(20).ToList() }), text: $"CCP published {breaking.Count} breaking ESI change(s) newer than this build ({string.Join(", ", breaking.Take(3))}{(breaking.Count > 3 ? ", …" : "")}).");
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

    private TimeSpan Interval(string source, StoredCharacter who) => source switch
    {
        "PI" => Cadence.PlanetsEvery,
        "Contracts" => Cadence.ContractsEvery,
        "War notices" => Cadence.NotificationsEvery,
        _ => DeadlineRound(who)
    };

    internal async Task CheckDeadlinesAsync(StoredCharacter who, CancellationToken stop)
    {
        await Check("Skills", () => SkillsAsync(who, stop));
        await Check("Industry", () => IndustryAsync(who, stop));
        await Check("PI", () => PlanetsAsync(who, _deadlines.GetValueOrDefault((who.GrantId, "PI"))?.Items ?? [], stop));
        await Check("Contracts", () => ContractsAsync(who, stop));
        await Check("War notices", () => WarsAsync(who, stop));

        async Task Check(string source, Func<Task<(IReadOnlyList<Deadline> Items, bool Complete)?>> read)
        {
            var key = (who.GrantId, source);
            if (!HasAccess(who, source))
            {
                _deadlines.TryRemove(key, out _);
                return;
            }
            var previous = _deadlines.GetValueOrDefault(key);
            var now = Now;
            if (previous is not null && !Cadence.JobDue(previous.Attempted, now, Interval(source, who))) return;
            try
            {
                if (await read() is { } result)
                {
                    _deadlines[key] = new(source, now, result.Complete ? Now : previous?.LastSuccess,
                        result.Complete ? "ready" : "partial", result.Items);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "{Source} check for {Pilot} failed", source, who.CharacterId);
            }
            var retained = source == "PI" ? previous?.Items ?? [] : [];
            _deadlines[key] = new(source, now, previous?.LastSuccess,
                previous?.LastSuccess is null && retained.Count == 0 ? "unavailable" : "stale", retained);
        }
    }

    private async Task<(IReadOnlyList<Deadline>, bool)?> SkillsAsync(StoredCharacter who, CancellationToken stop)
    {
        var queue = await _me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", stop);
        if (queue is null) return null;
        if (queue.Count == 0)
        {
            _alerts.Raise(1, "skills", $"{who.Name} · Skill queue empty", key: "skills.empty", cooldown: TimeSpan.FromHours(12),
                facts: new AlertFacts("skills.empty", Subject: who.Name, CharacterId: who.CharacterId));
            return ([new("queue_empty")], true);
        }
        var timed = queue.Where(q => q.FinishDate.HasValue).ToArray();
        if (timed.Length == 0) return ([new("training_paused")], true);
        if (timed.Length != queue.Count) return ([], false);
        var end = timed.Max(q => q.FinishDate!.Value);
        var now = Now;
        if (end <= now) return ([new("queue_empty")], true);
        if (end > now.AddHours(24)) return ([], true);
        _alerts.Raise(1, "skills", $"{who.Name} · Training ends", facts: new AlertFacts("skills.ending",
            Subject: who.Name, Payload: new { ends = end }, CharacterId: who.CharacterId),
            delivery: DeadlineDelivery(who, "training", "Training ends", end, now));
        return ([new("training", end)], true);
    }

    private async Task<(IReadOnlyList<Deadline>, bool)?> IndustryAsync(StoredCharacter who, CancellationToken stop)
    {
        var jobs = await _me.GetAsync<List<IndustryJob>>(who, "industry/jobs", stop);
        if (jobs is null) return null;
        var now = Now;
        var active = jobs.Where(j => j.Status is "active" or "ready" or "paused").DistinctBy(j => j.JobId).ToArray();
        var ready = active.Count(j => j.Status == "ready" || j.Status == "active" && j.EndDate <= now);
        var items = active.Where(j => j.Status == "active" && j.EndDate > now).OrderBy(j => j.EndDate)
            .Select(j => new Deadline("job_due", j.EndDate, Subject: _pilot.Now.Sde?.Types.GetValueOrDefault(j.ProductTypeId ?? j.BlueprintTypeId)?.Name))
            .ToList();
        if (ready > 0) items.Insert(0, new("jobs_ready", Count: ready));
        if (active.Any(j => j.Status == "paused")) items.Insert(0, new("jobs_paused"));
        return (items, true);
    }

    private async Task<(IReadOnlyList<Deadline>, bool)?> PlanetsAsync(StoredCharacter who, IReadOnlyList<Deadline> previous,
        CancellationToken stop)
    {
        var planets = await _me.GetAsync<List<PlanetRow>>(who, "planets", stop);
        if (planets is null) return null;
        var complete = true;
        var items = new List<Deadline>();
        foreach (var planet in planets.DistinctBy(p => p.PlanetId))
        {
            PlanetDetail? detail;
            try { detail = await _me.GetAsync<PlanetDetail>(who, $"planets/{planet.PlanetId}", stop); }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "PI check for {Pilot}/{Planet} failed", who.CharacterId, planet.PlanetId);
                detail = null;
            }
            if (detail is null)
            {
                complete = false;
                items.AddRange(previous.Where(item => item.PlanetId == planet.PlanetId));
                continue;
            }
            var now = Now;
            var pins = detail.Pins.Where(pin => pin.ExpiryTime is { } end && end < now.AddHours(2)).DistinctBy(pin => pin.PinId).ToArray();
            if (pins.Length == 0) continue;
            var place = await PlanetNameAsync(planet, stop);
            foreach (var pin in pins)
            {
                var end = pin.ExpiryTime!.Value;
                items.Add(new("extractor", end, Subject: place, PlanetId: planet.PlanetId));
                if (end <= now) continue;
                _alerts.Raise(1, "planets", $"{who.Name} · Extractor expires", facts: new AlertFacts("planets.extractor",
                    Subject: place, Payload: new { planet_id = planet.PlanetId, pin_id = pin.PinId, expires = end }, CharacterId: who.CharacterId),
                    delivery: DeadlineDelivery(who, $"extractor:{planet.PlanetId}:{pin.PinId}", "Extractor expires", end, now, place));
            }
        }
        return (items, complete);
    }

    private async Task<string> PlanetNameAsync(PlanetRow planet, CancellationToken stop)
    {
        try
        {
            if (await _me.Universe.GetPlanetAsync(planet.PlanetId, stop) is { } found) return found.Name;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Planet {Planet} name unavailable", planet.PlanetId);
        }
        var system = _pilot.Now.Sde?.Systems.GetValueOrDefault(planet.SolarSystemId)?.Name;
        return system is null ? $"Planet #{planet.PlanetId}" : $"{system} · Planet #{planet.PlanetId}";
    }

    private async Task<(IReadOnlyList<Deadline>, bool)?> ContractsAsync(StoredCharacter who, CancellationToken stop)
    {
        var (contracts, complete) = await _me.GetBoundedPagesAsync<ContractRow>(who, "contracts", 20, stop);
        if (contracts is null) return null;
        var now = Now;
        var items = new List<Deadline>();
        foreach (var contract in contracts.DistinctBy(c => c.ContractId))
        {
            var (kind, due) = contract switch
            {
                { Status: "outstanding", DateExpired: { } expiry } => ("contract_expires", expiry),
                { Status: "in_progress", Type: "courier", DateAccepted: { } accepted, DaysToComplete: > 0 and <= 365 }
                    => ("contract_due", accepted.AddDays(contract.DaysToComplete)),
                _ => ("", default(DateTime))
            };
            if (kind.Length == 0 || kind == "contract_expires" && due <= now) continue;
            items.Add(new(kind, due, Subject: string.IsNullOrWhiteSpace(contract.Title) ? $"#{contract.ContractId}" : contract.Title));
        }
        return (items, complete && contracts.Select(c => c.ContractId).Distinct().Count() == contracts.Count);
    }

    private static readonly Regex WarId = new(@"^\s*warID:\s*(\d+)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private async Task<(IReadOnlyList<Deadline>, bool)?> WarsAsync(StoredCharacter who, CancellationToken stop)
    {
        var notes = await _me.GetAsync<List<NotificationRow>>(who, "notifications", stop);
        if (notes is null) return null;
        var first = !_seenNotifications.TryGetValue(who.GrantId, out var seen);
        seen ??= _seenNotifications[who.GrantId] = [];
        var now = Now;
        seen.IntersectWith(notes.Select(n => n.NotificationId));
        foreach (var note in notes.Where(n => n.Timestamp > now.AddHours(-2)).OrderBy(n => n.Timestamp))
            if (seen.Add(note.NotificationId) && !first && _pilot.Now.Who?.CharacterId == who.CharacterId
                && (note.Type.Contains("War") || note.Type.Contains("Attack") || note.Type.Contains("Kill") || note.Type.Contains("Structure")))
                _alerts.Raise(2, "notification", $"{note.Type} · {note.Timestamp:HH:mm} UTC",
                    facts: new AlertFacts("notification.important", Subject: note.Type,
                        Payload: new { notification_id = note.NotificationId, at = note.Timestamp }, CharacterId: who.CharacterId));

        var notices = notes.Where(n => n.Type.Contains("War", StringComparison.Ordinal))
            .OrderByDescending(n => n.Timestamp).ToArray();
        var withIds = notices.Select(n =>
            long.TryParse(WarId.Match(n.Text ?? "").Groups[1].Value, out var id) ? id : 0).ToArray();
        var ids = withIds.Where(id => id > 0).Distinct().Take(33).ToArray();
        var complete = ids.Length <= 32 && !notices.Zip(withIds).Any(pair => pair.Second <= 0
            && pair.First.Timestamp > now.AddDays(-7) &&
            (pair.First.Type.Contains("Declared", StringComparison.Ordinal) || pair.First.Type == "DeclareWar"));
        if (ids.Length == 0) return ([], complete);
        var membership = await _me.Client.GetAsync<CharacterPublicInfo>($"/characters/{who.CharacterId}/", stop);
        if (membership is null) return null;
        bool Covers(WarParty? party) => party is not null &&
            (party.CorporationId == membership.CorporationId || party.AllianceId is { } alliance && alliance == membership.AllianceId);

        var items = new List<Deadline>();
        var gameplay = new GameplayService(_me.Client);
        foreach (var id in ids.Take(32))
        {
            War? war;
            try { war = await gameplay.GetWarAsync(id, stop); }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "War {War} check failed", id);
                war = null;
            }
            if (war is null) { complete = false; continue; }
            if (war.Finished <= now || !(Covers(war.Aggressor) || Covers(war.Defender) || war.Allies.Any(Covers))) continue;
            if (war.Started > now) items.Add(new("war_starts", war.Started, Subject: $"#{id}"));
            else if (war.Finished > now) items.Add(new("war_ends", war.Finished, Subject: $"#{id}"));
            else if (war.Started is not null) items.Add(new("war_active", Subject: $"#{id}"));
        }
        return (items, complete);
    }

    private static AlertDelivery DeadlineDelivery(StoredCharacter who, string key, string title, DateTime due, DateTime observed, string? place = null)
        => new($"deadline:{who.CharacterId}:{key}:{due.Ticks}", 1, title, who.CharacterId, who.Name,
            place, observed, due, due, AwayAlerts.Deadlines, Deadline: due);
}
