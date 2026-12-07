using System.Collections.Concurrent;
using System.Threading.Channels;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>What to do with the remembered route from eve_set_destination.</summary>
/// <param name="DestinationSystemId">The destination's solar system (a station's or structure's system).</param>
/// <param name="Systems">The planned systems, origin first, when the caller has them; else the engine plans over the stargate map.</param>
/// <param name="Clear">Forget the route.</param>
public sealed record RouteRequest(long DestinationSystemId, bool AddWaypoint = false, bool First = false, List<long>? Systems = null,
    bool Clear = false, string? DestinationName = null, bool WatchOnly = false, long? WaypointId = null,
    Guid? StopRerouteId = null, bool RequireFollowed = false, string Actor = "You", WriteSource AttributionSource = WriteSource.Manual,
    bool AllowInsecureRoute = false, bool WaypointOnly = false, Guid? ExpectedGrant = null, Guid? ExpectedWatch = null);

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
    private readonly SdeService? _sde;
    private readonly HazardPriorFeature? _hazardFeature;
    private readonly HazardPriorStore? _hazard;
    private readonly TimeProvider _time;
    private readonly ChatIntelFeature? _chat;
    private readonly PilotRoute _local;
    private readonly ConcurrentDictionary<long, PilotRoute> _routes = new();
    private readonly ChannelReader<PilotTracker.Movement> _moves;
    private readonly object _movementGate = new();
    private readonly object _leadTimeFileGate = new();
    private readonly string? _routeFolder;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public RouteFeature(SettingsStore settings, AlertBus alerts, PilotTracker pilot, KillfeedFeature killfeed,
        HazardPriorFeature? hazardFeature = null, HazardPriorStore? hazard = null, TimeProvider? time = null,
        ChatIntelFeature? chat = null, ComputerOptions? options = null, CharacterDataService? characters = null,
        Microsoft.Extensions.Logging.ILogger<RouteFeature>? logger = null, WriteReceipts? receipts = null,
        UniverseService? universe = null, SdeService? sde = null)
    {
        _settings = settings;
        _receipts = receipts;
        _alerts = alerts;
        _pilot = pilot;
        _moves = pilot.ObserveMoves().Reader;
        _killfeed = killfeed;
        _sde = sde;
        _hazardFeature = hazardFeature;
        _hazard = hazard;
        _time = time ?? TimeProvider.System;
        _chat = chat;
        _characters = characters;
        _universe = universe;
        _logger = logger;
        _routeFolder = options?.Folder;
        _local = new(this, null);
        if (chat is not null) chat.GateWarning += (report, alert) =>
        {
            var fix = _pilot.FixFor(report.Pilot);
            if (fix.Who?.CharacterId == report.Pilot) RouteFor(fix).RecordChatWarning(report, alert, fix);
        };
        killfeed.WarnRouteCamp = (system, gate, id) =>
        {
            var fix = _pilot.FixFor(id);
            return fix.Who?.CharacterId == id && RouteFor(fix).WarnCampOnRoute(system, gate, fix);
        };
        killfeed.BackfillRouteSystems = () => ActiveRoutes().SelectMany(route => route.BackfillRouteSystems()).ToArray();
        killfeed.DetourCoverageSystems = () => ActiveRoutes().SelectMany(route => route.DetourCoverageSystems()).ToArray();
        killfeed.WatchedRouteLegs = () => ActiveRoutes().SelectMany(route => route.WatchedLegs()).ToArray();
    }

    public string Name => "route";

    private PilotRoute RouteFor(PilotFix fix) => RouteFor(fix.Who?.CharacterId);

    private PilotRoute RouteFor(long? id) => id is { } pilotId
        ? _routes.GetOrAdd(pilotId, key => new(this, key)) : _local;

    private PilotRoute[] ActiveRoutes()
    {
        var routes = _pilot.Pilots().Select(RouteFor);
        return (_pilot.Now.Who is null ? routes.Prepend(_local) : routes).ToArray();
    }

    // Drain once, before any worker takes its route lock. Each pilot consumes its own moves in order.
    private void DistributeMoves()
    {
        lock (_movementGate)
            while (_moves.TryRead(out var move)) RouteFor(move.CharacterId).Moves.Enqueue(move);
    }

    internal WarningLeadTime.Summary LeadTimeSummary()
        => _local.LeadTime?.ReadSummary() ?? new(0, 0, Available: false);

    public RouteWatch Watch => RouteFor(_pilot.Now).Watch;
    internal RouteWatch WatchFor(PilotFix fix) => RouteFor(fix).Watch;

    public object Apply(RouteRequest request) => RouteFor(_pilot.Now).Apply(request);
    public object Status() => Status(_pilot.Now);
    internal object Status(PilotFix fix) => RouteFor(fix).Status();
    internal WatchedRoute? View(PilotFix fix, bool wholeRoute = false)
        => RouteFor(fix).View(fix, wholeRoute ? int.MaxValue : ImmediateCoverageCrossings);
    internal PhoneWatch PhoneRoute(PilotFix fix, WatchMatch? match = null) => RouteFor(fix).PhoneRoute(fix, match);
    internal bool IsCoverageWarningCurrent(PilotFix fix, AlertDelivery delivery) => RouteFor(fix).IsCoverageWarningCurrent(fix, delivery);
    internal bool IsCampWarningCurrent(PilotFix fix, AlertDelivery delivery, bool hold)
        => RouteFor(fix).IsCampWarningCurrent(fix, delivery, hold);
    internal bool IsArrivalCurrent(PilotFix fix, AlertDelivery delivery) => RouteFor(fix).IsArrivalCurrent(fix, delivery);

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _time, stop);
                Step();
                foreach (var route in ActiveRoutes()) route.StartRerouteCheck(stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(_routes.Values.Append(_local).Select(route => route.RerouteWorker));
        }
    }

    internal void Step()
    {
        DistributeMoves();
        var routes = ActiveRoutes();
        foreach (var route in routes) route.Step();
        if (_hazardFeature is not null && _pilot.Now.Sde is { } map)
            _hazardFeature.Want(map, routes.SelectMany(route => route.Watch.Ahead(10)).OrderBy(leg => leg.Jumps).Select(leg => leg.System));
    }

    internal sealed record WatchedRoute(string Destination, string State, int? JumpsLeft, List<string> Ahead,
        List<GateReport> Reports, string? Issue, bool WatchOnly, long? DestinationId = null)
    {
        internal Guid WatchId { get; init; }
        internal string[] Stops { get; init; } = [];
        internal bool AutoRerouteStopped { get; init; }
        internal string? SetBy { get; init; }
        internal int Passed { get; init; }
        internal string? DestinationSystem { get; init; }
        internal string? WaypointStop { get; init; }
        internal string Title => DestinationSystem ?? Destination;
        internal bool[] Checked { get; init; } = [];
        internal bool CoverageMissing => State == "watching" && Checked.Take(ImmediateCoverageCrossings).Any(covered => !covered);
    }

    internal const string NotWatching = "Not watching";
    internal const string NoCoverage = "No coverage";
    internal const string WatchEnded = "route.watch_ended";
    internal const string CoverageLost = "route.coverage_lost";
    internal const string CampWarning = "route.camp_ahead";
    internal const string ArrivedInSpace = "route.arrived_in_space";
    internal const string ArrivalTitle = "Arrived";
    internal const string ArrivalText = "In space.";
    internal const int ImmediateCoverageCrossings = 3;
    private static readonly TimeSpan CoverageVoiceDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ArrivalLifetime = TimeSpan.FromMinutes(3);

    internal sealed record GateCrossing(string System, string State, bool Checked = false, GateReport? Report = null);

    internal static GateCrossing[] NextCrossings(WatchedRoute route, RouteNotice? warning = null)
    {
        // A departure report in the current system belongs to the first crossing.
        var byCrossing = route.Reports.Where(report => report.Kind != "crossing")
            .ToLookup(report => report.Crossing);
        return route.Ahead.Select((system, index) =>
        {
            var reports = byCrossing[index + 1];
            var camp = reports.Where(report => report.IndicatesCamp)
                .OrderByDescending(report => report.ActionableCamp)
                .ThenByDescending(report => warning?.Crossing == index + 1 && report.Side == warning.CampSide)
                .ThenByDescending(report => report.At).FirstOrDefault();
            if (camp is { ActionableCamp: true })
                return new GateCrossing(system, "camp", Report: camp);
            if (warning?.Crossing == index + 1 && warning.CampSide is not null)
                return new GateCrossing(system, "camp");
            if (camp is not null)
                return new GateCrossing(system, "camp", Report: camp);
            if (reports.Where(report => report.Kind == "gate_kill").MaxBy(report => report.At) is { } kill)
                return new GateCrossing(system, "kill", Report: kill);
            var covered = index < route.Checked.Length && route.Checked[index];
            return new GateCrossing(system, covered ? "no_kills" : "unreported", covered);
        }).ToArray();
    }

    internal sealed record PhoneWatch(WatchedRoute? View, RerouteState? Reroute, int? WatchCrossing, string? WatchSystem, RouteControl? Control,
        bool AutopilotOff, bool ResumeAutopilot, bool ArrivedInSpace, RouteNotice? DetourAdvisory, CampBrakeStatus BrakeStatus);
    internal sealed record RouteControl(long PilotId, string Pilot, string Destination, Guid? StopRouteId, bool Stopped,
        int? ExtraJumps = null);

    internal RouteControl? PhoneRouteControl(PilotFix fix) => RouteFor(fix).PhoneRouteControl(fix);

    private sealed partial class PilotRoute
    {
        private readonly RouteFeature _owner;
        private readonly long? _pilotId;

        internal PilotRoute(RouteFeature owner, long? pilotId)
        {
            _owner = owner;
            _pilotId = pilotId;
            LeadTime = owner._routeFolder is { } folder ? new(folder, owner._leadTimeFileGate) : null;
        }

        private PilotFix Fix => _pilotId is { } id ? _owner._pilot.FixFor(id) : _owner._pilot.LocalFix;
        private DateTime Now => _owner.Now;
        internal readonly ConcurrentQueue<PilotTracker.Movement> Moves = new();
        internal WarningLeadTime? LeadTime { get; }
        private PilotTracker.Movement? _lastCrossing;
        private bool _watchOnly;
        private readonly object _routeGate = new();
        private string? _destination;
        private (long Id, string Actor, WriteSource Source)? _unwatchedDestination;
        private Guid _unwatchedId = Guid.NewGuid();
        private Guid WatchId => Watch.Current?.TripId ?? _unwatchedId;
        private string? _failure;
        private string? _ended;
        private string? _endedReason;
        private bool _announceWatchEnd;
        private (Guid Trip, DateTime MissingSince, string? Incident)? _coverageWarning;
        private (Guid Trip, string? Gap)? _wholeRouteCoverage;
        private Arrival? _arrival;

        private sealed record Arrival(Guid Trip, Guid Grant, long System, DateTime At)
        {
            internal string Incident => $"arrival:{Trip:N}";
            internal bool Announced;
        }

        internal RouteWatch Watch { get; } = new();
        private SdeLite? _watchMap;

        private List<long>? Plan(long from, long to, bool secure)
        {
            var fix = Fix;
            return fix.Sde is { } sde
                ? Galaxy.Route(sde, from, to, secure, from == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null)
                : null;
        }

        private void Reset()
        {
            lock (_routeGate)
            {
                Watch.Clear();
                _unwatchedId = Guid.NewGuid();
                LeadTime?.Reset();
                _lastCrossing = null;
                _watchOnly = false;
                _destination = _failure = _ended = _endedReason = null;
                _announceWatchEnd = false;
                _arrival = null;
                ClearAutopilotDialog();
                _unwatchedDestination = null;
                ForgetWaypoints();
            }
        }

        /// <summary>Arm or clear a local watch. For EVE waypoints, arm after the write succeeds.</summary>
        internal object Apply(RouteRequest request)
        {
            lock (_routeGate)
            {
                var fix = Fix;
                FollowMoves(Now, fix);
                if (request.Clear && request.ExpectedWatch is { } expected && WatchId != expected)
                    throw new ToolUserException("Watch changed");
                var labelId = long.TryParse(request.DestinationName, out var id) ? id : request.DestinationSystemId;
                var destination = request.Clear ? _destination : RouteService.DestinationLabel(labelId,
                    request.DestinationSystemId, request.DestinationName, fix.Sde, _owner._universe);
                var destinationId = request.Clear ? DestinationId(Watch.Current) : request.DestinationSystemId;
                try { ApplyWatch(request, fix, destination); }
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

        private void ApplyWatch(RouteRequest request, PilotFix fix, string? destination)
        {
            var now = Now;
            if (request.Clear) Reset();
            else if (request.DestinationSystemId != 0 || request.DestinationName is not null)
            {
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
                LeadTime?.Reset();
                ForgetWaypoints();
                _unwatchedDestination = null;
                _unwatchedId = Guid.NewGuid();
                _watchOnly = request.WatchOnly;
                if (issue is null && Watch.Set(fix.SystemId, request.DestinationSystemId, request.AddWaypoint,
                    request.First, path, Plan, now, request.WatchOnly, request.Actor, request.AttributionSource) is null)
                    issue = "No stargate route";

                if (issue is not null)
                {
                    Watch.Clear();
                    _destination = destination;
                }
                else if (!request.AddWaypoint || !request.First || previous is null or { WatchOnly: true })
                    _destination = destination;
                _failure = issue;
                _ended = _endedReason = null;
                _announceWatchEnd = false;
                _arrival = null;
            }
        }

        private long? DestinationId(RouteWatch.State? route)
            => _waypoints?.LastOrDefault()?.Id ?? route?.Destinations.LastOrDefault() ?? _unwatchedDestination?.Id;

        private static string SystemName(PilotFix fix, long id) => fix.Sde?.Systems.GetValueOrDefault(id)?.Name ?? id.ToString();

        private string WatchedDestination(PilotFix fix, RouteWatch.State route)
            => _destination ?? RouteService.DestinationLabel(route.Destinations[^1], route.Destinations[^1], null, fix.Sde);

        private string State(PilotFix fix, RouteWatch.State? route)
        {
            var config = _owner._settings.Current;
            if (_failure is not null) return "unavailable";
            if (route is null) return _ended ?? "idle";
            if (!config.Enabled || !config.Killfeed) return "paused";
            if (route.Systems.Count == 0 || fix.SystemId == 0 || fix.Sde is null) return "pending";
            if (!route.Following) return "off_route";
            if (route.Here != fix.SystemId) return Watch.PositionPending(fix.SystemId) ? "pending" : "off_route";
            if (route.JumpsLeft > 0) return "watching";
            return route.WaypointLocations is { Count: > 0 } locations && locations[0] != route.Here
                ? "approaching" : "arrived";
        }

        private void FollowMovesForRead(DateTime now, PilotFix fix)
        {
            var route = Watch.Current;
            if (_arrival is not null || !ReferenceEquals(_watchMap, fix.Sde) || fix.SystemId != 0 &&
                (route is null ? _restorePending : route.Systems.Count > 0 && route.Here != fix.SystemId))
                FollowMoves(now, fix);
        }

        /// <summary>The remembered route for the tools.</summary>
        internal object Status()
        {
            lock (_routeGate)
            {
                var now = Now;
                var fix = Fix;
                FollowMovesForRead(now, fix);
                string Sys(long id) => SystemName(fix, id);
                var s = Watch.Current;
                var state = State(fix, s);
                var destination = s is null ? _destination : WatchedDestination(fix, s);
                var reroute = RerouteViewLocked(fix);
                var view = state == "watching" ? View(fix, horizon: 5) : null;
                var warning = reroute?.Warning is { Crossing: not null, Reason: not null } pending ? pending : null;
                var crossings = view is null ? [] : NextCrossings(view, warning);
                return new
                {
                    watching = state == "watching",
                    state = view?.CoverageMissing == true ? "unreported" : state,
                    pilot_id = fix.Who?.CharacterId,
                    pilot = fix.Who?.Name,
                    trip_id = s is { JumpsLeft: > 0, Following: true } && s.TripId != Guid.Empty && s.Here == fix.SystemId ? s.TripId : (Guid?)null,
                    destination,
                    destination_id = DestinationId(s),
                    issue = view?.CoverageMissing == true ? NoCoverage : _failure ?? _endedReason,
                    auto_reroute = _managedRouteId is { } id ? new
                    {
                        route_id = id, enabled = _owner._settings.Current.AutoReroute && !_autoStopped && OwnsWaypoints(fix), stopped = _autoStopped
                    } : null,
                    reroute,
                    route = s is null ? null : new
                    {
                        destination,
                        autopilot_stops = Stops(s),
                        waypoints = s.Destinations.Count <= 1 ? null : QueueMatches(s, _waypoints)
                            ? _waypoints!.SkipLast(1).Select(point => point.Name).ToList()
                            : s.Destinations.SkipLast(1).Select(Sys).ToList(),
                        jumps_left = s.Following && s.Here == fix.SystemId && s.Systems.Count > 0 ? (int?)s.JumpsLeft : null,
                        system_ids = s.Systems.Skip(s.Index).ToArray(),
                        following = s.Following,
                        planned = s.Source,
                        watch_only = IsWatchOnly(s),
                        preference = s.Secure ? "safer" : "shorter",
                        set_at = s.SetAt,
                        ahead = Watch.Ahead(5).Select((l, index) => new
                        {
                            jumps = l.Jumps, system = Sys(l.System),
                            state = index < crossings.Length ? crossings[index].State : "unreported",
                            usually = _owner._hazard?.Get(l.System)?.Usually(now)
                        }).ToList()
                    }
                };
            }
        }

        internal PhoneWatch PhoneRoute(PilotFix fix, WatchMatch? match = null)
        {
            lock (_routeGate)
            {
                var now = Now;
                FollowMovesForRead(now, fix);
                if (!fix.HasTravelPosition(now)) fix = fix with { SystemId = 0 };
                int? crossing = null;
                string? system = null;
                if (match is not null && Watch.Current is { } route)
                    for (var i = route.Index; i < route.Systems.Count - 1; i++)
                    {
                        var from = route.Systems[i];
                        var to = route.Systems[i + 1];
                        if ((from, to) != (match.System, match.Other) && (from, to) != (match.Other, match.System)) continue;
                        crossing = i - route.Index + 1;
                        system = SystemName(fix, to);
                        break;
                    }
                var current = Watch.Current;
                var autopilotOff = !fix.ConfirmedDocked(now) && AutopilotIs(fix, engaged: false);
                var brakeCleared = _campBrake is { Succeeded: true, Cleared: true, Resumed: false } brake
                    && brake.OnApproach(fix, current) && HasBrakeCoverage(brake, now);
                var view = View(fix, int.MaxValue, phone: true);
                var reroute = RerouteViewLocked(fix, view?.Reports);
                return new(view, reroute, crossing, system,
                    PhoneRouteControl(fix), autopilotOff, StopOnRoute(fix, current) || brakeCleared,
                    CurrentArrival(fix, now) is not null, DetourAdvisory(current, fix), NextGateBrakeStatus(fix, current, reroute?.Warning, now));
            }
        }

        internal RouteControl? PhoneRouteControl(PilotFix fix)
        {
            lock (_routeGate)
            {
                FollowMovesForRead(Now, fix);
                if (fix.Who is not { } pilot || _managedRouteId is not { } id || Watch.Current is not { JumpsLeft: > 0 } route
                    || !_stopSaved && (_avoidedCamp is null && _routeChange?.StopRouteId != id
                        || !_autoStopped && !OwnsWaypoints(fix))) return null;
                var extraJumps = _routeChange is { StopRouteId: { } changedId } change && changedId == id ? change.ExtraJumps : null;
                return new(pilot.CharacterId, pilot.Name, _destination ?? SystemName(fix, route.Destinations[^1]),
                    _stopSaved ? null : id, _stopSaved, extraJumps);
            }
        }

        internal WatchedRoute? View(PilotFix fix, int horizon, bool phone = false)
        {
            lock (_routeGate)
            {
                var now = Now;
                FollowMovesForRead(now, fix);
                var route = Watch.Current;
                var state = State(fix, route);
                if (route is null)
                    return state == "idle" || _destination is null ? null
                        : new(_destination, state, null, [], [], _failure ?? _endedReason, _watchOnly, DestinationId(null))
                        {
                            WatchId = _unwatchedId,
                            SetBy = WriteReceipt.AssistantActor(_unwatchedDestination?.Source ?? WriteSource.Unknown, _unwatchedDestination?.Actor)
                        };
                var sde = fix.Sde;
                var watching = state == "watching" && sde is not null;
                horizon = Math.Min(route.JumpsLeft, horizon);
                return new(WatchedDestination(fix, route), state,
                    watching ? route.JumpsLeft : null,
                    watching ? RouteWatch.Ahead(route, horizon)
                        .Select(l => SystemName(fix, l.System)).ToList() : [],
                    watching ? Evidence(route, fix, sde!, now, horizon) : [],
                    _failure, IsWatchOnly(route), DestinationId(route))
                {
                    WatchId = route.TripId,
                    DestinationSystem = sde?.Systems.GetValueOrDefault(route.Destinations[^1])?.Name,
                    WaypointStop = WaypointStopNote(fix, route, now),
                    Stops = Stops(route),
                    AutoRerouteStopped = _managedRouteId is not null && _autoStopped,
                    SetBy = phone && route.AttributionSource == WriteSource.Manual
                        ? "You" : WriteReceipt.AssistantActor(route.AttributionSource, route.SetBy),
                    Passed = route.Index,
                    Checked = watching ? CheckedCrossings(route, horizon, now) : []
                };
            }
        }

        private string[] Stops(RouteWatch.State route) => route.Pinned && QueueMatches(route, _waypoints)
            ? _waypoints!.SkipLast(1).Select(point => point.Name).ToArray() : [];

        private bool[] CheckedCrossings(RouteWatch.State route, int horizon, DateTime now)
        {
            var from = now.AddMinutes(-ThreatField.CampWindowMinutes);
            var through = now - KillfeedFeature.Freshness;
            var systems = route.Systems.Skip(route.Index).Take(horizon + 1).ToArray();
            var ends = _owner._killfeed.RouteCoverageThrough(systems, from, out var listeningBlocker);
            var crossings = ends.Zip(ends.Skip(1), (start, end) => start >= through && end >= through).ToArray();
            if (horizon >= route.JumpsLeft)
                TrackWholeRouteCoverage(route, now, crossings, ends, listeningBlocker);
            return crossings;
        }

        private void TrackWholeRouteCoverage(RouteWatch.State route, DateTime now, bool[] crossings, DateTime?[] windowEnds,
            string? listeningBlocker)
        {
            if (_owner._logger is not { } logger || !logger.IsEnabled(LogLevel.Information)) return;
            var available = crossings.Any(covered => covered);
            var previous = _wholeRouteCoverage;
            if (previous is { } tracked && tracked.Trip == route.TripId && available == (tracked.Gap is null)) return;

            string? gap = null;
            if (!available)
            {
                var missing = windowEnds.Count(end => end is null);
                var stale = windowEnds.Count(end => end < now - KillfeedFeature.Freshness);
                gap = listeningBlocker ?? $"no checked crossings ({stale} stale system windows, {missing} history gaps)";
            }
            _wholeRouteCoverage = (route.TripId, gap);
            if (previous is not { } before || before.Trip != route.TripId) return;

            logger.LogInformation("Whole-route coverage {Transition} at {System} ({Reason}). {Sources}",
                available ? "returned" : "lost", route.Here, gap ?? $"after {before.Gap}",
                _owner._killfeed.DescribeCoverageSources(now));
        }

        private List<GateReport> Evidence(RouteWatch.State route, PilotFix fix, SdeLite sde, DateTime now, int horizon)
        {
            var legs = RouteWatch.TravelLegs(route.Systems, route.Index, horizon).ToList();
            var reports = _owner._killfeed.GateReports(legs, sde, now);
            if (_owner._settings.Current.ChatIntel && _owner._chat is not null)
                foreach (var chat in _owner._chat.Gates(fix.Who?.CharacterId, now).Where(report => report.Hostile))
                    foreach (var leg in legs.Where(l => l.System == chat.System && (l.Prev == chat.Other || l.Next == chat.Other)))
                        reports.Add(new(SystemName(fix, chat.System), $"{SystemName(fix, chat.Other)} gate", leg.Jumps,
                            leg.Prev == chat.Other ? "arrival" : "departure", "intel_report",
                            chat.At, chat.Observed, chat.Channel, chat.Message));

            if (_lastCrossing is { At: { } at } crossing && crossing.To == fix.SystemId
                && route.Index > 0 && route.Systems[route.Index - 1] == crossing.From
                && now - at < TimeSpan.FromMinutes(20))
                reports.Add(new(SystemName(fix, crossing.To), $"{SystemName(fix, crossing.From)} gate", 0,
                    "arrival", "crossing", at, crossing.Observed, "Own log", ""));
            return reports;
        }

        internal void RecordChatWarning(ChatIntelFeature.GateIntel report, Alert alert, PilotFix fix)
        {
            if (!_owner._settings.Current.WarningLeadTime) return;
            lock (_routeGate)
            {
                FollowMoves(Now, fix);
                if (Watch.Current is { } route && State(fix, route) == "watching"
                    && RouteWatch.TravelLegs(route.Systems, route.Index, 3)
                        .FirstOrDefault(l => l.System == report.System && (l.Prev == report.Other || l.Next == report.Other)) is { } leg)
                    RecordWarning(fix, route, leg, leg.Prev == report.Other ? "arrival" : "departure",
                        report.Channel, report.At, report.Observed, alert);
            }
        }

        private void RecordWarning(PilotFix fix, RouteWatch.State route, RouteWatch.Leg leg, string side, string source, DateTime at,
            DateTime? received, Alert? alert)
        {
            if (alert is not null && _owner._settings.Current.WarningLeadTime)
                lock (_routeGate)
                    if (Watch.Current?.TripId == route.TripId)
                        LeadTime?.Record(fix, leg, side, source, at, received, alert.Time, _lastCrossing);
        }

        internal void Step()
        {
            PilotFix fix;
            RouteWatch.State? route;
            Action? announceStop;
            RouteNotice? restored;
            AlertDelivery? coverageWarning;
            AlertDelivery? arrival;
            string? endedReason;
            var now = Now;
            lock (_routeGate)
            {
                fix = Fix;
                FollowMoves(now, fix);
                announceStop = PrepareAutopilotStop(fix, now);
                restored = _restoredWarning;
                _restoredWarning = null;
                route = Watch.Current;
                if (State(fix, route) != "watching") route = null;
                var missing = route is not null && CheckedCrossings(route, route.JumpsLeft, now)
                    .Take(ImmediateCoverageCrossings).Any(covered => !covered);
                coverageWarning = CheckCoverageWarning(fix, route, now, missing);
                arrival = PrepareArrival(fix, now);
                endedReason = _announceWatchEnd ? _endedReason : null;
                _announceWatchEnd = false;
            }
            if (endedReason is not null)
                _owner._alerts.Raise(1, "route", $"Route watch ended. {endedReason}",
                    facts: new(WatchEnded, SystemId: fix.SystemId, CharacterId: fix.Who?.CharacterId));
            if (restored is not null) Announce(restored, RerouteWarning);
            announceStop?.Invoke();
            if (coverageWarning is not null)
                _owner._alerts.Raise(1, "route", "Route watch has no coverage.",
                    facts: new(CoverageLost, CharacterId: coverageWarning.PilotId), delivery: coverageWarning);
            if (arrival is not null)
                _owner._alerts.Raise(1, "route", $"{ArrivalTitle}. {ArrivalText}",
                    facts: new(ArrivedInSpace, SystemId: fix.SystemId, CharacterId: arrival.PilotId), delivery: arrival);
            if (route is not null && fix.Sde is { } sde) CheckGates(fix, route, sde, now);
        }

        private AlertDelivery? CheckCoverageWarning(PilotFix fix, RouteWatch.State? route, DateTime now, bool missing)
        {
            if (route is null || !missing)
            {
                _coverageWarning = null;
                return null;
            }
            // Give a late feed or route-history poll time to finish before speaking.
            if (_coverageWarning is not { } warning || warning.Trip != route.TripId)
                _coverageWarning = warning = (route.TripId, now, null);
            if (warning.Incident is not null || now - warning.MissingSince < CoverageVoiceDelay
                || fix.Who is not { } pilot || !fix.HasCurrentPosition(now)
                || fix.ConfirmedDocked(now) || !_owner._settings.Current.Voice)
                return null;
            var incident = $"route-coverage:{Guid.NewGuid():N}";
            _coverageWarning = (route.TripId, warning.MissingSince, incident);
            return new(incident, 1, NotWatching, pilot.CharacterId, pilot.Name, fix.SystemName, now, now.AddSeconds(15), now.AddSeconds(15),
                FromSystem: route.Here, NextSystem: route.Systems[route.Index + 1]);
        }

        internal bool IsCoverageWarningCurrent(PilotFix fix, AlertDelivery delivery)
        {
            lock (_routeGate)
            {
                var now = Now;
                return Watch.Current is { } route && _coverageWarning is { } warning
                    && warning.Trip == route.TripId && warning.Incident == delivery.Incident
                    && State(fix, route) == "watching" && fix.HasCurrentPosition(now) && !fix.ConfirmedDocked(now)
                    && CheckedCrossings(route, 3, now).Any(covered => !covered);
            }
        }

        private void CheckGates(PilotFix fix, RouteWatch.State route, SdeLite sde, DateTime now)
        {
            var threats = _owner._killfeed.Threats;
            var legs = RouteWatch.TravelLegs(route.Systems, route.Index, route.JumpsLeft).ToList();
            var camps = _owner._killfeed.RouteCamps(legs, sde, now).ToLookup(camp => camp.Evidence.SystemId);
            var kills = threats.Recent(now - TimeSpan.FromMinutes(20));
            foreach (var leg in legs)
            {
                bool OnPath(long gate) => leg.Side(sde, gate) is not null;
                var nearby = leg.Jumps <= ImmediateCoverageCrossings;
                var legCamps = camps[leg.System].Where(c => c.IsCamp && OnPath(c.Evidence.GateId)).ToList();
                foreach (var camp in legCamps)
                    WarnCamp(camp, leg, sde, fix, route);

                if (!nearby || leg.Jumps == 0) continue;
                var system = SystemName(fix, leg.System);
                var ahead = leg.Jumps switch { 1 => "one jump", 2 => "two jumps", _ => "three jumps" };
                // Warn once when first seen ahead and again at the next gate.
                var stage = leg.Jumps == 1 ? "next" : "ahead";
                var gateKills = kills.Where(k => k.SystemId == leg.System && !k.Pod && k.GateId is { } g && OnPath(g))
                    .GroupBy(k => k.GateId!.Value);
                foreach (var onGate in gateKills)
                {
                    if (legCamps.Any(c => c.Evidence.GateId == onGate.Key)) continue;
                    var last = onGate.Last();
                    var gate = _owner._killfeed.GateName(last.GateId!.Value);
                    var side = leg.Side(sde, onGate.Key);
                    var minutes = Math.Max(0, (int)Math.Round((now - last.Time).TotalMinutes));
                    var p = camps[leg.System].FirstOrDefault(c => c.Evidence.GateId == last.GateId)?.Evidence.Probability;
                    var alert = _owner._alerts.Raise(1, "intel",
                        $"Gate kill on {gate} in {system}, {ahead} ahead on your route: {last.Victim} {minutes} minutes ago by {last.Attackers.Count} pilots (your {side} gate).",
                        $"Gate kill on {gate} in {system}, {ahead} ahead.",
                        key: $"route-kill:{last.GateId}:{stage}", cooldown: TimeSpan.FromMinutes(15),
                        facts: new AlertFacts("route.gate_kill_ahead", p, leg.System, gate,
                            new { gate_id = last.GateId, jumps = leg.Jumps, side, kills = onGate.Count(), minutes_ago = minutes, last_kill = last.Time, route = route.Source }, fix.Who?.CharacterId));
                    RecordWarning(fix, route, leg, side!, "Killmails", last.Time, last.Received, alert);
                }
            }
        }

        private void FollowMoves(DateTime now, PilotFix fix)
        {
            if (_managedGrant is not null && !OwnsWaypoints(fix))
            {
                _managedGrant = null;
                _routeChange = null;
                SaveRoute(_pilotId);
            }
            var original = Watch.Current;
            var saved = _managedRouteId is not null || original is { WatchOnly: true };
            if (original is { } old && now - old.LastMove > RouteWatch.Idle) Reset();
            _owner.DistributeMoves();
            while (Moves.TryDequeue(out var move))
            {
                if (move.CharacterId != fix.Who?.CharacterId || move.Grant != fix.Who?.GrantId || fix.Sde is null) continue;
                if (_arrival is { } arrival && move.To != arrival.System) _arrival = null;
                _campBrake = null;
                if (move.GateCrossing)
                {
                    _lastCrossing = move;
                    if (_owner._settings.Current.WarningLeadTime) LeadTime?.Move(move);
                }
                var previous = Watch.Current;
                var change = Watch.Moved(move, Plan);
                if (change != RouteWatch.Change.None)
                {
                    _stop = null;
                    ClearAutopilotDialog();
                    if (previous?.Here != Watch.Current?.Here) _visitedPin = null;
                    AlignWaypoints(previous, Watch.Current);
                }
                if (change == RouteWatch.Change.Unreachable) _failure = "No stargate route";
                if (change == RouteWatch.Change.Left)
                {
                    _ended = "off_route";
                    var place = SystemName(fix, move.To);
                    _endedReason = move.To == fix.SystemId && fix.ConfirmedDocked(now)
                        ? $"Docked in {place}, off route." : $"Left the route in {place}.";
                    _announceWatchEnd = true;
                }
                if (change == RouteWatch.Change.Arrived)
                {
                    _ended = "arrived";
                    if (previous is { Following: true, JumpsLeft: > 0 } && previous.Systems[^1] == move.To)
                    {
                        LeadTime?.RouteCompleted(move with { From = previous.Systems[^2] });
                        if (move.Grant is { } grant && _owner._settings.Current is { Enabled: true, Killfeed: true })
                            _arrival = new(previous.TripId, grant, move.To, move.At ?? move.Observed);
                    }
                }
            }
            if (_arrival is { } reached && (fix.Who?.GrantId != reached.Grant || fix.Docked == true
                || fix.SystemId != 0 && fix.SystemId != reached.System || now - reached.At >= ArrivalLifetime))
                _arrival = null;
            RefreshWatchMap(fix);
            RestoreRoute(fix, now);
            if (fix.HasPositionEvidence(now))
            {
                var previous = Watch.Current;
                var change = Watch.Visit(fix.SystemId, fix.ConfirmedDocked(now) ? fix.DockedLocationId : null, now);
                if (change != RouteWatch.Change.None) AlignWaypoints(previous, Watch.Current);
                if (change == RouteWatch.Change.Arrived) _ended = "arrived";
            }
            if (!_owner._settings.Current.WarningLeadTime) LeadTime?.Reset();
            else LeadTime?.Prune(now, Watch.Current);
            if (fix.ZarzakhLock is { } gate && Watch.RestrictZarzakhDeparture(gate.ExitSystem, Plan))
            {
                if (Watch.Current is null) _ended = "off_route";
                LeadTime?.Prune(now, Watch.Current);
            }
            FinishDetour(Watch.Current);
            if (saved && original != Watch.Current) SaveRoute(fix.Who?.CharacterId);
        }

        private Arrival? CurrentArrival(PilotFix fix, DateTime now)
            => _arrival is { } arrival && fix.Who?.GrantId == arrival.Grant && fix.SystemId == arrival.System
                && fix.Docked == false && fix.Online && fix.HasOnlineEvidence(now) && fix.HasTravelPosition(now)
                && now >= arrival.At && now - arrival.At < ArrivalLifetime
                && _owner._settings.Current is { Enabled: true, Killfeed: true } ? arrival : null;

        private AlertDelivery? PrepareArrival(PilotFix fix, DateTime now)
        {
            if (CurrentArrival(fix, now) is not { Announced: false } arrival || fix.Who is not { } pilot) return null;
            arrival.Announced = true;
            var until = arrival.At + ArrivalLifetime;
            var expires = now.AddSeconds(20);
            return new(arrival.Incident, 1, ArrivalTitle, pilot.CharacterId, pilot.Name, fix.SystemName, arrival.At,
                expires < until ? expires : until, until) { VoiceOnly = true };
        }

        internal bool IsArrivalCurrent(PilotFix fix, AlertDelivery delivery)
        {
            lock (_routeGate)
            {
                var now = Now;
                FollowMovesForRead(now, fix);
                return CurrentArrival(fix, now)?.Incident == delivery.Incident;
            }
        }

        private void RefreshWatchMap(PilotFix fix)
        {
            if (fix.Sde is not { } map || ReferenceEquals(_watchMap, map) || !ReferenceEquals(Fix.Sde, map)) return;
            var previous = _watchMap;
            _watchMap = map;
            if (previous is null || Watch.Current is not { } route || fix.SystemId == 0) return;
            var exit = fix.ZarzakhLock?.ExitSystem;
            var preference = RouteService.Preference(_owner._settings.Current, fix.Who?.CharacterId);
            var path = RouteWatch.Build(fix.SystemId, route.Destinations, route.Secure, (from, to, secure) =>
                route.Pinned
                    ? Galaxy.Route(map, from, to, preference, zarzakhExitSystem: from == fix.SystemId ? exit : null)
                    : Galaxy.Route(map, from, to, secure, from == fix.SystemId ? exit : null));
            if (path is null)
            {
                _failure = "No stargate route";
                Watch.Restore(route with { Systems = [], Index = 0, Following = false });
            }
            else
            {
                _failure = null;
                Watch.Restore(route with { Systems = path, Index = 0, Following = route.Following || route.Systems.Count == 0 });
            }
            if (route.Pinned && path is not null && !RouteService.WaypointsForcePath(map, path, route.Destinations, exit))
                _waypoints = null;
            LeadTime?.Prune(Now, Watch.Current);
            if (route.Pinned || route.WatchOnly) SaveRoute(fix.Who?.CharacterId);
        }

        internal bool WarnCampOnRoute(long system, long gate, PilotFix fix)
        {
            RouteWatch.State? route;
            lock (_routeGate)
            {
                FollowMoves(Now, fix);
                route = Watch.Current;
                if (route is null || State(fix, route) != "watching") return false;
            }
            if (fix.Sde is not { } sde) return false;
            var legs = RouteWatch.TravelLegs(route.Systems, route.Index, route.JumpsLeft).ToArray();
            var leg = legs.FirstOrDefault(l => l.System == system && l.Side(sde, gate) is not null);
            if (leg is null) return false;
            var camp = _owner._killfeed.RouteCamps(legs, sde, Now)
                .FirstOrDefault(camp => camp.Evidence.GateId == gate && camp.Evidence.SystemId == leg.System && camp.IsCamp);
            return camp is not null && WarnCamp(camp, leg, sde, fix, route);
        }

        private AlertDelivery? NextGateDelivery(RouteCamp verdict, RouteWatch.Leg leg, SdeLite sde, PilotFix fix, RouteWatch.State route)
        {
            var now = Now;
            var camp = verdict.Evidence;
            if (!verdict.Actionable || !fix.HasCurrentPosition(now)
                || fix.Who is not { } pilot || route.JumpsLeft == 0)
                return null;

            var next = route.Systems[route.Index + 1];
            var side = leg.Side(sde, camp.GateId);
            if (!(leg.Jumps == 0 && leg.System == fix.SystemId && leg.Next == next && side == "departure"
                || leg.Jumps == 1 && leg.System == next && leg.Prev == fix.SystemId && side == "arrival"))
                return null;

            var smartbombs = camp.Smartbombs;
            var place = $"{_owner._killfeed.GateName(camp.GateId)} · {sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString()}";
            var expires = now.AddSeconds(30);
            return new($"gate:{pilot.CharacterId}:{camp.GateId}", smartbombs ? 2 : 1,
                CampAhead, pilot.CharacterId, pilot.Name, place,
                camp.LastKill, verdict.Until < expires ? verdict.Until : expires, verdict.Until, AwayAlerts.Gate, FromSystem: fix.SystemId, NextSystem: next,
                Source: smartbombs ? "Smartbomb kills" : null);
        }

        private bool WarnCamp(RouteCamp verdict, RouteWatch.Leg leg, SdeLite sde, PilotFix fix, RouteWatch.State route)
        {
            var camp = verdict.Evidence;
            var delivery = NextGateDelivery(verdict, leg, sde, fix, route);
            if (leg.Jumps == 0 && delivery is null) return false;
            var gate = _owner._killfeed.GateName(camp.GateId);
            var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
            var side = leg.Side(sde, camp.GateId);
            var crossing = leg.Jumps + (side == "departure" ? 1 : 0);
            var ahead = crossing switch { 1 when leg.Jumps == 0 => "before the jump", 1 => "one jump ahead",
                2 => "two jumps ahead", 3 => "three jumps ahead", _ => $"{crossing} jumps ahead" };
            var stage = crossing == 1 ? "next" : "ahead";
            var warning = verdict.Actionable ? CampAhead : "Possible camp";
            if (crossing > 1 && fix.HasCurrentPosition(Now) && fix.Who is { } pilot)
            {
                var now = Now;
                delivery = new($"route-camp:{route.TripId:N}:{camp.GateId}", 1, CampAhead,
                    pilot.CharacterId, pilot.Name, $"{gate} · {system}", now, now.AddSeconds(15), verdict.Until,
                    FromSystem: route.Systems[route.Index + crossing - 1], NextSystem: route.Systems[route.Index + crossing])
                    { VoiceOnly = true };
            }
            var alert = _owner._alerts.Raise(verdict.Actionable && leg.Jumps <= 2 ? 2 : 1, "intel",
                $"Camp {(verdict.Actionable ? "likely" : "possible")} on {gate} in {system}, {ahead} on your route (your {side} gate): {camp.Reasons}.",
                $"{warning} on {gate} in {system}, {ahead}." + (delivery?.Stage == 2 ? " Smartbomb kills." : ""),
                key: $"route-camp:{camp.GateId}:{stage}:{verdict.Actionable}", cooldown: TimeSpan.FromMinutes(20),
                facts: new AlertFacts(CampWarning, camp.Probability, leg.System, gate,
                    new { gate_id = camp.GateId, jumps = leg.Jumps, side, kills = camp.Kills, pods = camp.Pods, pilots = camp.Pilots,
                        last_kill = camp.LastKill, smartbombs = camp.Smartbombs, route = route.Source,
                        attribution = camp.Cyno }, fix.Who?.CharacterId), delivery: delivery);
            RecordWarning(fix, route, leg, side!, GateReport.CampSource(camp), camp.LastKill, camp.Received, alert);
            return alert is not null;
        }

        internal bool IsCampWarningCurrent(PilotFix fix, AlertDelivery delivery, bool hold)
        {
            lock (_routeGate)
            {
                var now = Now;
                FollowMovesForRead(now, fix);
                if (Watch.Current is not { } route || State(fix, route) != "watching" || !fix.HasCurrentPosition(now)
                    || fix.Sde is not { } sde) return false;
                var index = route.Index + (delivery.VoiceOnly ? 1 : 0);
                for (; index < route.Systems.Count - 1; index++)
                {
                    if (route.Systems[index] == delivery.FromSystem && route.Systems[index + 1] == delivery.NextSystem)
                    {
                        if (hold) return HasActionableCamp(fix, route, 1, now);
                        var legs = RouteWatch.TravelLegs(route.Systems, index, 1).ToArray();
                        return _owner._killfeed.RouteCamps(legs, sde, now).Any(verdict =>
                            (delivery.VoiceOnly ? verdict.IsCamp : verdict.Actionable)
                            && legs.Any(leg => leg.System == verdict.Evidence.SystemId && leg.Side(sde, verdict.Evidence.GateId) is not null)
                            && delivery.Incident == (delivery.VoiceOnly
                                ? $"route-camp:{route.TripId:N}:{verdict.Evidence.GateId}"
                                : $"gate:{delivery.PilotId}:{verdict.Evidence.GateId}"));
                    }
                    if (!delivery.VoiceOnly) return false;
                }
                return false;
            }
        }
    }
}
