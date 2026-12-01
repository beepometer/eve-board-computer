using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;

namespace EveBoardComputer.Computer;

public sealed partial class GameLogFeature
{
    private const string AbyssTimer = "abyss.timer", AbyssPace = "abyss.pace", AbyssBoundary = "abyss.boundary";
    private static readonly ConditionalWeakTable<SdeLite, HashSet<string>> AbyssNpcNames = new();

    internal static bool IsAbyssAlert(string? rule) => rule is AbyssTimer or AbyssPace or AbyssBoundary;

    internal bool IsAbyssAlertCurrent(AlertDelivery delivery)
    {
        var fix = FixFor(delivery.PilotId);
        var live = fix.Who is { } who
            ? _fights.GetValueOrDefault(who.CharacterId)
            : IsFollowed(delivery.PilotId) ? _local : null;
        return live?.Abyss is { } visit && (fix.Who is null || fix.Who.GrantId == live.Grant)
            && visit.System == delivery.FromSystem && delivery.Observed >= visit.Entry && Now < visit.Deadline
            && (fix.SystemId == visit.System || fix.SystemChangedAt is not { } changed || changed <= visit.Entry);
    }

    private void TickAbyss()
    {
        var now = Now;
        var fixes = _pilot is PilotTracker tracker ? tracker.Pilots() : [_pilot.Now];
        foreach (var fix in fixes)
            if (fix.Who is { } who) TickPilot(who.CharacterId, fix);
        if (_pilot.Now is { Who: null } localFix && Interlocked.Read(ref _localLogPilot) is > 0 and var local)
            TickPilot(local, localFix);

        void TickPilot(long pilot, PilotFix fix)
        {
            if (fix.Who is not null && !_fights.ContainsKey(pilot) && !AbyssHistory.IsPocket(fix.Sde, fix.SystemId)) return;
            var live = LiveFor(fix);
            SyncAbyssPosition(live, fix, SessionOf(pilot), now, ActiveRun(pilot, now));
            if (live.Abyss is not { } visit || !_settings.Current.CombatAlerts || now >= visit.Deadline) return;
            if (visit.Timer(now) is { } timer)
            {
                var (minutes, priority, expires) = timer;
                var unit = minutes == 1 ? "minute" : "minutes";
                RaiseAbyss(fix, pilot, visit, AbyssTimer, priority, $"Abyss. {minutes} {unit} left.", now, expires, minutes);
            }
            if (visit.Pace(now))
                RaiseAbyss(fix, pilot, visit, AbyssPace, 1, "Abyss. Behind pace.",
                    now, now.AddSeconds(10), visit.Room);
        }
    }

    // The persisted run keeps the real entry time when the Board restarts mid-run.
    private (DateTime Start, int Room, DateTime? RoomStart)? ActiveRun(long pilot, DateTime now)
    {
        try { return _abyss?.ActiveRun(pilot, now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void SyncAbyssPosition(LivePilot live, PilotFix fix, PilotSession session, DateTime through,
        (DateTime Start, int Room, DateTime? RoomStart)? run = null)
    {
        if (fix.SystemChangedAt is { } at && at <= through && fix.SystemId > 0 &&
            (live.Abyss is not null || AbyssHistory.IsPocket(fix.Sde, fix.SystemId)
                || AbyssHistory.IsPocket(fix.Sde, fix.PreviousSystemId)) && at > live.AbyssPositionAt)
        {
            MoveAbyss(live, fix, fix.PreviousSystemId, fix.SystemId, at, run);
            if (fix.SystemName is { } name) session.ObservePosition(name, at, fix.Docked == true);
        }
        // A new log file starts with a fresh session even when the pilot stayed in the pocket.
        if (live.Abyss is { } visit && visit.Entry <= through && fix.Sde?.Systems.GetValueOrDefault(visit.System) is { } pocket)
            session.ObservePosition(pocket.Name, visit.Entry, docked: false);
    }

    private void MoveAbyss(LivePilot live, PilotFix fix, long from, long system, DateTime at,
        (DateTime Start, int Room, DateTime? RoomStart)? run = null)
    {
        if (at < live.AbyssPositionAt) return;
        var pocket = AbyssHistory.IsPocket(fix.Sde, system);
        if (live.Abyss is null && !pocket) return;
        if (live.Abyss is { } visit && visit.System != system)
            EndAbyss(live, fix, visit, at, at >= visit.Deadline || visit.Origin is { } origin && origin != system
                ? AbyssOutcome.LikelyLost : AbyssOutcome.Left);
        live.AbyssPositionAt = at;
        if (pocket && live.Abyss is null)
        {
            SealFight(live, null);
            // Trust the recorded entry only when it precedes this sighting by less than a run.
            AbyssVisit opened = run is { } r && r.Start <= at && at - r.Start < TimeSpan.FromMinutes(20)
                ? new(system, r.Start, r.Room, r.RoomStart)
                : new(system, at);
            if (from > 0 && !AbyssHistory.IsPocket(fix.Sde, from)) opened.Origin = from;
            lock (live.Fight)
                if (live.Fight.Ship is { } ship && fix.Sde?.Types.GetValueOrDefault(ship.TypeId ?? 0)?.GroupId != ThreatField.CapsuleGroup)
                    opened.EntryShipId = ship.ItemId;
            if (_settings.Current.CombatAlerts)
                opened.EntryShip = ReadAbyssShip(fix, ReadShip);
            live.Abyss = opened;
        }
    }

    private void ObserveAbyssLine(LivePilot live, PilotFix fix, long pilot, LogLine line, List<PilotSession.Event> events)
    {
        foreach (var e in events)
        {
            if (e.Move is { } move && fix.Sde?.SystemByName.TryGetValue(move.To, out var system) == true)
            {
                var from = move.From is { } origin ? fix.Sde.SystemByName.GetValueOrDefault(origin) : 0;
                if (live.Abyss is { } entered && entered.System == system && entered.Entry <= move.At
                    && move.At == live.AbyssPositionAt && from > 0 && !AbyssHistory.IsPocket(fix.Sde, from))
                    entered.Origin = from;
                MoveAbyss(live, fix, from, system, move.At, ActiveRun(pilot, move.At));
            }
        }
        if (live.Abyss is not { } visit || line.Time < visit.Entry) return;
        if (line.Category != "combat")
        {
            if (AbyssDeath().IsMatch(line.Text))
                EndAbyss(live, fix, visit, line.Time, AbyssOutcome.Lost);
            // A dock can be the clone station. Wait for position before classifying it.
            else if (AbyssOriginExit().IsMatch(line.Text))
                EndAbyss(live, fix, visit, line.Time,
                    line.Time >= visit.Deadline ? AbyssOutcome.LikelyLost : AbyssOutcome.Left);
            else if (AbyssRoomEntry().IsMatch(line.Text))
                visit.EnterRoom(line.Time);
            return;
        }

        var hit = GamelogAnalyzer.TryReadHit(line.Text);
        if (hit is { Incoming: true, Amount: > 0, Actor: "Unstable Abyssal Depths" })
        {
            if (_settings.Current.CombatAlerts && visit.Boundary(line.Time, Now))
                RaiseAbyss(fix, pilot, visit, AbyssBoundary, 2, "Outside boundary. Move in.",
                    line.Time, line.Time.AddSeconds(10), line.Time.Ticks);
            return;
        }

        var actor = hit?.Actor ?? CombatLogEffect.Parse(line.Text)?.Source;
        if (actor is not null && (actor is "Karybdis Tyrannos" or "Scylla Tyrannos"
            || fix.Sde is { } sde && AbyssNpcNames.GetValue(sde, map => map.Types
                .Where(t => AbyssHistory.IsNpc(map, t.Key)).Select(t => t.Value.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)).Contains(actor)))
            visit.ObserveHostile(line.Time, actor);
    }

    private void EndAbyss(LivePilot live, PilotFix fix, AbyssVisit visit, DateTime at, AbyssOutcome outcome)
    {
        live.Abyss = null;
        if (at > live.AbyssPositionAt) live.AbyssPositionAt = at;
        var survived = outcome == AbyssOutcome.LikelyLost && visit.EntryShip is not null
            ? ReadAbyssShip(fix, (who, ct) => SurvivedAbyss(visit, fix, who, at, ct)) : null;
        SealFight(live, null, new(at, outcome, survived));
        if (outcome != AbyssOutcome.Left) live.InvalidateProfile(at);
    }

    private Task<T>? ReadAbyssShip<T>(PilotFix fix, Func<StoredCharacter, CancellationToken, Task<T>> read)
    {
        if (fix.Who is not { } who || !who.Scopes.Contains("esi-location.read_ship_type.v1")) return null;
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _settings.TryStartEngineWork(async stop =>
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(1), _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, budget.Token);
            try { result.TrySetResult(await read(who, linked.Token)); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            finally { result.TrySetCanceled(); }
        }, _logger) ? result.Task : null;
    }

    private async Task<bool> SurvivedAbyss(AbyssVisit visit, PilotFix fix, StoredCharacter who, DateTime at, CancellationToken ct)
    {
        var before = await visit.EntryShip!.WaitAsync(ct);
        var entryShip = before?.ObservedAt?.UtcDateTime is { } seen && seen >= visit.Entry.AddSeconds(-30) && seen < at
            ? before.Data : null;
        if (entryShip is not null && fix.Sde?.Types.GetValueOrDefault(entryShip.ShipTypeId)?.GroupId == ThreatField.CapsuleGroup)
            return false;
        if ((entryShip?.ShipItemId ?? visit.EntryShipId) is not (> 0 and var ship)) return false;
        while (!ct.IsCancellationRequested)
        {
            var after = await ReadShip(who, ct);
            if (after?.ObservedAt is not { } observed) return false;
            if (observed.UtcDateTime > at)
                return after.Data?.ShipItemId == ship && FixFor(who.CharacterId).Who?.GrantId == who.GrantId;
            // A cached response from before departure cannot establish survival.
            var delay = after.FreshUntil?.UtcDateTime - Now ?? TimeSpan.Zero;
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(2), _time, ct);
        }
        return false;
    }

    private Task<EsiPage<CharShip>?> ReadShip(StoredCharacter who, CancellationToken ct)
        => CharacterDataService.TryReadAsync(() => _me.GetPageAsync<CharShip>(who, "ship", ct), ct);

    private void RaiseAbyss(PilotFix fix, long pilot, AbyssVisit visit, string rule, int priority, string text,
        DateTime observed, DateTime expires, long suffix)
    {
        var place = fix.Sde?.Systems.GetValueOrDefault(visit.System)?.Name;
        var delivery = new AlertDelivery($"{rule}:{pilot}:{visit.Entry.Ticks}:{suffix}", priority + 1, text,
            pilot, fix.Who?.Name ?? "Pilot", place, observed, expires, expires, FromSystem: visit.System);
        var speech = fix.Who is { } who && !IsFollowed(pilot) ? $"{who.Name}. {text}" : text;
        _alerts.Raise(priority, "combat", text, speech, facts: new AlertFacts(rule,
            SystemId: visit.System, Subject: place, CharacterId: pilot), delivery: delivery);
    }

    internal sealed class AbyssVisit(long system, DateTime entry, int room = 0, DateTime? roomStart = null)
    {
        internal long System { get; } = system;
        internal DateTime Entry { get; } = entry;
        internal long? Origin { get; set; }
        internal long? EntryShipId { get; set; }
        internal Task<EsiPage<CharShip>?>? EntryShip { get; set; }
        internal DateTime Deadline { get; } = entry.AddMinutes(20);
        internal int Room { get; private set; } = room is >= 1 and <= 3 ? room : 1;

        private int _lastMinutes = int.MaxValue;
        private int _pacedRoom;
        private DateTime? _lastHit;
        private bool _boundaryWarned;
        private DateTime _roomEntry = room is >= 1 and <= 3 && roomStart is { } rs && rs >= entry ? rs : entry;
        private DateTime? _lastHostile;
        private DateTime? _rosterCheckUntil;
        private readonly HashSet<string> _roomHostiles = new(StringComparer.OrdinalIgnoreCase);

        internal (int Minutes, int Priority, DateTime Expires)? Timer(DateTime now)
        {
            var minutes = (Deadline - now).TotalMinutes switch { <= 0 => 0, <= 1 => 1, <= 2 => 2, <= 5 => 5, _ => 0 };
            if (minutes == 0 || minutes >= _lastMinutes) return null;
            _lastMinutes = minutes;
            // A late first sighting (e.g. after a restart) says the real time left, not the bucket.
            var left = Math.Min(minutes, (int)Math.Ceiling((Deadline - now).TotalMinutes));
            return minutes switch
            {
                5 => (left, 0, Deadline.AddMinutes(-2)),
                2 => (left, 1, Deadline.AddMinutes(-1)),
                _ => (1, 2, Deadline)
            };
        }

        internal bool Pace(DateTime now)
        {
            // Budget two minutes per remaining room, including the room in progress.
            if (Room == _pacedRoom || now >= Deadline || Deadline - now >= TimeSpan.FromMinutes(2 * (4 - Room)))
                return false;
            _pacedRoom = Room;
            return true;
        }

        internal void EnterRoom(DateTime at)
        {
            if (Room >= 3 || at <= _roomEntry || at < _lastHostile) return;
            Room++;
            _roomEntry = at;
            _lastHostile = at;
            _rosterCheckUntil = null;
            _roomHostiles.Clear();
        }

        internal void ObserveHostile(DateTime at, string actor)
        {
            if (Room >= 3 || at < _lastHostile) return;
            // Require both a lull and a new hostile. Some rooms share NPC types.
            if (_roomHostiles.Count > 0 && at - _lastHostile >= TimeSpan.FromSeconds(45))
                _rosterCheckUntil = at.AddSeconds(30);
            if (at <= _rosterCheckUntil && !_roomHostiles.Contains(actor))
                EnterRoom(at);
            _roomHostiles.Add(actor);
            _lastHostile = at;
        }

        internal bool Boundary(DateTime hit, DateTime now)
        {
            if (hit < _lastHit || hit > now || now >= Deadline) return false;
            if (_lastHit is null || hit - _lastHit >= TimeSpan.FromSeconds(30)) _boundaryWarned = false;
            _lastHit = hit;
            if (_boundaryWarned || now - hit >= TimeSpan.FromSeconds(10)) return false;
            _boundaryWarned = true;
            return true;
        }
    }

    [GeneratedRegex(@"^(?:Your ship (?:has been |was )?destroyed(?: in (?:the )?Abyssal Deadspace)?|You died in (?:the )?Abyssal Deadspace)[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex AbyssDeath();

    [GeneratedRegex(@"^(?:You (?:jump|jumped|have jumped|pass|passed) through (?:the )?Origin Conduit|You (?:have )?successfully exited (?:the )?Abyssal Deadspace)[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex AbyssOriginExit();

    [GeneratedRegex(@"^(?:You (?:jump|jumped|have jumped|pass|passed) through (?:the )?Transfer Conduit|Transfer Conduit jump complete)[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex AbyssRoomEntry();
}
