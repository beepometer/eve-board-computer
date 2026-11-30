using System.Threading.Channels;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>What to do with the remembered route from eve_set_destination.</summary>
/// <param name="DestinationSystemId">The destination's solar system (a station's or structure's system).</param>
/// <param name="Systems">The planned systems, origin first, when the caller has them; else the engine plans over the stargate map.</param>
/// <param name="Clear">Forget the route.</param>
public sealed record RouteRequest(long DestinationSystemId, bool AddWaypoint = false, bool First = false, List<long>? Systems = null,
    bool Clear = false, string? DestinationName = null, bool WatchOnly = false, long? WaypointId = null,
    Guid? StopRerouteId = null, bool RequireFollowed = false, string Actor = "You", WriteSource AttributionSource = WriteSource.Manual,
    bool AllowInsecureRoute = false);

/// <summary>
/// Checks upcoming gates on watched routes and reroutes app-set waypoints around likely camps.
/// </summary>
public sealed partial class RouteFeature : IBoardFeature
{
    private readonly SettingsStore _settings;
    private readonly WriteReceipts? _receipts;
    private readonly AlertBus _alerts;
    private readonly PilotTracker _pilot;
    private readonly KillfeedFeature _killfeed;
    private readonly HazardPriorFeature? _hazardFeature;
    private readonly HazardPriorStore? _hazard;
    private readonly TimeProvider _time;
    private readonly ChatIntelFeature? _chat;
    private readonly WarningLeadTime? _leadTime;
    private PilotTracker.Movement? _lastCrossing;
    private bool _watchOnly;
    private readonly ChannelReader<PilotTracker.Movement> _moves;
    private readonly object _routeGate = new();
    private string? _destination;
    private (long Id, string Actor, WriteSource Source)? _unwatchedDestination;
    private string? _failure;
    private string? _ended;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public RouteFeature(SettingsStore settings, AlertBus alerts, PilotTracker pilot, KillfeedFeature killfeed,
        HazardPriorFeature? hazardFeature = null, HazardPriorStore? hazard = null, TimeProvider? time = null,
        ChatIntelFeature? chat = null, ComputerOptions? options = null, CharacterDataService? characters = null,
        Microsoft.Extensions.Logging.ILogger<RouteFeature>? logger = null, WriteReceipts? receipts = null,
        UniverseService? universe = null)
    {
        _settings = settings;
        _receipts = receipts;
        _alerts = alerts;
        _pilot = pilot;
        _moves = pilot.ObserveMoves().Reader;
        _killfeed = killfeed;
        _hazardFeature = hazardFeature;
        _hazard = hazard;
        _time = time ?? TimeProvider.System;
        _chat = chat;
        _characters = characters;
        _universe = universe;
        _logger = logger;
        if (chat is not null) chat.GateWarning += RecordChatWarning;
        _leadTime = options is null ? null : new(options.Folder);
        _routeFolder = options?.Folder;
        killfeed.WarnRouteCamp = WarnCampOnRoute;
        killfeed.BackfillRouteSystems = BackfillRouteSystems;
        pilot.CharacterChanged += FollowNewPilot;
    }

    public string Name => "route";

    internal WarningLeadTime.Summary LeadTimeSummary()
    {
        lock (_routeGate) return _leadTime?.ReadSummary() ?? new(0, 0, Available: false);
    }

    public RouteWatch Watch { get; } = new();

    private List<long>? Plan(long from, long to, bool secure)
    {
        var fix = _pilot.Now;
        return fix.Sde is { } sde
            ? Galaxy.Route(sde, from, to, secure, from == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null)
            : null;
    }

    internal sealed record WatchedRoute(string Destination, string State, int? JumpsLeft, List<string> Ahead,
        List<GateReport> Reports, string? Issue, bool WatchOnly, long? DestinationId = null)
    {
        internal bool AutoRerouteStopped { get; init; }
        internal string? SetBy { get; init; }
        internal int Passed { get; init; }
        internal bool[] Checked { get; init; } = [];
    }

    private void Reset()
    {
        lock (_routeGate)
        {
            Watch.Clear();
            _leadTime?.Reset();
            _lastCrossing = null;
            _watchOnly = false;
            _destination = _failure = _ended = null;
            _unwatchedDestination = null;
            ForgetWaypoints();
        }
    }

    /// <summary>Arm or clear a local watch. For EVE waypoints, arm after the write succeeds.</summary>
    public object Apply(RouteRequest request)
    {
        lock (_routeGate)
        {
            var fix = _pilot.Now;
            FollowMoves(Now, fix);
            var destination = request.Clear ? _destination : request.DestinationName ?? SystemName(fix, request.DestinationSystemId);
            var destinationId = request.Clear ? DestinationId(Watch.Current) : request.DestinationSystemId;
            try { ApplyWatch(request, fix); }
            catch (ArgumentException)
            {
                RecordWatch(request.Actor, request.AttributionSource, fix.Who?.CharacterId, destinationId, destination, "Failed");
                throw;
            }
            if (request.Clear || request.DestinationSystemId != 0 || request.DestinationName is not null)
            {
                SaveRoute(fix.Who?.CharacterId);
                RecordWatch(request.Actor, request.AttributionSource, fix.Who?.CharacterId, destinationId, destination,
                    request.Clear ? "Watch cleared" : _failure is null ? "Watch set" : "Watch unavailable");
            }
            return Status();
        }
    }

    private void ApplyWatch(RouteRequest request, PilotFix fix)
    {
        var now = Now;
        if (request.Clear) Reset();
        else if (request.DestinationSystemId != 0 || request.DestinationName is not null)
        {
            var name = request.DestinationName ?? SystemName(fix, request.DestinationSystemId);
            var path = request.Systems;
            if (path is { Count: > 1 } && (path.Skip(1).SkipLast(1).Contains(Galaxy.Zarzakh)
                || (path[0] == Galaxy.Zarzakh && fix.ZarzakhLock is { } gate && path[1] != gate.ExitSystem)))
                path = null;
            var issue = request.DestinationSystemId == 0 || fix.Sde is { } sde && !sde.Systems.ContainsKey(request.DestinationSystemId)
                ? "Destination system unknown" : null;
            var previous = Watch.Current;
            if (request.WatchOnly && request.Systems is not null && (fix.SystemId == 0 || path is not { Count: > 1 }
                || path[0] != fix.SystemId || path[^1] != request.DestinationSystemId
                || fix.Sde is not { } map || path.Zip(path.Skip(1)).Any(jump =>
                    map.Gates.GetValueOrDefault(jump.First)?.Contains(jump.Second) != true)))
                throw new ArgumentException("Pilot location or route changed.");
            _leadTime?.Reset();
            ForgetWaypoints();
            _unwatchedDestination = null;
            _watchOnly = request.WatchOnly;
            if (issue is null && Watch.Set(fix.SystemId, request.DestinationSystemId, request.AddWaypoint,
                request.First, path, Plan, now, request.WatchOnly, request.Actor, request.AttributionSource) is null)
                issue = "No stargate route";

            if (issue is not null)
            {
                Watch.Clear();
                _destination = name;
            }
            else if (!request.AddWaypoint || !request.First || previous is null or { WatchOnly: true })
                _destination = name;
            _failure = issue;
            _ended = null;
            _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
        }
    }

    private long? DestinationId(RouteWatch.State? route)
        => _waypoints?.LastOrDefault()?.Id ?? route?.Destinations.LastOrDefault() ?? _unwatchedDestination?.Id;

    private static string SystemName(PilotFix fix, long id) => fix.Sde?.Systems.GetValueOrDefault(id)?.Name ?? id.ToString();

    private string State(PilotFix fix, RouteWatch.State? route)
    {
        var config = _settings.Current;
        if (_failure is not null) return "unavailable";
        if (route is null) return _ended ?? "idle";
        if (!config.Enabled || !config.Killfeed) return "paused";
        if (route.Systems.Count == 0 || fix.SystemId == 0 || fix.Sde is null) return "pending";
        if (!route.Following) return "off_route";
        if (route.Here != fix.SystemId) return Watch.PositionPending(fix.SystemId) ? "pending" : "off_route";
        return route.JumpsLeft == 0 ? "arrived" : "watching";
    }

    /// <summary>The remembered route for the tools.</summary>
    public object Status()
    {
        lock (_routeGate)
        {
            var now = Now;
            var fix = _pilot.Now;
            if (_restorePending && Watch.Current is null) FollowMoves(now, fix);
            string Sys(long id) => SystemName(fix, id);
            var s = Watch.Current;
            var state = State(fix, s);
            return new
            {
                watching = state == "watching",
                state,
                pilot_id = fix.Who?.CharacterId,
                trip_id = s is { JumpsLeft: > 0, Following: true } && s.TripId != Guid.Empty && s.Here == fix.SystemId ? s.TripId : (Guid?)null,
                destination = _destination,
                destination_id = DestinationId(s),
                issue = _failure,
                auto_reroute = _managedRouteId is { } id ? new
                {
                    route_id = id, enabled = _settings.Current.AutoReroute && !_autoStopped, stopped = _autoStopped
                } : null,
                reroute = RerouteViewLocked(fix),
                route = s is null ? null : new
                {
                    destination = _destination ?? Sys(s.Destinations[^1]),
                    waypoints = s.Destinations.Count > 1 ? s.Destinations.SkipLast(1).Select(Sys).ToList() : null,
                    jumps_left = s.Following && s.Here == fix.SystemId && s.Systems.Count > 0 ? (int?)s.JumpsLeft : null,
                    following = s.Following,
                    planned = s.Source,
                    watch_only = s.WatchOnly,
                    preference = s.Secure ? "safer" : "shorter",
                    set_at = s.SetAt,
                    ahead = Watch.Ahead(5).Select(l => new { jumps = l.Jumps, system = Sys(l.System), usually = _hazard?.Get(l.System)?.Usually(now) }).ToList()
                }
            };
        }
    }

    internal sealed record PhoneWatch(WatchedRoute? View, RerouteState? Reroute, int? WatchCrossing);

    internal PhoneWatch PhoneRoute(PilotFix fix, WatchMatch? match = null)
    {
        lock (_routeGate)
        {
            int? crossing = null;
            if (match is not null && Watch.Current is { } route)
                for (var i = route.Index; i < route.Systems.Count - 1; i++)
                {
                    var from = route.Systems[i];
                    var to = route.Systems[i + 1];
                    if ((from, to) != (match.System, match.Other) && (from, to) != (match.Other, match.System)) continue;
                    crossing = i - route.Index + 1;
                    break;
                }
            return new(View(fix, phoneHorizon: Math.Max(4, crossing ?? 0)), RerouteViewLocked(fix), crossing);
        }
    }

    internal WatchedRoute? View(PilotFix fix, int? phoneHorizon = null)
    {
        lock (_routeGate)
        {
            var route = Watch.Current;
            var state = State(fix, route);
            if (route is null)
                return state == "idle" || _destination is null ? null
                    : new(_destination, state, null, [], [], _failure, _watchOnly, DestinationId(null))
                    {
                        SetBy = WriteReceipt.AssistantActor(_unwatchedDestination?.Source ?? WriteSource.Unknown, _unwatchedDestination?.Actor)
                    };
            var sde = fix.Sde;
            var watching = state == "watching" && sde is not null;
            var now = Now;
            var horizon = fix.ConfirmedDocked(now) ? route.JumpsLeft : 3;
            return new(_destination ?? SystemName(fix, route.Destinations[^1]), state,
                watching ? route.JumpsLeft : null,
                watching ? RouteWatch.Ahead(route, phoneHorizon is not null ? route.JumpsLeft : 3)
                    .Select(l => SystemName(fix, l.System)).ToList() : [],
                watching ? Evidence(route, fix, sde!, now, phoneHorizon is { } preview ? Math.Max(horizon, preview) : 3) : [],
                null, route.WatchOnly, DestinationId(route))
            {
                AutoRerouteStopped = _managedRouteId is not null && _autoStopped,
                SetBy = phoneHorizon is not null && route.AttributionSource == WriteSource.Manual
                    ? "You" : WriteReceipt.AssistantActor(route.AttributionSource, route.SetBy),
                Passed = route.Index,
                Checked = phoneHorizon is not null && watching ? CheckedCrossings(route, horizon, now) : []
            };
        }
    }

    private bool[] CheckedCrossings(RouteWatch.State route, int horizon, DateTime now)
    {
        var systems = route.Systems.Skip(route.Index).Take(horizon + 1).ToArray();
        var from = now.AddMinutes(-45);
        var through = now - KillfeedFeature.Freshness;
        if (_killfeed.Covers(systems, from, through))
            return Enumerable.Repeat(true, systems.Length - 1).ToArray();

        return systems.Zip(systems.Skip(1), (start, end) => _killfeed.Covers([start, end], from, through)).ToArray();
    }

    private List<GateReport> Evidence(RouteWatch.State route, PilotFix fix, SdeLite sde, DateTime now, int horizon)
    {
        var legs = RouteWatch.TravelLegs(route.Systems, route.Index, horizon).ToList();
        var reports = _killfeed.GateReports(legs, sde, now);
        if (_settings.Current.ChatIntel && _chat is not null)
            foreach (var chat in _chat.Gates(fix.Who?.CharacterId, now))
                foreach (var leg in legs.Where(l => l.System == chat.System && (l.Prev == chat.Other || l.Next == chat.Other)))
                    reports.Add(new(SystemName(fix, chat.System), $"{SystemName(fix, chat.Other)} gate", leg.Jumps,
                        leg.Prev == chat.Other ? "arrival" : "departure", chat.Hostile ? "intel_report" : "intel_clear",
                        chat.At, chat.Observed, chat.Channel, chat.Message));

        if (_lastCrossing is { At: { } at } crossing && crossing.To == fix.SystemId
            && route.Index > 0 && route.Systems[route.Index - 1] == crossing.From
            && now - at < TimeSpan.FromMinutes(20))
            reports.Add(new(SystemName(fix, crossing.To), $"{SystemName(fix, crossing.From)} gate", 0,
                "arrival", "crossing", at, crossing.Observed, "Own log", ""));
        return reports;
    }

    private void RecordChatWarning(ChatIntelFeature.GateIntel report, Alert alert)
    {
        if (!_settings.Current.WarningLeadTime) return;
        _pilot.ForCharacter(null, fix =>
        {
            if (fix.Who?.CharacterId != report.Pilot) return false;
            lock (_routeGate)
            {
                FollowMoves(Now, fix);
                if (Watch.Current is { } route && State(fix, route) == "watching"
                    && RouteWatch.TravelLegs(route.Systems, route.Index, 3)
                        .FirstOrDefault(l => l.System == report.System && (l.Prev == report.Other || l.Next == report.Other)) is { } leg)
                    RecordWarning(fix, leg, leg.Prev == report.Other ? "arrival" : "departure",
                        report.Channel, report.At, report.Observed, alert);
            }
            return true;
        });
    }

    private void RecordWarning(PilotFix fix, RouteWatch.Leg leg, string side, string source, DateTime at,
        DateTime? received, Alert? alert)
    {
        if (alert is not null && _settings.Current.WarningLeadTime)
            _leadTime?.Record(fix, leg, side, source, at, received, alert.Time, _lastCrossing);
    }

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _time, stop);
            Step();
            await CheckRerouteAsync(stop);
        }
    }

    /// <summary>One look: follow a jump, then check the gates ahead.</summary>
    internal void Step() => _pilot.ForCharacter(null, fix =>
    {
        lock (_routeGate)
            CheckGates(fix);
        return true;
    });

    private void CheckGates(PilotFix fix)
    {
        var now = Now;
        FollowMoves(now, fix);
        if (Watch.Current is not { } route || State(fix, route) != "watching" || fix.Sde is not { } sde) return;
        var threats = _killfeed.Threats;
        var camps = threats.Camps(now);
        var kills = threats.Recent(now - TimeSpan.FromMinutes(20));
        foreach (var leg in RouteWatch.TravelLegs(route.Systems, route.Index, 3))
        {
            bool OnPath(long gate) => leg.Side(sde, gate) is not null;
            var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
            var ahead = leg.Jumps switch { 1 => "one jump", 2 => "two jumps", _ => "three jumps" };
            // Warned once when first seen ahead, and again just before the jump into it
            var stage = leg.Jumps == 1 ? "next" : "ahead";

            var legCamps = camps.Where(c => c.SystemId == leg.System && c.Probability >= 0.5 && OnPath(c.GateId)).ToList();
            foreach (var camp in legCamps)
                WarnCamp(camp, leg, sde, fix, route);

            if (leg.Jumps == 0) continue;
            var gateKills = kills.Where(k => k.SystemId == leg.System && !k.Pod && k.GateId is { } g && OnPath(g))
                .GroupBy(k => k.GateId!.Value);
            foreach (var onGate in gateKills)
            {
                if (legCamps.Any(c => c.GateId == onGate.Key)) continue;
                var last = onGate.Last();
                var gate = _killfeed.GateName(last.GateId!.Value);
                var side = leg.Side(sde, onGate.Key);
                var minutes = Math.Max(0, (int)Math.Round((now - last.Time).TotalMinutes));
                var p = camps.FirstOrDefault(c => c.GateId == last.GateId)?.Probability;
                var alert = _alerts.Raise(1, "intel",
                    $"Gate kill on {gate} in {system}, {ahead} ahead on your route: {last.Victim} {minutes} minutes ago by {last.Attackers.Count} pilots (your {side} gate).",
                    $"Gate kill on {gate} in {system}, {ahead} ahead.",
                    key: $"route-kill:{last.GateId}:{stage}", cooldown: TimeSpan.FromMinutes(15),
                    facts: new AlertFacts("route.gate_kill_ahead", p, leg.System, gate,
                        new { gate_id = last.GateId, jumps = leg.Jumps, side, kills = onGate.Count(), minutes_ago = minutes, last_kill = last.Time, route = Watch.Current?.Source }, fix.Who?.CharacterId));
                RecordWarning(fix, leg, side!, "Killmails", last.Time, last.Received, alert);
            }
        }
    }

    private void FollowMoves(DateTime now, PilotFix fix)
    {
        var original = Watch.Current;
        var saved = _managedRouteId is not null || original is { WatchOnly: true };
        if (original is { } old && now - old.LastMove > RouteWatch.Idle) Reset();
        while (_moves.TryRead(out var move))
        {
            if (move.CharacterId != fix.Who?.CharacterId || fix.Sde is null) continue;
            if (move.GateCrossing)
            {
                _lastCrossing = move;
                if (_settings.Current.WarningLeadTime) _leadTime?.Move(move);
            }
            var previous = Watch.Current;
            var change = Watch.Moved(move, Plan);
            if (change != RouteWatch.Change.None) AlignWaypoints(previous, Watch.Current);
            if (change == RouteWatch.Change.Unreachable) _failure = "No stargate route";
            if (change == RouteWatch.Change.Left) _ended = "off_route";
            if (change == RouteWatch.Change.Arrived)
            {
                _ended = "arrived";
                if (previous is { Following: true, JumpsLeft: > 0 } && previous.Systems[^1] == move.To)
                    _leadTime?.RouteCompleted(move with { From = previous.Systems[^2] });
            }
            if (change is not RouteWatch.Change.None) _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
        }
        RestoreRoute(_pilot.Now, now);
        if (!_settings.Current.WarningLeadTime) _leadTime?.Reset();
        else _leadTime?.Prune(now, Watch.Current);
        if (fix.ZarzakhLock is { } gate && Watch.RestrictZarzakhDeparture(gate.ExitSystem, Plan))
        {
            if (Watch.Current is null) _ended = "off_route";
            _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
            _leadTime?.Prune(now, Watch.Current);
        }
        if (saved && original != Watch.Current) SaveRoute(fix.Who?.CharacterId);
    }

    private bool WarnCampOnRoute(ThreatField.Camp camp, long? characterId) => _pilot.ForCharacter(null, fix =>
    {
        if (fix.Who?.CharacterId != characterId) return false;
        lock (_routeGate)
        {
            FollowMoves(Now, fix);
            if (Watch.Current is not { } route || State(fix, route) != "watching" || fix.Sde is not { } sde)
                return false;
            var leg = RouteWatch.TravelLegs(route.Systems, route.Index, 3)
                .FirstOrDefault(l => l.System == camp.SystemId && l.Side(sde, camp.GateId) is not null);
            return leg is not null && WarnCamp(camp, leg, sde, fix, route);
        }
    });

    private AlertDelivery? NextGateDelivery(ThreatField.Camp camp, RouteWatch.Leg leg, SdeLite sde, PilotFix fix, RouteWatch.State route)
    {
        var now = Now;
        var end = camp.LastKill.AddMinutes(5);
        if (camp.Probability < 0.7 || camp.LastKill > now || end <= now || fix.Who is not { } pilot)
            return null;

        var next = route.Systems[route.Index + 1];
        var side = leg.Side(sde, camp.GateId);
        if (!(leg.Jumps == 0 && leg.System == fix.SystemId && leg.Next == next && side == "departure"
            || leg.Jumps == 1 && leg.System == next && leg.Prev == fix.SystemId && side == "arrival"))
            return null;

        var smartbombs = camp.Smartbombs && _killfeed.Threats.Recent(now.AddMinutes(-5)).Any(k =>
            k.GateId == camp.GateId && k.Time <= now && k.Attackers.Any(a => a.Smartbomb));
        var place = $"{_killfeed.GateName(camp.GateId)} · {sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString()}";
        var expires = now.AddSeconds(30);
        return new($"gate:{pilot.CharacterId}:{camp.GateId}", smartbombs ? 2 : 1,
            smartbombs ? "Smartbombs at gate" : "Likely gate camp", pilot.CharacterId, pilot.Name, place,
            camp.LastKill, end < expires ? end : expires, end, AwayAlerts.Gate, FromSystem: fix.SystemId, NextSystem: next);
    }

    private bool WarnCamp(ThreatField.Camp camp, RouteWatch.Leg leg, SdeLite sde, PilotFix fix, RouteWatch.State route)
    {
        var delivery = NextGateDelivery(camp, leg, sde, fix, route);
        if (leg.Jumps == 0 && delivery is null) return false;
        var gate = _killfeed.GateName(camp.GateId);
        var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
        var side = leg.Side(sde, camp.GateId);
        var ahead = leg.Jumps switch { 0 => "before the jump", 1 => "one jump ahead", 2 => "two jumps ahead", _ => "three jumps ahead" };
        var stage = leg.Jumps <= 1 ? "next" : "ahead";
        var warning = delivery?.Stage == 2 ? "Smartbombs" : camp.Probability >= 0.7 ? "Camp likely" : "Possible camp";
        var alert = _alerts.Raise(camp.Probability >= 0.7 && leg.Jumps <= 2 ? 2 : 1, "intel",
            $"Camp {(camp.Probability >= 0.7 ? "likely" : "possible")} on {gate} in {system}, {ahead} on your route (your {side} gate): {camp.Reasons}.",
            $"{warning} on {gate} in {system}, {ahead}.",
            key: $"route-camp:{camp.GateId}:{stage}", cooldown: TimeSpan.FromMinutes(20),
            facts: new AlertFacts("route.camp_ahead", camp.Probability, leg.System, gate,
                new { gate_id = camp.GateId, jumps = leg.Jumps, side, kills = camp.Kills, pods = camp.Pods, pilots = camp.Pilots,
                    last_kill = camp.LastKill, smartbombs = camp.Smartbombs, route = route.Source }, fix.Who?.CharacterId), delivery: delivery);
        RecordWarning(fix, leg, side!, "Killmails", camp.LastKill, camp.Received, alert);
        return alert is not null;
    }
}
