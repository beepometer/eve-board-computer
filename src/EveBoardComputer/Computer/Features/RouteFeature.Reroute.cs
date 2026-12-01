using System.Runtime.ExceptionServices;
using System.Text.Json;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class RouteFeature
{
    internal const string RerouteWarning = "route.reroute_warning";
    internal const string RerouteResult = "route.reroute_result";
    internal const string RerouteStopped = "route.reroute_stopped";
    private static readonly TimeSpan CampFreshness = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CorroboratedGap = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IncidentQuiet = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private const int MaxWriteFailures = 3;

    private readonly CharacterDataService? _characters;
    private readonly UniverseService? _universe;
    private readonly SemaphoreSlim _hourlyKillsGate = new(1);
    private EsiPage<List<SystemKills>>? _hourlyKills;
    private DateTime _retryHourlyKillsAt;
    private readonly ILogger<RouteFeature>? _logger;
    private readonly string? _demoCampFile = Environment.GetEnvironmentVariable("EVEBC_ROUTE_CAMP_FILE");
    private sealed class Incident
    {
        internal DateTime Until;
        internal string? AnnouncedReason;
        internal bool Attempted;
        internal int Failures;
        internal DateTime RetryAt;
    }

    private sealed record DemoCamp(long Pilot, long System, long Other, DateTime At);
    private sealed record Signal(long System, long Other, int Rank, DateTime At, DateTime? Observed, bool Demo = false);
    private sealed record Evaluation(RouteWatch.State Route, SdeLite Map, List<Signal> Evidence,
        int Crossing, long? LockedExit, RouteService.Diversion? Detour, HashSet<long> CandidateSystems);
    private sealed record DiversionWrite(Guid RouteId, Guid Grant, RouteWatch.State Route, SdeLite Map, Signal Signal, RouteNotice Warning, Incident Incident,
        List<RouteService.Destination> Previous, RouteService.Diversion Detour, long? LockedExit, bool NeedsHourlyKills);
    internal sealed record RouteNotice(long PilotId, string Pilot, string Title, string? Place = null,
        string? Detail = null, Guid? StopRouteId = null, DateTime? Expires = null, int? ExtraJumps = null,
        string? Reason = null, int? Crossing = null, string? CampSystem = null, string? CampSide = null);
    internal sealed record RerouteState(RouteNotice? Warning, RouteNotice? Change, RouteNotice? AvoidedCamp = null);

    private static bool WriteUnconfirmed(Exception ex)
        => ex is HttpRequestException or OperationCanceledException or EsiApiException { StatusCode: 0 or >= 500 };

    internal static bool WriteFailed(Exception ex)
        => WriteUnconfirmed(ex) || ex is EsiApiException or Auth.SsoException or NotLoggedInException;

    internal async Task<object> ApplyAsync(RouteRequest request, long? characterId, CancellationToken ct)
    {
        if (request.StopRerouteId is { } routeId)
        {
            if (characterId is not > 0 || routeId == Guid.Empty) throw new ArgumentException("Pilot and route ID required.");
            ct.ThrowIfCancellationRequested();
            StopReroute(characterId.Value, routeId, request.Actor, request.AttributionSource);
            return new { route_id = routeId, stopped = true };
        }
        if (request.WaypointId is { } waypoint)
        {
            if (characterId is not > 0 || waypoint <= 0) throw new ArgumentException("Pilot and waypoint required.");
            return await RouteFor(characterId).ApplyAsync(request, ct);
        }
        return await _pilot.ForPilot(characterId, fix => RouteFor(fix).ApplyAsync(request, ct));
    }

    internal RerouteState StopReroute(long pilotId, Guid routeId, string actor = "You", WriteSource source = WriteSource.Manual)
        => _pilot.ForPilot(pilotId, fix => RouteFor(fix).StopReroute(fix, routeId, actor, source));

    internal bool HasFeedCoverage(IEnumerable<long> systems, long system, DateTime killedAt, DateTime observed, DateTime now)
        => observed >= killedAt
            && _killfeed.RouteCoveredThrough(system, killedAt) >= observed
            && _killfeed.CoversRoute(systems, now.AddMinutes(-45), now - KillfeedFeature.Freshness);

    internal RerouteState? RerouteView(PilotFix fix) => RouteFor(fix).RerouteView(fix);

    internal Task CheckRerouteAsync(CancellationToken ct)
        => Task.WhenAll(ActiveRoutes().Select(route => route.CheckRerouteAsync(ct)));

    internal const string NotRerouted = "Not rerouted";
    internal const string NextGate = "NEXT GATE";
    internal const string NoSaferRoute = "NO SAFER ROUTE";
    internal const string AddsLowSec = "ADDS LOW-SEC";
    internal const string AutoOff = "AUTO OFF";
    internal const string Stopped = "STOPPED";
    internal const string WatchOnly = "WATCH ONLY";
    internal const string PilotOffline = "PILOT OFFLINE";
    internal const string WaypointAccess = "WAYPOINT ACCESS";

    private async Task<EsiPage<List<SystemKills>>?> ReadHourlyKillsAsync(CancellationToken ct)
    {
        await _hourlyKillsGate.WaitAsync(ct);
        try
        {
            var now = Now;
            if (_hourlyKills?.FreshUntil > now || now < _retryHourlyKillsAt) return _hourlyKills;

            _retryHourlyKillsAt = now.AddMinutes(1);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), _time);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try { return _hourlyKills = await _universe!.GetSystemKillsPageAsync(read.Token); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is EsiApiException or HttpRequestException or JsonException or OperationCanceledException)
            {
                _logger?.LogDebug(ex, "Hourly system kills unavailable for reroute");
                return null;
            }
        }
        finally { _hourlyKillsGate.Release(); }
    }

    private sealed partial class PilotRoute
    {
        private readonly SemaphoreSlim _waypointWrites = new(1);
        private readonly Dictionary<(long A, long B, bool Demo), Incident> _campIncidents = [];
        private List<RouteService.Destination>? _waypoints;
        private Guid? _managedRouteId;
        private bool _autoStopped;
        private RouteNotice? _routeWarning;
        private RouteWatch.State? _warningRoute;
        private RouteNotice? _avoidedCamp;
        private RouteNotice? _routeChange;
        private DateTime _changeUntil;
        private DemoCamp? _demoCamp;
        private Evaluation? _evaluation;

        private void ForgetWaypoints()
        {
            _waypoints = null;
            _managedRouteId = null;
            _autoStopped = false;
            _routeWarning = _routeChange = _avoidedCamp = null;
            _warningRoute = null;
            _demoCamp = null;
            _evaluation = null;
        }

        private void AlignWaypoints(RouteWatch.State? previous, RouteWatch.State? current)
        {
            if (current is null)
            {
                ForgetWaypoints();
                return;
            }
            if (_waypoints is null || previous is null) return;
            var reached = previous.Destinations.Count - current.Destinations.Count;
            if (reached <= 0) return;

            // A system visit completes a system waypoint. Station waypoints require a docking location.
            if (reached > _waypoints.Count || _waypoints.Take(reached).Any(point => point.Id != point.SystemId))
                _waypoints = null;
            else
                _waypoints = _waypoints.Skip(reached).ToList();
            _evaluation = null;
        }

        internal async Task<object> ApplyAsync(RouteRequest request, CancellationToken ct)
        {
            await _waypointWrites.WaitAsync(ct);
            try
            {
                return request.WaypointId is { } waypoint
                    ? await SetWaypointAsync(request, _pilotId!.Value, waypoint, ct) : Apply(request);
            }
            finally { _waypointWrites.Release(); }
        }

        private sealed record PinnedPlan(List<long> Path, List<RouteService.Destination> Waypoints,
            List<RouteService.Destination>? Previous);
        private sealed record WaypointFailure(Exception Error, bool MayHaveChanged);

        private async Task<object> SetWaypointAsync(RouteRequest request, long characterId, long waypoint, CancellationToken ct)
        {
            var characters = _owner._characters ?? throw new InvalidOperationException("Waypoints unavailable.");
            var fixBeforeLookup = Fix;
            if (waypoint >= SearchService.FirstPlayerItemId && RouteService.DisplayName(request.DestinationName) is null)
            {
                var target = await RouteService.ResolveStructureAsync(waypoint,
                    request.DestinationSystemId > 0 ? request.DestinationSystemId : null,
                    fixBeforeLookup.Sde, characters.Search, ct, characters, fixBeforeLookup.Who);
                request = request with { DestinationName = target.Name, DestinationSystemId = target.SystemId ?? 0 };
            }
            var destination = RouteService.DestinationLabel(waypoint, request.DestinationSystemId,
                request.DestinationName, fixBeforeLookup.Sde, characters.Universe);
            void Record(string outcome) => _owner._receipts?.Record(request.Actor, characterId, "destination", waypoint.ToString(), destination, outcome, request.AttributionSource);

            PilotFix position;
            PinnedPlan? pinned;
            lock (_routeGate)
            {
                position = Fix;
                if (request.RequireFollowed && _owner._pilot.Now.Who?.CharacterId != characterId)
                    throw new EngineCharacterMismatchException("Followed pilot changed.");
                FollowMoves(Now, position);
                pinned = PlanPinnedRoute(request, waypoint, destination, position);
            }

            if (pinned is null)
            {
                // ESI can set a waypoint for a pilot with an unknown route or position.
                // Keep this action available without arming a watch on an unpinned path.
                try { await _owner._characters.SetWaypointAsync(characterId, waypoint, request.AddWaypoint, request.First, ct, position.Who?.GrantId); }
                catch (Exception ex) when (WriteFailed(ex))
                {
                    Record(WriteReceipts.Failed(ex));
                    if (WriteUnconfirmed(ex)) ForgetWrittenRoute(characterId);
                    throw;
                }
                Record(request.AddWaypoint ? "Added" : "Set");
                ForgetWrittenRoute(characterId, request.AddWaypoint ? null : (waypoint, destination, request.Actor, request.AttributionSource));
                RecordWatch(request.Actor, request.AttributionSource, characterId, waypoint, destination, "Watch unavailable");
                return new RouteService.WatchFailure(false, "unavailable",
                    "Route unavailable");
            }

            ct.ThrowIfCancellationRequested();
            var current = Fix;
            if (current.Who?.GrantId != position.Who?.GrantId || current.SystemId != position.SystemId
                || current.ZarzakhLock?.ExitSystem != position.ZarzakhLock?.ExitSystem || current.Sde != position.Sde)
                throw new InvalidOperationException("Pilot position changed.");

            if (await ReplaceWaypointsAsync(characterId, pinned.Waypoints, position.Who!.GrantId) is { } failure)
            {
                var restored = failure.MayHaveChanged && await RestoreWaypointsAsync(characterId, pinned.Previous, position.Who!.GrantId);
                if (failure.MayHaveChanged && !restored) ForgetWrittenRoute(characterId);
                Record(restored ? "Previous waypoints restored" : failure.MayHaveChanged ? "Outcome unconfirmed" : "Failed");
                ExceptionDispatchInfo.Throw(failure.Error);
            }

            Record(request.AddWaypoint ? "Added" : "Set");
            lock (_routeGate)
            {
                var fix = Fix;
                if (fix.Who?.GrantId != position.Who?.GrantId)
                {
                    ForgetWrittenRoute(characterId);
                    RecordWatch(request.Actor, request.AttributionSource, characterId, waypoint, destination, "Watch unavailable");
                    return new RouteService.WatchFailure(false, "unavailable", "Pilot login changed");
                }
                FollowMoves(Now, fix);
                if (!request.AddWaypoint) ForgetWaypoints();
                var actor = request.AddWaypoint && request.First ? Watch.Current?.SetBy : request.Actor;
                var source = request.AddWaypoint && request.First
                    ? Watch.Current?.AttributionSource ?? WriteSource.Unknown : request.AttributionSource;
                var tripId = request.AddWaypoint && request.First ? Watch.Current?.TripId : null;
                SetPinnedWatch(fix, pinned.Path, pinned.Waypoints, actor, source, tripId);
                if (Watch.Current is not null) _managedRouteId ??= Guid.NewGuid();
                SaveRoute(characterId);
                RecordWatch(request.Actor, request.AttributionSource, characterId, waypoint, destination,
                    Watch.Current is not null ? "Watch set" : _ended == "arrived" ? "Arrived" : "Watch unavailable");
                return Status();
            }
        }

        private PinnedPlan? PlanPinnedRoute(RouteRequest request, long waypoint, string destination, PilotFix fix)
        {
            if (fix.Sde is not { } sde || fix.SystemId == 0 || request.DestinationSystemId == 0)
            {
                if (request.RequireFollowed) throw new InvalidOperationException("Route unavailable.");
                return null;
            }

            var watch = Watch.Current;
            var previous = watch is { Pinned: true } && !Watch.WaypointVisitPending() ? _waypoints : null;
            if (request.AddWaypoint && previous is null) return null;
            var point = new RouteService.Destination(waypoint, request.DestinationSystemId, destination);
            List<RouteService.Destination> destinations = request.AddWaypoint ? [.. previous!] : [];
            destinations.Insert(request.AddWaypoint && request.First ? 0 : destinations.Count, point);

            var preferSafer = RouteService.Preference(_owner._settings.Current, fix.Who?.CharacterId) == Galaxy.RoutePreference.Safer;
            var approvedHops = 0;
            List<long>? path;
            if (request.Systems is { } checkedPath)
            {
                if (checkedPath.Count == 0 || checkedPath[0] != fix.SystemId || checkedPath[^1] != request.DestinationSystemId)
                    throw new ArgumentException("Pilot location or route changed.");
                path = checkedPath;
            }
            else if (request is { AddWaypoint: true, First: false } && watch is { Following: true } && watch.Here == fix.SystemId)
            {
                var suffix = PlanLeg(watch.Systems[^1], request.DestinationSystemId, preferSafer);
                path = suffix is null ? null : [.. watch.Systems.Skip(watch.Index), .. suffix.Skip(1)];
                approvedHops = watch.Systems.Count - watch.Index - 1;
            }
            else
                path = RouteWatch.Build(fix.SystemId, destinations.Select(d => d.SystemId!.Value).ToList(),
                    secure: preferSafer, PlanLeg);

            if (path is null || RouteService.PinWaypoints(sde, path, destinations, fix.ZarzakhLock?.ExitSystem) is not { } pins)
                throw new ArgumentException("No stargate route.");
            var security = Galaxy.CountSecurity(sde, path.Skip(1));
            var approvedSecurity = Galaxy.CountSecurity(sde, path.Skip(1).Take(approvedHops));
            if (!request.AllowInsecureRoute && !security.FitsWithin(approvedSecurity))
                throw new ArgumentException($"Route includes {security.Low:N0} low-sec and {security.Null:N0} null-sec jumps. Confirm the route with the pilot.");
            return new(path, pins, previous);

            List<long>? PlanLeg(long from, long to, bool secure)
                => Galaxy.Route(sde, from, to, secure, from == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null);
        }

        private void ForgetWrittenRoute(long characterId, (long Id, string Name, string Actor, WriteSource Source)? written = null)
        {
            lock (_routeGate)
            {
                Reset();
                if (written is { } target)
                {
                    _destination = target.Name;
                    _unwatchedDestination = (target.Id, target.Actor, target.Source);
                    _failure = "Route unavailable";
                }
                SaveRoute(characterId);
            }
        }

        private static bool QueueMatches(RouteWatch.State route, List<RouteService.Destination>? queue)
            => queue is { Count: > 0 } && route.Destinations.SequenceEqual(queue.Select(w => w.SystemId ?? 0));

        private void RecordWatch(string actor, WriteSource source, long? pilotId, long? destination, string? name, string outcome)
            => _owner._receipts?.Record(actor, pilotId, "route_watch", destination?.ToString() ?? "route_watch", name ?? "Route Watch", outcome, source);

        internal RerouteState StopReroute(PilotFix fix, Guid routeId, string actor, WriteSource source)
        {
            var pilot = fix.Who!;
            lock (_routeGate)
            {
                if (_managedRouteId != routeId || Watch.Current is null)
                    throw new InvalidOperationException("Route changed.");

                if (!_autoStopped)
                {
                    _autoStopped = true;
                    _routeChange = null;
                    SaveRoute(pilot.CharacterId);
                    _owner._receipts?.Record(actor, pilot.CharacterId, "route_watch", routeId.ToString(), _destination ?? "Route Watch", "Auto reroute stopped", source);
                    Announce(new(pilot.CharacterId, pilot.Name, "Auto reroute stopped"), RerouteStopped);
                }
                return RerouteViewLocked(fix) ?? new RerouteState(null, null);
            }
        }

        internal RerouteState? RerouteView(PilotFix fix)
        {
            lock (_routeGate) return RerouteViewLocked(fix);
        }

        private RerouteState? RerouteViewLocked(PilotFix fix)
        {
            if (!_owner._settings.Current.Enabled || fix.Who is not { } pilot) return null;
            var now = Now;
            var watching = _owner._settings.Current.Killfeed;
            var warning = _routeWarning is { } cue && cue.PilotId == pilot.CharacterId && cue.Expires > now
                && _warningRoute is { } route && route == Watch.Current && route.Here == fix.SystemId
                && watching ? cue : null;
            var avoided = watching && _autoStopped && _avoidedCamp is { } camp && camp.PilotId == pilot.CharacterId
                && camp.Expires > now && camp.Place != warning?.Place ? camp : null;
            if (warning is null)
            {
                warning = avoided;
                avoided = null;
            }
            var change = _routeChange is { } result && result.PilotId == pilot.CharacterId
                && (result.StopRouteId is not null && result.StopRouteId == _managedRouteId || now < _changeUntil) ? result : null;
            return warning is null && change is null ? null : new(warning, change, avoided);
        }

        internal async Task CheckRerouteAsync(CancellationToken ct)
        {
            if (!await _waypointWrites.WaitAsync(0, ct)) return;
            try
            {
                DiversionWrite? write;
                lock (_routeGate) write = AssessRoute(Fix, allowHourlyLookup: _owner._universe is not null);
                if (write is null) return;

                var hourly = write.NeedsHourlyKills ? await _owner.ReadHourlyKillsAsync(ct) : null;
                Task pending;
                lock (_routeGate)
                {
                    var now = Now;
                    if (write.Warning.Expires <= now) return;
                    var fix = Fix;
                    if (fix.Who?.GrantId != write.Grant || fix.SystemId != write.Route.Here
                        || _managedRouteId != write.RouteId || Watch.Current != write.Route || fix.Sde != write.Map
                        || fix.ZarzakhLock?.ExitSystem != write.LockedExit)
                        return;
                    if (write.NeedsHourlyKills)
                    {
                        // Intel and coverage can change while the ESI read is in flight.
                        if (AssessRoute(fix, hourly) is not { } reconsidered) return;
                        write = reconsidered;
                    }
                    else
                    {
                        var reason = Blocker(fix, write.Route, write.Warning.Crossing!.Value, now)
                            ?? (HasCoverage(write.Signal, write.Route, write.Detour, now) ? null : NoSaferRoute);
                        if (reason is not null)
                        {
                            MarkNotRerouted(write.Warning, write.Incident, reason);
                            return;
                        }
                    }
                    // The archive can change while the position feature still has the previous graph.
                    if (_owner._sde is { } sde && write.Map.Source is { } source && source != sde.ZipStamp)
                        return;
                    ct.ThrowIfCancellationRequested();
                    pending = ApplyDiversionAsync(write);
                }
                await pending;
            }
            finally { _waypointWrites.Release(); }
        }

        private string? Blocker(PilotFix fix, RouteWatch.State route, int crossing, DateTime now)
        {
            if (!_owner._settings.Current.AutoReroute || !_owner._settings.Current.Enabled || !_owner._settings.Current.Killfeed) return AutoOff;
            if (_autoStopped) return Stopped;
            if (route.WatchOnly) return WatchOnly;
            if (!fix.Online) return PilotOffline;
            if (crossing == 1 && !fix.ConfirmedDocked(now)) return NextGate;
            if (_owner._characters is null || fix.Who?.Scopes.Contains(CharacterDataService.WaypointScope) != true
                || _managedRouteId is null || !route.Pinned || !QueueMatches(route, _waypoints) || Watch.WaypointVisitPending())
                return WaypointAccess;
            return null;
        }

        private DiversionWrite? AssessRoute(PilotFix fix, EsiPage<List<SystemKills>>? hourly = null, bool allowHourlyLookup = false)
        {
            _routeWarning = null;
            _warningRoute = null;
            var now = Now;
            FollowMoves(now, fix);
            if (fix.Who is not { } pilot || Watch.Current is not { } route
                || State(fix, route) != "watching" || fix.Sde is not { } sde) return null;

            ReadDemoCamp(fix, route, now);
            var signals = _owner._killfeed.Threats.Camps(now)
                .Where(camp => sde.GateDestinations.ContainsKey(camp.GateId))
                .Select(camp => new Signal(camp.SystemId, sde.GateDestinations[camp.GateId], RouteService.CampRank(camp),
                    camp.LastKill, camp.Received)).ToList();
            if (_demoCamp is { } demo && demo.Pilot == pilot.CharacterId && now - demo.At < CampFreshness)
                signals.Add(new(demo.System, demo.Other, 3, demo.At, demo.At, Demo: true));

            foreach (var expired in _campIncidents.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToList())
                _campIncidents.Remove(expired);
            var incidents = new Dictionary<Signal, Incident>();
            foreach (var signal in signals.Where(signal => signal.Rank == 3 && now - signal.At < CampFreshness))
            {
                var key = (Math.Min(signal.System, signal.Other), Math.Max(signal.System, signal.Other), signal.Demo);
                if (!_campIncidents.TryGetValue(key, out var incident)) _campIncidents[key] = incident = new();
                var until = signal.At + IncidentQuiet;
                if (until > incident.Until) incident.Until = until;
                incidents[signal] = incident;
            }

            var path = route.Systems.Skip(route.Index).ToList();
            var lockedExit = fix.ZarzakhLock?.ExitSystem;
            var horizon = fix.ConfirmedDocked(now) ? route.JumpsLeft : Math.Min(4, route.JumpsLeft);
            var bySide = incidents.Keys.ToLookup(signal => (signal.System, signal.Other));
            var chat = _owner._chat?.Gates(pilot.CharacterId, now).Where(report => report.Hostile).ToList() ?? [];
            for (var crossing = 1; crossing <= horizon; crossing++)
            {
                var from = path[crossing - 1];
                var to = path[crossing];
                var signal = bySide[(from, to)].Concat(bySide[(to, from)]).MaxBy(candidate => candidate.At);
                if (signal is null) continue;

                var incident = incidents[signal];
                var place = $"{SystemName(fix, signal.System)} / {SystemName(fix, signal.Other)} gate";
                var ahead = crossing == 1 ? "1 jump ahead" : $"{crossing} jumps ahead";
                var warning = new RouteNotice(pilot.CharacterId, pilot.Name, "Likely camp", place,
                    signal.Demo ? $"{ahead} · Demo" : ahead, Expires: signal.At + CampFreshness,
                    Crossing: crossing, CampSystem: SystemName(fix, to),
                    CampSide: signal.System == from ? "departure" : "arrival");
                _warningRoute = route;

                var reason = Blocker(fix, route, crossing, now);
                if (reason is null)
                {
                    if (incident.Attempted)
                        reason = NoSaferRoute;
                    else if (incident.Failures >= MaxWriteFailures || now < incident.RetryAt)
                        reason = WaypointAccess;
                    else if (PlanDiversion(route, sde, path, signals.Where(s => !s.Demo || s == signal).ToList(),
                        chat, crossing, lockedExit) is not { } detour)
                        reason = NoSaferRoute;
                    else if (!detour.WithinSecurityLimit)
                    {
                        reason = AddsLowSec;
                        var detail = WithSecurity($"Detour {detour.ExtraJumps:+0;-0;+0}", detour.Security);
                        warning = warning with { Detail = $"{warning.Detail} · {detail}" };
                    }
                    else
                    {
                        var covered = HasCoverage(signal, route, detour, now);
                        var canUseFallback = !covered && (allowHourlyLookup || HasHourlyActivity(hourly, signal.System, now))
                            && CanCorroborate(signal, route, detour, chat, now);
                        if (covered || canUseFallback)
                            return new(_managedRouteId!.Value, pilot.GrantId, route, sde, signal, warning, incident, _waypoints!,
                                detour, lockedExit, NeedsHourlyKills: !covered && allowHourlyLookup);
                        reason = NoSaferRoute;
                    }
                }

                // Keep the nearest unresolved crossing on the board, even while looking for a later detour.
                MarkNotRerouted(warning, incident, reason);
                if (crossing > 1 && !incident.Attempted) break;
            }
            return null;
        }

        private void MarkNotRerouted(RouteNotice warning, Incident incident, string reason)
        {
            var decision = warning with { Title = NotRerouted, Reason = reason };
            if (_routeWarning is null || _routeWarning.Crossing == warning.Crossing)
                _routeWarning = decision;
            if (incident.AnnouncedReason == reason) return;
            incident.AnnouncedReason = reason;
            Announce(decision, RerouteWarning);
        }

        private bool HasCoverage(Signal signal, RouteWatch.State route, RouteService.Diversion detour, DateTime now)
            => signal.Demo || signal.Observed is { } observed
                && _owner.HasFeedCoverage(RerouteSystems(route, detour), signal.System, signal.At, observed, now);

        private static IEnumerable<long> RerouteSystems(RouteWatch.State route, RouteService.Diversion detour)
            => route.Systems.Skip(route.Index).Concat(detour.Path).Distinct();

        // The hourly snapshot corroborates system activity. The camp and chat identify the gate.
        // Preserve continuous killmail history on both paths up to the short gap.
        private bool CanCorroborate(Signal signal, RouteWatch.State route, RouteService.Diversion detour,
            List<ChatIntelFeature.GateIntel> chat, DateTime now)
            => signal.Observed is { } observed && signal.At <= observed && observed <= now
                && chat.Any(report => report.System == signal.System && report.Other == signal.Other && now - report.At < CampFreshness)
                && _owner._killfeed.CoversRoute(RerouteSystems(route, detour), now.AddMinutes(-45), now - CorroboratedGap, requireLiveSource: false);

        private static bool HasHourlyActivity(EsiPage<List<SystemKills>>? hourly, long system, DateTime now)
            => hourly is { FreshUntil: { } until, ModifiedAt: { } asOf, Data: { } kills }
                && now < until && now.AddHours(-1) < asOf && asOf <= now
                && kills.Any(row => row.SystemId == system && (row.ShipKills > 0 || row.PodKills > 0));

        internal IEnumerable<long> BackfillRouteSystems()
        {
            lock (_routeGate)
            {
                if (Watch.Current is not { } route || State(Fix, route) != "watching") return [];
                return _evaluation is { } plan && plan.Route == route
                    ? [.. route.Systems.Skip(route.Index), .. plan.CandidateSystems]
                    : route.Systems.Skip(route.Index).ToArray();
            }
        }

        private RouteService.Diversion? PlanDiversion(RouteWatch.State route, SdeLite sde, List<long> path,
            List<Signal> signals, List<ChatIntelFeature.GateIntel> chat, int crossing, long? lockedExit)
        {
            signals.AddRange(chat.Select(report => new Signal(report.System, report.Other, 3, report.At, report.Observed)));
            if (_evaluation is { } previous && previous.Route == route && previous.Map == sde
                && previous.Crossing == crossing && previous.LockedExit == lockedExit
                && previous.Evidence.SequenceEqual(signals)) return previous.Detour;
            var gates = signals.GroupBy(s => (s.System, s.Other)).ToDictionary(g => g.Key, g => g.Max(s => s.Rank));
            var candidateSystems = new HashSet<long>();
            var detour = RouteService.Divert(sde, path, _waypoints!, gates, crossing, lockedExit, candidateSystems, allowNextGate: crossing == 1);
            _evaluation = new(route, sde, signals, crossing, lockedExit, detour, candidateSystems);
            return detour;
        }

        private async Task ApplyDiversionAsync(DiversionWrite write)
        {
            var pilotId = write.Warning.PilotId;
            var failure = await ReplaceWaypointsAsync(pilotId, write.Detour.Waypoints, write.Grant);
            var success = failure is null;
            var mayHaveChanged = failure?.MayHaveChanged == true;
            var restored = mayHaveChanged && await RestoreWaypointsAsync(pilotId, write.Previous, write.Grant);
            var destination = write.Detour.Waypoints[^1];
            _owner._receipts?.Record("Board Computer", pilotId, "destination", destination.Id.ToString(), destination.Name,
                success ? "Rerouted" : restored ? "Previous waypoints restored" : mayHaveChanged ? "Outcome unconfirmed" : "Failed", WriteSource.Computer);

            lock (_routeGate)
            {
                var fix = Fix;
                if (success)
                    write.Incident.Attempted = true;
                else
                {
                    write.Incident.Failures++;
                    write.Incident.RetryAt = Now + RetryDelay;
                }

                var notice = write.Warning with
                {
                    Title = success ? "Rerouted" : "Reroute failed",
                    Place = success ? $"Avoided {write.Warning.Place}" : write.Warning.Place,
                    Detail = success ? WithSecurity(JumpCost(write.Detour.ExtraJumps),
                        write.Detour.Security - write.Detour.PreviousSecurity, signed: true)
                        : restored ? "Waypoints restored" : mayHaveChanged ? "Waypoints unconfirmed" : null,
                    Expires = null,
                    ExtraJumps = success ? write.Detour.ExtraJumps : null,
                    Reason = success ? null : WaypointAccess
                };
                if (fix.Who?.GrantId == write.Grant && _managedRouteId == write.RouteId)
                {
                    if (success)
                    {
                        FollowMoves(Now, fix);
                        SetPinnedWatch(fix, write.Detour.Path, write.Detour.Waypoints, write.Route.SetBy,
                            write.Route.AttributionSource, write.Route.TripId);
                        if (_managedRouteId == write.RouteId)
                            _avoidedCamp = write.Warning with { Title = "Camp avoided", Detail = write.Signal.Demo ? "Demo" : null };
                        _routeWarning = null;
                        _warningRoute = null;
                        if (!_autoStopped && _managedRouteId == write.RouteId)
                            notice = notice with { StopRouteId = write.RouteId };
                    }
                    else if (mayHaveChanged && !restored)
                    {
                        Watch.Clear();
                        ForgetWaypoints();
                        _failure = "Waypoints unconfirmed";
                    }
                    _routeChange = notice;
                    _changeUntil = Now.AddSeconds(30);
                    SaveRoute(pilotId);
                }
                else if (success || mayHaveChanged && !restored)
                    ForgetWrittenRoute(pilotId);
                Announce(notice, RerouteResult);
            }

            static string JumpCost(int extra)
                => $"{extra:+0;-0;+0} {(Math.Abs(extra) == 1 ? "jump" : "jumps")}";
        }

        private static string WithSecurity(string detail, Galaxy.SecurityCounts counts, bool signed = false)
        {
            if (counts.Low != 0) detail += $" · {Count(counts.Low)} low-sec";
            if (counts.Null != 0) detail += $" · {Count(counts.Null)} null-sec";
            return detail;

            string Count(int count) => signed ? $"{count:+0;-0}" : count.ToString();
        }

        private void SetPinnedWatch(PilotFix fix, List<long> path, List<RouteService.Destination> waypoints, string? actor,
            WriteSource source, Guid? tripId)
        {
            var offset = path.IndexOf(fix.SystemId);
            var destination = waypoints[^1].Name;
            if (offset < 0)
            {
                Reset();
                _destination = destination;
                _ended = "off_route";
                return;
            }

            var stops = RouteWatch.WaypointIndices(path, waypoints.Select(w => w.SystemId!.Value).ToList())!;
            var passed = offset == 0 ? 0 : stops.TakeWhile(hop => hop <= offset).Count();
            var queueKnown = waypoints.Take(passed).All(point => point.Id == point.SystemId);
            var targets = waypoints.Skip(passed).ToList();
            _destination = destination;
            _unwatchedDestination = null;
            _watchOnly = false;
            _ended = null;
            _failure = null;
            LeadTime?.Reset();
            if (targets.Count == 0)
            {
                Watch.Clear();
                ForgetWaypoints();
                _ended = "arrived";
                return;
            }

            var now = Now;
            Watch.Restore(new(targets.Select(w => w.SystemId!.Value).ToList(), path.Skip(offset).ToList(),
                Index: 0, Secure: false, Source: "set", Following: true, SetAt: now, LastMove: now, Pinned: true)
                { TripId = tripId ?? Guid.NewGuid(), SetBy = actor, AttributionSource = source });
            _waypoints = queueKnown ? targets : null;
            _evaluation = null;
        }

        private async Task<bool> RestoreWaypointsAsync(long pilotId, List<RouteService.Destination>? previous, Guid grant)
            => previous is { Count: > 0 } && await ReplaceWaypointsAsync(pilotId, previous, grant) is null;

        private async Task<WaypointFailure?> ReplaceWaypointsAsync(long pilotId, List<RouteService.Destination> queue, Guid grant)
        {
            for (var i = 0; i < queue.Count; i++)
            {
                try { await _owner._characters!.SetWaypointAsync(pilotId, queue[i].Id, i != 0, first: false, CancellationToken.None, grant); }
                catch (Exception ex) when (WriteFailed(ex))
                {
                    _owner._logger?.LogWarning(ex, "Waypoint write {Index} of {Count} failed for {Pilot}", i + 1, queue.Count, pilotId);
                    return new(ex, i > 0 || WriteUnconfirmed(ex));
                }
            }
            return null;
        }

        private void Announce(RouteNotice notice, string rule)
        {
            var text = string.Join(" · ", new[] { notice.Title, notice.Pilot, notice.Place, notice.Reason, notice.Detail }.OfType<string>());
            _owner._alerts.Raise(2, "route", text, facts: new AlertFacts(rule, Subject: notice.Place,
                Payload: notice, CharacterId: notice.PilotId));
        }

        private void ReadDemoCamp(PilotFix fix, RouteWatch.State route, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(_owner._demoCampFile) || !File.Exists(_owner._demoCampFile)) return;
            try
            {
                var words = File.ReadAllText(_owner._demoCampFile).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length != 2 || !long.TryParse(words[0], out var pilot) || pilot != fix.Who?.CharacterId
                    || !int.TryParse(words[1], out var jumps) || jumps is < 2 or > 3 || route.JumpsLeft < jumps) return;
                File.Delete(_owner._demoCampFile);
                _demoCamp = new(pilot, route.Systems[route.Index + jumps], route.Systems[route.Index + jumps - 1], now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _owner._logger?.LogDebug(ex, "Demo route camp file unavailable");
            }
        }
    }
}
