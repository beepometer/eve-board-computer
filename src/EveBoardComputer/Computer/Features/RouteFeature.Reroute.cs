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
    private static readonly TimeSpan ChatCorroborationFreshness = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CorroboratedGap = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private const int MaxWriteFailures = 3;
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromSeconds(10);

    private readonly CharacterDataService? _characters;
    private readonly UniverseService? _universe;
    private readonly SemaphoreSlim _hourlyKillsGate = new(1);
    private EsiPage<List<SystemKills>>? _hourlyKills;
    private DateTime _retryHourlyKillsAt;
    private readonly ILogger<RouteFeature>? _logger;
#if DEBUG
    private readonly string? _debugCampFile = Environment.GetEnvironmentVariable("EVEBC_ROUTE_CAMP_FILE");
#endif

    private sealed class Incident
    {
        internal DateTime Until;
        internal string? AnnouncedReason;
        internal bool Attempted;
        internal int Failures;
        internal DateTime RetryAt;
    }

    private sealed record Signal(long System, long Other, int Rank, DateTime At, DateTime? Observed,
        DateTime Until, CynoAttribution? Attribution = null, bool CynoOnly = false)
    {
        internal bool Actionable => Rank == 3;
        internal bool Matches(long from, long to) => (System, Other) == (from, to) || (System, Other) == (to, from);
    }
    private sealed record Evaluation(RouteWatch.State Route, SdeLite Map, List<Signal> Evidence,
        int Crossing, long? LockedExit, bool AllowNextGate, int MaxExtraJumps, RouteService.Diversion? Detour, HashSet<long> CandidateSystems,
        Dictionary<(long System, long Other), int> Gates, int? ExtraJumpsWithNextGateChange);
    private sealed record DiversionWrite(Guid RouteId, PilotFix Position, RouteWatch.State Route, Signal Signal, RouteNotice Warning, Incident Incident,
        RouteService.Diversion Detour, int ForkDistance, bool AtPendingFork, bool NeedsHourlyKills, long HistoryRevision);
    internal sealed record RouteNotice(long PilotId, string Pilot, string Title, string? Place = null,
        string? Detail = null, Guid? StopRouteId = null, DateTime? Expires = null, int? ExtraJumps = null,
        string? Reason = null, int? Crossing = null, string? CampSystem = null, string? CampSide = null, bool Braked = false,
        CynoAttribution? Attribution = null, DateTime? EvidenceAt = null, bool AutopilotOn = false);
    internal sealed record RerouteState(RouteNotice? Warning, RouteNotice? Change, RouteNotice? AvoidedCamp = null);

    private static bool WriteUnconfirmed(Exception ex)
        => ex is HttpRequestException or OperationCanceledException or EsiApiException { StatusCode: 0 or >= 500 };

    private static bool WriteFailed(Exception ex)
        => WriteUnconfirmed(ex) || ex is EsiApiException or Auth.SsoException or NotLoggedInException or IOException or UnauthorizedAccessException;

    internal sealed class WaypointRecoveryException(string message, long[] acknowledged, bool restored, Exception cause)
        : ToolUserException(message, cause)
    {
        internal IReadOnlyList<long> Acknowledged { get; } = acknowledged;
        internal bool Restored { get; } = restored;
    }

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
            && _killfeed.CoversWatchedRoute(systems, now.AddMinutes(-ThreatField.CampWindowMinutes), now - KillfeedFeature.Freshness);

    internal RerouteState? RerouteView(PilotFix fix) => RouteFor(fix).RerouteView(fix);

    internal Task CheckRerouteAsync(CancellationToken ct)
        => Task.WhenAll(ActiveRoutes().Select(route => route.CheckRerouteAsync(ct)));

    internal const string CampAhead = "Camp ahead";
    internal const string DetourSet = "Detour set";
    internal static string NoticeTitle(RouteNotice notice)
        => notice.Title switch { "Rerouted" or "Camp avoided" => DetourSet, "Auto reroute stopped" => notice.Title, _ => CampAhead };

    internal const string NotRerouted = "Not rerouted";
    internal const string NextGate = "NEXT GATE";
    internal const string NoSaferRoute = "NO SAFER ROUTE";
    internal const string CommittedGate = "NEXT GATE COMMITTED";
    internal const string DetourCoverage = "DETOUR COVERAGE";
    internal const string DetourLimit = "DETOUR OVER LIMIT";
    internal const string AwaitingFork = "AWAITING FORK";
    internal const string AlreadyRerouted = "ALREADY REROUTED";
    internal const string AddsLowSec = "ADDS LOW-SEC";
    internal const string AutoOff = "AUTO OFF";
    internal const string Stopped = "STOPPED";
    internal const string WatchOnly = "WATCH ONLY";
    internal const string PilotOffline = "PILOT OFFLINE";
    internal const string PositionUnknown = "POSITION UNKNOWN";
    internal const string WaypointAccess = "WAYPOINT ACCESS";
    internal const string UnconfirmedCamp = "CAMP UNCONFIRMED";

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
        private readonly Dictionary<(Guid Trip, long A, long B), Incident> _campIncidents = [];
        private List<RouteService.Destination>? _waypoints;
        private Guid? _managedRouteId;
        private Guid? _managedGrant;
        private bool _autoStopped;
        private bool _stopSaved;
        internal Task RerouteWorker { get; private set; } = Task.CompletedTask;
        private RouteNotice? _routeWarning;
        private RouteWatch.State? _warningRoute;
        private RouteNotice? _avoidedCamp;
        private RouteNotice? _routeChange;
        private DateTime _changeUntil;
        private (IReadOnlyList<long> Path, int Index)? _detourEnd;
        private Evaluation? _evaluation;
        private Evaluation? _advisoryEvaluation;
        private (RouteWatch.State Route, bool FreeToReroute, RouteNotice Notice)? _detourAdvisory;
        private (Guid Trip, long Camp, long Other, long Fork)? _pendingFork;
#if DEBUG
        private (Guid TripId, Signal Evidence)? _debugCamp;
#endif

        private void ForgetWaypoints()
        {
            _waypoints = null;
            _managedRouteId = _managedGrant = null;
            _pendingFork = null;
            _visitedPin = null;
            _autoStopped = _stopSaved = false;
            _routeWarning = _routeChange = _avoidedCamp = _restoredWarning = null;
            _detourEnd = null;
            _warningRoute = null;
            _evaluation = _advisoryEvaluation = null;
            _detourAdvisory = null;
#if DEBUG
            _debugCamp = null;
#endif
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

            if (current.Here == previous.Destinations[reached - 1]
                && reached <= _waypoints.Count && _waypoints[reached - 1].Via)
                _visitedPin = (current.TripId, current.Here, current.LastMove);
            _waypoints = reached > _waypoints.Count ? null : _waypoints.Skip(reached).ToList();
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
            finally
            {
                lock (_routeGate) EndWaypointWrite();
                _waypointWrites.Release();
            }
        }

        private sealed record PinnedPlan(List<long> Path, List<RouteService.Destination> Waypoints);
        private sealed record WaypointFailure(Exception Error, bool MayHaveChanged, int Written = 0);
        private sealed class WaypointContextChangedException() : InvalidOperationException("Pilot position or route changed.");

        private bool OwnsWaypoints(PilotFix fix)
            => _managedGrant is { } grant && fix.Who?.GrantId == grant;

        private bool IsWatchOnly(RouteWatch.State route) => route.WatchOnly || _managedRouteId is not null && _managedGrant is null;

        private bool HasGrant(long pilotId, Guid grant)
        {
            try { return _owner._characters?.Characters.Any(pilot => pilot.CharacterId == pilotId && pilot.GrantId == grant) == true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _owner._logger?.LogWarning(ex, "Could not verify the login for {Pilot}", pilotId);
                return false;
            }
        }

        private static bool SamePosition(PilotFix before, PilotFix now)
            => before.Who?.GrantId == now.Who?.GrantId && before.PositionRevision == now.PositionRevision
                && before.SystemId == now.SystemId && before.Sde == now.Sde
                && before.ZarzakhLock?.ExitSystem == now.ZarzakhLock?.ExitSystem;

        private static bool CanSetRoute(PilotFix fix, DateTime now)
            => fix.Online && fix.HasOnlineEvidence(now) && fix.HasPositionEvidence(now);

        // The archive can change while the position feature still has the previous graph.
        private bool MapMatchesArchive(SdeLite? map)
            => map is not null && (_owner._sde is not { } sde || map.Source is not { } source || source == sde.ZipStamp);

        private async Task<object> SetWaypointAsync(RouteRequest request, long characterId, long waypoint, CancellationToken ct)
        {
            var characters = _owner._characters ?? throw new InvalidOperationException("Waypoints unavailable.");
            var login = characters.RequireCharacter(characterId);
            var grant = login.GrantId;
            if (request.ExpectedGrant is { } expected && expected != grant)
                throw new NotLoggedInException("Pilot login changed.");
            if (!login.Scopes.Contains(CharacterDataService.WaypointScope))
                throw new NotLoggedInException($"{login.Name}'s login lacks {CharacterDataService.WaypointScope}.");

            var fixBeforeLookup = Fix;
            if (waypoint >= SearchService.FirstPlayerItemId
                && (!request.WaypointOnly || RouteService.DisplayName(request.DestinationName) is null))
            {
                var target = await RouteService.ResolveStructureAsync(waypoint, systemId: null,
                    fixBeforeLookup.Sde, characters.Search, ct, characters, login);
                if (!request.WaypointOnly && request.DestinationSystemId > 0 && target.SystemId is { } system
                    && system != request.DestinationSystemId)
                    throw new ArgumentException("Waypoint system changed.");
                request = request with { DestinationName = target.Name, DestinationSystemId = target.SystemId ?? 0 };
            }
            var destination = RouteService.DestinationLabel(waypoint, request.DestinationSystemId,
                request.DestinationName, fixBeforeLookup.Sde, characters.Universe);
            void Record(string outcome) => _owner._receipts?.Record(request.Actor, characterId, "destination", waypoint.ToString(), destination, outcome, request.AttributionSource);

            if (request.WaypointOnly)
            {
                if (request.Systems is not null) throw new ArgumentException("Use a checked route or waypoint only.");
                bool skip;
                lock (_routeGate)
                {
                    FollowMoves(Now, Fix);
                    skip = !request.AddWaypoint && SameQueue(Fix, [waypoint]);
                    if (!skip) BeginWaypointWrite();
                }
                try
                {
                    if (!skip) await characters.SetWaypointAsync(characterId, waypoint, request.AddWaypoint, request.First, ct, grant);
                }
                catch (Exception ex) when (WriteFailed(ex))
                {
                    Record(WriteReceipts.Failed(ex));
                    if (WriteUnconfirmed(ex)) ForgetWrittenRoute(characterId);
                    throw;
                }
                Record(request.AddWaypoint ? "Added" : "Set");
                var cleared = ForgetWrittenRoute(characterId, request.AddWaypoint ? null : (waypoint, destination, request.Actor, request.AttributionSource));
                RecordWatch(request.Actor, request.AttributionSource, characterId, waypoint, destination, "Watch unavailable");
                return new RouteService.WatchFailure(false, "unavailable", cleared ? "Route watch cleared" : "Route unverified");
            }

            PilotFix position;
            PinnedPlan pinned;
            RouteWatch.State? original;
            Guid? oldRouteId;
            bool wasStopped;
            bool sameQueue;
            lock (_routeGate)
            {
                position = Fix;
                if (position.Who?.GrantId != grant) throw new NotLoggedInException("Pilot login changed.");
                if (request.RequireFollowed && _owner._pilot.Now.Who?.CharacterId != characterId)
                    throw new EngineCharacterMismatchException("Followed pilot changed.");
                FollowMoves(Now, position);
                pinned = PlanPinnedRoute(request, waypoint, destination, position);
                original = Watch.Current;
                oldRouteId = _managedRouteId;
                wasStopped = _autoStopped;
                sameQueue = SameQueue(position, pinned.Waypoints.Select(point => point.Id));
                if (!sameQueue) BeginWaypointWrite();
            }

            using var timeout = new CancellationTokenSource(WriteBudget, _owner._time);
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var failure = sameQueue ? null : await ReplaceWaypointsAsync(characterId, pinned.Waypoints, grant, Validate, batch.Token);
            var sameGrant = failure is null && HasGrant(characterId, grant);
            lock (_routeGate)
            {
                if (failure is null && (!sameGrant || !StillCurrent()))
                    failure = new(new WaypointContextChangedException(), MayHaveChanged: !sameQueue,
                        Written: sameQueue ? 0 : pinned.Waypoints.Count);
                if (failure is null)
                {
                    var actor = request.AddWaypoint && request.First ? original?.SetBy : request.Actor;
                    var source = request.AddWaypoint && request.First
                        ? original?.AttributionSource ?? WriteSource.Unknown : request.AttributionSource;
                    var tripId = request.AddWaypoint && request.First ? original?.TripId : null;
                    if (!request.AddWaypoint) ForgetWaypoints();
                    SetPinnedWatch(pinned.Path, pinned.Waypoints, actor, source, tripId);
                    _managedRouteId ??= Guid.NewGuid();
                    _managedGrant = grant;
                    if (_writingSince is { } started) WroteWaypoints(started, "Waypoints updated.");
                    FollowMoves(Now, Fix);
                    SaveRoute(characterId);
                    Record(request.AddWaypoint ? "Added" : "Set");
                    RecordWatch(request.Actor, request.AttributionSource, characterId, waypoint, destination,
                        Watch.Current is not null ? "Watch set" : _ended == "arrived" ? "Arrived" : "Watch unavailable");
                    return Status();
                }
            }

            var restored = failure.MayHaveChanged && oldRouteId is { } routeId
                && await RestoreWaypointsAsync(characterId, routeId, grant, wasStopped);
            if (failure.MayHaveChanged && !restored)
                InvalidateUnconfirmedRoute(characterId, oldRouteId, original?.TripId);
            Record(restored ? "Previous waypoints restored" : failure.MayHaveChanged ? "Outcome unconfirmed" : "Failed");
            if (failure.MayHaveChanged)
            {
                var partial = failure.Written > 0 && failure.Written < pinned.Waypoints.Count;
                var acknowledged = pinned.Waypoints.Take(failure.Written).Select(w => w.Id).ToArray();
                var confirmed = failure.Written == 0 ? "EVE acknowledged no waypoint writes."
                    : $"EVE acknowledged waypoint IDs {string.Join(", ", acknowledged)} during the update.";
                var outcome = restored ? "Previous waypoints restored."
                    : "The current waypoint queue is unconfirmed. Check the route in EVE before retrying.";
                var heading = partial ? "Partial waypoint write." : "Waypoint update interrupted.";
                var message = $"{heading} {confirmed} {outcome} {failure.Error.Message}";
                throw new WaypointRecoveryException(message, acknowledged, restored, failure.Error);
            }
            ExceptionDispatchInfo.Throw(failure.Error);
            throw new InvalidOperationException();

            bool StillCurrent()
            {
                var fix = Fix;
                return SamePosition(position, fix) && CanSetRoute(fix, Now) && Watch.Current == original
                    && _autoStopped == wasStopped && (!request.RequireFollowed || _owner._pilot.Now.Who?.CharacterId == characterId);
            }

            void Validate()
            {
                lock (_routeGate)
                    if (!StillCurrent()) throw new WaypointContextChangedException();
            }
        }

        private PinnedPlan PlanPinnedRoute(RouteRequest request, long waypoint, string destination, PilotFix fix)
        {
            if (fix.Sde is not { } sde || !CanSetRoute(fix, Now) || request.DestinationSystemId == 0)
                throw new InvalidOperationException("Route unavailable.");
            if (waypoint < SearchService.FirstPlayerItemId && waypoint != request.DestinationSystemId
                && sde.StationSystem.GetValueOrDefault(waypoint) != request.DestinationSystemId)
                throw new ArgumentException("Waypoint system changed.");

            var watch = Watch.Current;
            var previous = watch is { Pinned: true, Following: true } && watch.Here == fix.SystemId
                && OwnsWaypoints(fix) && !Watch.WaypointVisitPending() ? _waypoints : null;
            if (request.AddWaypoint && previous is null)
                throw new InvalidOperationException("Waypoint queue unavailable.");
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
            return new(path, pins);

            List<long>? PlanLeg(long from, long to, bool secure)
                => Galaxy.Route(sde, from, to, secure, from == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null);
        }

        private bool ForgetWrittenRoute(long characterId, (long Id, string Name, string Actor, WriteSource Source)? written = null)
        {
            lock (_routeGate)
            {
                var cleared = Watch.Current is not null;
                Reset();
                if (written is { } target)
                {
                    _destination = target.Name;
                    _unwatchedDestination = (target.Id, target.Actor, target.Source);
                    _failure = "Route unavailable";
                }
                SaveRoute(characterId);
                return cleared;
            }
        }

        private bool SameQueue(PilotFix fix, IEnumerable<long> intended) => OwnsWaypoints(fix)
            && Watch.Current is { Following: true } route && route.Here == fix.SystemId && !Watch.WaypointVisitPending()
            && QueueMatches(route, _waypoints) && intended.SequenceEqual(_waypoints!.Select(point => point.Id));

        private static bool QueueMatches(RouteWatch.State route, List<RouteService.Destination>? queue)
            => queue is { Count: > 0 } && route.WaypointLocations is { } locations
                && route.Destinations.SequenceEqual(queue.Select(w => w.SystemId ?? 0)) && locations.SequenceEqual(queue.Select(w => w.Id));

        private void RecordWatch(string actor, WriteSource source, long? pilotId, long? destination, string? name, string outcome)
            => _owner._receipts?.Record(actor, pilotId, "route_watch", destination?.ToString() ?? "route_watch", name ?? "Route Watch", outcome, source);

        internal RerouteState StopReroute(PilotFix fix, Guid routeId, string actor, WriteSource source)
        {
            var pilot = fix.Who!;
            RouteNotice? notice = null;
            RerouteState state;
            lock (_routeGate)
            {
                if (_managedRouteId != routeId || Watch.Current is null)
                    throw new InvalidOperationException("Route changed.");

                _autoStopped = true;
                if (!_stopSaved)
                {
                    SaveRoute(pilot.CharacterId, requireSuccess: true);
                    _stopSaved = true;
                    _routeChange = null;
                    _owner._receipts?.Record(actor, pilot.CharacterId, "route_watch", routeId.ToString(), _destination ?? "Route Watch", "Auto reroute stopped", source);
                    notice = new(pilot.CharacterId, pilot.Name, "Auto reroute stopped");
                }
                state = RerouteViewLocked(fix) ?? new RerouteState(null, null);
            }
            if (notice is not null) Announce(notice, RerouteStopped);
            return state;
        }

        internal RerouteState? RerouteView(PilotFix fix)
        {
            lock (_routeGate)
            {
                FollowMovesForRead(Now, fix);
                return RerouteViewLocked(fix);
            }
        }

        private RerouteState? RerouteViewLocked(PilotFix fix, IReadOnlyList<GateReport>? reports = null)
        {
            if (!_owner._settings.Current.Enabled || fix.Who is not { } pilot) return null;
            var now = Now;
            var watching = _owner._settings.Current.Killfeed;
            var warning = _routeWarning is { Crossing: { } crossing } cue && cue.PilotId == pilot.CharacterId
                && _warningRoute is { } route && route == Watch.Current && route.Here == fix.SystemId
                && (!cue.Braked || _campBrake?.OnApproach(fix, route) == true)
                && watching && CurrentWarningCamp(route, crossing) ? cue : null;
            var avoided = watching && _autoStopped && _avoidedCamp is { } camp && camp.PilotId == pilot.CharacterId
                && camp.Expires > now && camp.Place != warning?.Place ? camp : null;
            if (warning is { Braked: true } && _campBrake is { Reengaged: true } brake && AutopilotIs(fix, engaged: true))
                warning = warning with { Title = brake.ResumeText, Braked = false, AutopilotOn = true };
            if (warning is null)
            {
                warning = avoided;
                avoided = null;
            }
            var change = _routeChange is { } result && result.PilotId == pilot.CharacterId
                && (result.StopRouteId is not null && result.StopRouteId == _managedRouteId || now < _changeUntil) ? result : null;
            return warning is null && change is null ? null : new(warning, change, avoided);

            bool CurrentWarningCamp(RouteWatch.State route, int crossing)
            {
#if DEBUG
                // The debug hook injects a planner signal without adding a killmail to the feed.
                if (ActiveDebugCamp(route, now) is { } camp && crossing > 0 && crossing <= route.JumpsLeft
                    && camp.Matches(route.Systems[route.Index + crossing - 1], route.Systems[route.Index + crossing])) return true;
#endif
                return reports?.Any(report => report.Crossing == crossing && report.ActionableCamp)
                    ?? HasActionableCamp(fix, route, crossing, now);
            }
        }

        internal void StartRerouteCheck(CancellationToken stop)
        {
            if (RerouteWorker.IsCompleted)
                RerouteWorker = Task.Run(ObserveRerouteAsync, CancellationToken.None);

            async Task ObserveRerouteAsync()
            {
                try { await CheckRerouteAsync(stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception ex) { _owner._logger?.LogWarning(ex, "Reroute check failed for {Pilot}", _pilotId); }
            }
        }

        // A listener may need the waypoint writer. Publish urgent cues during I/O and join delivery
        // only after releasing the writer, preserving the order of this check's announcements.
        private sealed class RerouteAlerts
        {
            private Action? _pending;
            private Task _published = Task.CompletedTask;

            internal void Add(Action announce) => _pending += announce;

            internal void BeforeIo()
            {
                if (_pending is not { } batch) return;
                _pending = null;
                var previous = _published;
                _published = Task.Run(async () =>
                {
                    await previous;
                    batch();
                });
            }

            internal async Task FinishAsync()
            {
                await _published;
                _pending?.Invoke();
            }
        }

        internal async Task CheckRerouteAsync(CancellationToken ct)
        {
            var alerts = new RerouteAlerts();
            if (!await _waypointWrites.WaitAsync(0, ct)) return;
            try
            {
                DiversionWrite? write;
                CampBrakeWrite? brake;
                lock (_routeGate) (write, brake) = AssessRoute(Fix, alerts, allowHourlyLookup: _owner._universe is not null);

                EsiPage<List<SystemKills>>? hourly = null;
                if (write is { NeedsHourlyKills: true })
                {
                    alerts.BeforeIo();
                    hourly = await _owner.ReadHourlyKillsAsync(ct);
                    lock (_routeGate)
                    {
                        var fix = Fix;
                        if (!IsCurrent(write, fix)) return;
                        (write, brake) = AssessRoute(fix, alerts, hourly);
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (write is not null || brake is not null) alerts.BeforeIo();
                if (write is not null) await ApplyDiversionAsync(write, hourly, alerts, ct);
                else if (brake is not null) await ApplyCampBrakeAsync(brake, alerts, ct);
            }
            finally
            {
                lock (_routeGate) EndWaypointWrite();
                _waypointWrites.Release();
                await alerts.FinishAsync();
            }
        }

        private bool IsCurrent(DiversionWrite write, PilotFix fix)
            => _managedRouteId == write.RouteId && Watch.Current == write.Route && SamePosition(write.Position, fix)
                && MapMatchesArchive(fix.Sde);

        private string? Blocker(PilotFix fix, RouteWatch.State route, int crossing, DateTime now, bool atPendingFork = false)
        {
            if (!_owner._settings.Current.AutoReroute || !_owner._settings.Current.Enabled || !_owner._settings.Current.Killfeed) return AutoOff;
            if (_autoStopped) return Stopped;
            if (IsWatchOnly(route)) return WatchOnly;
            if (!fix.HasOnlineEvidence(now)) return PositionUnknown;
            if (!fix.Online) return PilotOffline;
            if (!fix.HasTravelPosition(now)) return PositionUnknown;
            if (!HasWaypointAccess(fix, route)) return WaypointAccess;
            if (crossing == 1 && _campBrake is { Succeeded: true, Reengaged: true } brake
                && brake.OnApproach(fix, route) && AutopilotIs(fix, engaged: true)) return NextGate;
            if (crossing == 1 && !FreeToReroute(fix, now) && !atPendingFork && !CanBrake(fix, route, now)) return NextGate;
            return null;
        }

        private bool HasWaypointAccess(PilotFix fix, RouteWatch.State route)
            => _owner._characters is not null && fix.Who?.Scopes.Contains(CharacterDataService.WaypointScope) == true
                && _managedRouteId is not null && OwnsWaypoints(fix) && route.Pinned && QueueMatches(route, _waypoints)
                && !Watch.WaypointVisitPending();

        private bool FreeToReroute(PilotFix fix, DateTime now) => fix.ConfirmedDocked(now)
            || AutopilotIs(fix, engaged: false);

        private (DiversionWrite? Diversion, CampBrakeWrite? Brake) AssessRoute(PilotFix fix, RerouteAlerts alerts,
            EsiPage<List<SystemKills>>? hourly = null, bool allowHourlyLookup = false)
        {
            var pending = _pendingFork;
            _pendingFork = null;
            _routeWarning = null;
            _warningRoute = null;
            _detourAdvisory = null;
            var now = Now;
            FollowMoves(now, fix);
            if (fix.Who is not { } pilot || Watch.Current is not { } route
                || State(fix, route) != "watching" || fix.Sde is not { } sde || !MapMatchesArchive(sde)) return default;

            var legs = RouteWatch.TravelLegs(route.Systems, route.Index, route.JumpsLeft).ToArray();
            var historyRevision = _owner._killfeed.RouteHistoryRevision;
#if DEBUG
            ReadDebugCamp(pilot.CharacterId, route, now);
#endif
            var signals = RouteSignals(route, legs, sde, now);

            foreach (var expired in _campIncidents.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToList())
                _campIncidents.Remove(expired);
            var incidents = new Dictionary<Signal, Incident>();
            foreach (var signal in signals.Where(signal => signal.Actionable))
            {
                var key = (route.TripId, Math.Min(signal.System, signal.Other), Math.Max(signal.System, signal.Other));
                if (!_campIncidents.TryGetValue(key, out var incident)) _campIncidents[key] = incident = new();
                if (signal.Until > incident.Until) incident.Until = signal.Until;
                incidents[signal] = incident;
            }

            var path = route.Systems.Skip(route.Index).ToList();
            var maxExtraJumps = _owner._settings.Current.MaxDetourExtraJumps;
            var lockedExit = fix.ZarzakhLock?.ExitSystem;
            var beforeLowSec = Galaxy.IsHighSec(sde, path[0]) && !Galaxy.IsHighSec(sde, path[1]);
            var bySide = incidents.Keys.ToLookup(signal => (signal.System, signal.Other));
            var chat = HostileGateIntel(pilot.CharacterId, now);
            CheckCampBrakeClear(fix, route, now, alerts, signals.Any(signal => signal.Rank >= 2 && signal.Matches(path[0], path[1]))
                || HasHostileGateIntel(chat, path[0], path[1]));
            for (var crossing = 1; crossing <= route.JumpsLeft; crossing++)
            {
                var from = path[crossing - 1];
                var to = path[crossing];
                var signal = bySide[(from, to)].Concat(bySide[(to, from)])
                    .MaxBy(candidate => (!candidate.CynoOnly, candidate.At));
                if (signal is null) continue;

                var incident = incidents[signal];
                var place = $"{SystemName(fix, signal.System)} / {SystemName(fix, signal.Other)} gate";
                if (signal.Attribution is not null) place += " · EVE-CYNO";
#if DEBUG
                if (ReferenceEquals(signal, _debugCamp?.Evidence)) place += " · Simulated";
#endif
                var ahead = crossing == 1 ? "1 jump ahead" : $"{crossing} jumps ahead";
                var warning = new RouteNotice(pilot.CharacterId, pilot.Name, "Likely camp", place,
                    ahead, Expires: signal.Until,
                    Crossing: crossing, CampSystem: SystemName(fix, to),
                    CampSide: signal.System == from ? "departure" : "arrival",
                    Attribution: signal.Attribution, EvidenceAt: signal.At);
                _warningRoute = route;

                var atFork = pending == (route.TripId, signal.System, signal.Other, route.Here);
                if (atFork) _pendingFork = pending;
                var reason = Blocker(fix, route, crossing, now, atFork);
                if (reason is null)
                {
                    if (incident.Attempted)
                        reason = AlreadyRerouted;
                    else if (incident.Failures >= MaxWriteFailures || now < incident.RetryAt)
                        reason = WaypointAccess;
                    else if (PlanDiversion(route, sde, path, [.. signals], chat, crossing, lockedExit,
                        atFork || FreeToReroute(fix, now) || crossing == 1 || beforeLowSec, maxExtraJumps, ref _evaluation)
                        is var plan && DetourBlocker(fix, plan, ref warning) is { } blocked)
                        reason = blocked;
                    else
                    {
                        var detour = plan.Detour!;
                        var alternative = CoveredDiversion(plan, path, signal, detour, now);
                        var covered = alternative is not null;
                        detour = alternative ?? detour;
                        var canUseFallback = false;
                        if ((!covered || detour.ExtraJumps > maxExtraJumps)
                            && (allowHourlyLookup || HasHourlyActivity(hourly, signal.System, now))
                            && CorroboratedDiversion(plan, path, signal, chat, now) is { } corroborated
                            && corroborated.ExtraJumps <= maxExtraJumps)
                        {
                            detour = corroborated;
                            canUseFallback = true;
                            covered = false;
                        }

                        if (detour.ExtraJumps > maxExtraJumps)
                        {
                            reason = DetourLimit;
                            warning = warning with { ExtraJumps = detour.ExtraJumps };
                        }
                        else
                        {
                            var fork = path.Zip(detour.Path).TakeWhile(pair => pair.First == pair.Second).Count() - 1;
                            var waitingForFork = fork > 1 && !FreeToReroute(fix, now);
                            // Keep tracking the fork while the history query is in flight.
                            if (waitingForFork)
                                _pendingFork = (route.TripId, signal.System, signal.Other, path[fork]);
                            if ((covered || canUseFallback) && !waitingForFork)
                                return (new(_managedRouteId!.Value, fix, route, signal, warning, incident,
                                    detour, fork, atFork, NeedsHourlyKills: canUseFallback && allowHourlyLookup, historyRevision), null);
                            reason = covered ? AwaitingFork : DetourCoverage;
                        }
                    }
                }

                // A hold at the next crossing takes precedence over any later diversion.
                if (crossing == 1)
                {
                    // A failed diversion and the brake use the same waypoint writer and grant.
                    if (reason != WaypointAccess && CanBrake(fix, route, now) && !BrakeAttempted(fix, route))
                    {
                        _routeWarning = warning with { Reason = reason };
                        return (null, new(_managedRouteId!.Value, fix, route, incident, warning, reason));
                    }
                    LogCampBrakeSkipped(route, fix, BrakeAttempted(fix, route) ? "already attempted" : reason);
                }
                if (reason == AwaitingFork)
                    _routeWarning ??= warning with { Title = "Detour planned", Reason = reason };
                else
                    MarkNotRerouted(warning, incident, reason, alerts);
                if (crossing == 1 || !incident.Attempted) break;
            }
            if (_owner._settings.Current.AutoReroute)
                AssessDetourAdvisory(fix, route, sde, path, signals, chat, now, maxExtraJumps, beforeLowSec);
            return default;
        }

        private List<Signal> RouteSignals(RouteWatch.State route, IEnumerable<RouteWatch.Leg> legs, SdeLite sde, DateTime now)
        {
            var signals = _owner._killfeed.RouteCamps(legs, sde, now)
                .Where(camp => sde.GateDestinations.ContainsKey(camp.Evidence.GateId))
                .Select(camp => new Signal(camp.Evidence.SystemId, sde.GateDestinations[camp.Evidence.GateId], camp.Rank,
                    camp.Evidence.LastKill, camp.Evidence.Received, camp.Until, camp.Evidence.Cyno, camp.Evidence.CynoOnly)).ToList();
#if DEBUG
            if (ActiveDebugCamp(route, now) is { } simulated) signals.Add(simulated);
#endif
            return signals;
        }

        private bool HasActionableCamp(PilotFix fix, RouteWatch.State route, int crossing, DateTime now)
        {
            if (fix.Sde is not { } sde || crossing <= 0 || crossing > route.JumpsLeft) return false;
            var index = route.Index + crossing - 1;
            return RouteSignals(route, RouteWatch.TravelLegs(route.Systems, index, 1), sde, now)
                .Any(signal => signal.Actionable && signal.Matches(route.Systems[index], route.Systems[index + 1]));
        }

        // A possible camp can have a detour estimate without triggering a waypoint write.
        private void AssessDetourAdvisory(PilotFix fix, RouteWatch.State route, SdeLite sde,
            List<long> path, List<Signal> signals,
            List<ChatIntelFeature.GateIntel> chat, DateTime now, int limit, bool beforeLowSec)
        {
            var displayed = signals.Where(signal => signal.Rank >= 2).ToLookup(signal => (signal.System, signal.Other));
            for (var crossing = 1; crossing < path.Count; crossing++)
            {
                var from = path[crossing - 1];
                var to = path[crossing];
                if (displayed[(from, to)].Concat(displayed[(to, from)])
                    .MaxBy(signal => (signal.Rank, signal.At)) is not { } camp) continue;
                if (camp.Actionable) return;

                var free = FreeToReroute(fix, now);
                var pilot = fix.Who!;
                var notice = new RouteNotice(pilot.CharacterId, pilot.Name, NotRerouted, Crossing: crossing,
                    CampSystem: SystemName(fix, to), EvidenceAt: camp.At);
                var reason = Blocker(fix, route, crossing, now);
                if (reason is null)
                {
                    var plan = PlanDiversion(route, sde, path, [.. signals], chat, crossing, fix.ZarzakhLock?.ExitSystem,
                        free || crossing == 1 || beforeLowSec, limit, ref _advisoryEvaluation);
                    reason = DetourBlocker(fix, plan, ref notice);
                }
                _detourAdvisory = (route, free, notice with { Reason = reason ?? UnconfirmedCamp });
                return;
            }
        }

        private RouteNotice? DetourAdvisory(RouteWatch.State? route, PilotFix fix)
            => _owner._settings.Current.AutoReroute && _detourAdvisory is { } advisory && advisory.Route == route
                && advisory.FreeToReroute == FreeToReroute(fix, Now) ? advisory.Notice : null;

        private string? DetourBlocker(PilotFix fix, Evaluation plan, ref RouteNotice warning)
        {
            var detour = plan.Detour;
            if (detour is not null && SameQueue(fix, detour.Waypoints.Select(point => point.Id))) return NoSaferRoute;
            var extraJumps = detour?.ExtraJumps ?? plan.ExtraJumpsWithNextGateChange;
            if (extraJumps > plan.MaxExtraJumps)
            {
                warning = warning with { ExtraJumps = extraJumps };
                return DetourLimit;
            }
            if (detour is null) return extraJumps is null ? NoSaferRoute : CommittedGate;
            if (detour.WithinSecurityLimit) return null;
            var detail = WithSecurity($"Detour {RouteService.DetourLength(detour.ExtraJumps, includeUnit: false)}", detour.Security);
            warning = warning with { Detail = $"{warning.Detail} · {detail}" };
            return AddsLowSec;
        }

        private static string CampName(RouteNotice warning, PilotFix fix)
            => warning.CampSide == "departure" ? SystemName(fix, fix.SystemId) : warning.CampSystem!;

        private static string HoldText(RouteNotice warning, PilotFix fix)
            => $"Camp ahead in {CampName(warning, fix)}. Hold before jumping.";

        private void MarkNotRerouted(RouteNotice warning, Incident incident, string reason, RerouteAlerts alerts)
        {
            var hold = warning.Crossing == 1;
            var brake = hold && _campBrake is { Succeeded: true, Cleared: false } stopped
                && stopped.OnApproach(Fix, Watch.Current) ? stopped : null;
            var decision = warning with
            {
                Title = brake?.HoldText ?? (hold ? "Hold before jumping" : NotRerouted), Reason = reason, Braked = brake is not null
            };
            if (_routeWarning is null || _routeWarning.Crossing == warning.Crossing)
                _routeWarning = decision;
            if (brake is not null) return;
            var announcement = hold ? HoldBeforeJump : reason;
            if (incident.AnnouncedReason == announcement) return;
            incident.AnnouncedReason = announcement;
            if (hold && Watch.Current is { JumpsLeft: > 0 } route && warning.Expires is { } expiry)
            {
                var text = HoldText(warning, Fix);
                var now = Now;
                var until = now.AddSeconds(30);
                var delivery = new AlertDelivery($"hold:{route.TripId}:{route.Here}:{warning.CampSystem}", 1, CampAhead,
                    warning.PilotId, warning.Pilot, warning.Place, now, until < expiry ? until : expiry, expiry,
                    AwayAlerts.Gate, FromSystem: route.Here, NextSystem: route.Systems[route.Index + 1], Source: text);
                alerts.Add(() => _owner._alerts.Raise(2, "route", $"{text} {reason}.", speech: text,
                    facts: new(HoldBeforeJump, Payload: warning.Attribution, CharacterId: warning.PilotId), delivery: delivery));
                return;
            }
            alerts.Add(() => Announce(decision, RerouteWarning));
        }

#if DEBUG
        private Signal? ActiveDebugCamp(RouteWatch.State route, DateTime now)
            => _debugCamp is { } injected && injected.TripId == route.TripId && now < injected.Evidence.Until ? injected.Evidence : null;

        private void ReadDebugCamp(long pilotId, RouteWatch.State route, DateTime now)
        {
            var file = _owner._debugCampFile;
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return;
            try
            {
                var words = File.ReadAllText(file).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length != 2 || !long.TryParse(words[0], out var pilot) || pilot != pilotId
                    || !int.TryParse(words[1], out var crossing) || crossing is < 1 or > 3 || crossing > route.JumpsLeft)
                    return;

                File.Delete(file);
                var arrival = route.Index + crossing;
                _debugCamp = (route.TripId, new Signal(route.Systems[arrival], route.Systems[arrival - 1], 3, now, now, now.AddMinutes(5)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _owner._logger?.LogDebug(ex, "Simulated camp file unavailable");
            }
        }
#endif

        private bool HasCoverage(Signal signal, RouteWatch.State route, RouteService.Diversion detour, DateTime now)
            => signal.Observed is { } observed
                && _owner.HasFeedCoverage(RerouteSystems(route, detour), signal.System, signal.At, observed, now);

        private RouteService.Diversion? CoveredDiversion(Evaluation plan, List<long> path, Signal signal,
            RouteService.Diversion detour, DateTime now)
            => HasCoverage(signal, plan.Route, detour, now) ? detour
                : signal.Observed is { } observed ? FindCoveredDiversion(plan, path,
                    systems => _owner.HasFeedCoverage(systems, signal.System, signal.At, observed, now)) : null;

        private List<ChatIntelFeature.GateIntel> HostileGateIntel(long pilotId, DateTime now)
            => _owner._chat?.Gates(pilotId, now).Where(report => report.Hostile).ToList() ?? [];

        private static bool HasHostileGateIntel(List<ChatIntelFeature.GateIntel> chat, long from, long to)
            => chat.Any(report => (report.System, report.Other) == (from, to) || (report.System, report.Other) == (to, from));

        private static IEnumerable<long> RerouteSystems(RouteWatch.State route, RouteService.Diversion detour)
            => route.Systems.Skip(route.Index).Concat(detour.Path).Distinct();

        // The hourly snapshot corroborates system activity. The camp and chat identify the gate.
        // Preserve continuous killmail history on both paths up to the short gap.
        private bool CanCorroborate(Signal signal, RouteWatch.State route, RouteService.Diversion detour,
            List<ChatIntelFeature.GateIntel> chat, DateTime now)
            => Corroborates(signal, chat, now) && HasCorroboratedCoverage(RerouteSystems(route, detour), now);

        private static bool Corroborates(Signal signal, List<ChatIntelFeature.GateIntel> chat, DateTime now)
            => signal.Observed is { } observed && signal.At <= observed && observed <= now
                && chat.Any(report => report.System == signal.System && report.Other == signal.Other && now - report.At < ChatCorroborationFreshness);

        private bool HasCorroboratedCoverage(IEnumerable<long> systems, DateTime now)
            => _owner._killfeed.CoversRoute(systems, now.AddMinutes(-45), now - CorroboratedGap, requireLiveSource: false);

        private RouteService.Diversion? CorroboratedDiversion(Evaluation plan, List<long> path, Signal signal,
            List<ChatIntelFeature.GateIntel> chat, DateTime now)
        {
            if (!Corroborates(signal, chat, now)) return null;
            return HasCorroboratedCoverage(RerouteSystems(plan.Route, plan.Detour!), now) ? plan.Detour
                : FindCoveredDiversion(plan, path, systems => HasCorroboratedCoverage(systems, now));
        }

        private static bool HasHourlyActivity(EsiPage<List<SystemKills>>? hourly, long system, DateTime now)
            => hourly is { FreshUntil: { } until, ModifiedAt: { } asOf, Data: { } kills }
                && now < until && now.AddHours(-1) < asOf && asOf <= now
                && kills.Any(row => row.SystemId == system && (row.ShipKills > 0 || row.PodKills > 0));

        internal IEnumerable<long> BackfillRouteSystems()
        {
            lock (_routeGate)
            {
                if (Watch.Current is not { } route || State(Fix, route) != "watching") return [];
                return _evaluation is { Detour: { } detour } plan && plan.Route == route
                    && detour.ExtraJumps <= _owner._settings.Current.MaxDetourExtraJumps
                    ? [.. route.Systems.Skip(route.Index), .. plan.CandidateSystems]
                    : route.Systems.Skip(route.Index).ToArray();
            }
        }

        internal long[] DetourCoverageSystems()
        {
            lock (_routeGate)
            {
                if (_routeWarning is not { Reason: DetourCoverage or DetourLimit } warning || warning.Expires <= Now
                    || _warningRoute != Watch.Current || State(Fix, Watch.Current) != "watching"
                    || _evaluation is not { Detour: { WithinSecurityLimit: true } detour } plan || plan.Route != Watch.Current
                    || plan.Crossing != warning.Crossing || detour.ExtraJumps > _owner._settings.Current.MaxDetourExtraJumps
                    || _autoStopped || !_owner._settings.Current.AutoReroute) return [];
                return detour.Path.ToArray();
            }
        }

        internal IEnumerable<RouteWatch.Leg> WatchedLegs()
        {
            lock (_routeGate)
                return Watch.Current is { } route && State(Fix, route) == "watching"
                    ? RouteWatch.TravelLegs(route.Systems, route.Index, route.JumpsLeft).ToArray() : [];
        }

        private Evaluation PlanDiversion(RouteWatch.State route, SdeLite sde, List<long> path,
            List<Signal> signals, List<ChatIntelFeature.GateIntel> chat, int crossing, long? lockedExit, bool allowNextGate,
            int maxExtraJumps, ref Evaluation? cached)
        {
            signals.AddRange(chat.Select(report => new Signal(report.System, report.Other, 3, report.At, report.Observed, DateTime.MaxValue)));
            if (cached is { } previous && previous.Route == route && previous.Map == sde
                && previous.Crossing == crossing && previous.LockedExit == lockedExit && previous.AllowNextGate == allowNextGate
                && previous.MaxExtraJumps == maxExtraJumps && previous.Evidence.SequenceEqual(signals)) return previous;
            var gates = signals.GroupBy(s => (s.System, s.Other)).ToDictionary(g => g.Key, g => g.Max(s => s.Rank));
            var candidateSystems = new HashSet<long>();
            var detour = RouteService.Divert(sde, path, _waypoints!, gates, crossing, lockedExit, candidateSystems,
                allowNextGate: allowNextGate, maxExtraJumps: maxExtraJumps);
            var uncommitted = detour is null && !allowNextGate && crossing > 1
                ? RouteService.Divert(sde, path, _waypoints!, gates, crossing, lockedExit,
                    allowNextGate: true, maxExtraJumps: maxExtraJumps)
                : null;
            return cached = new(route, sde, signals, crossing, lockedExit, allowNextGate, maxExtraJumps, detour, candidateSystems, gates,
                uncommitted is { WithinSecurityLimit: true } ? uncommitted.ExtraJumps : null);
        }

        private RouteService.Diversion? FindCoveredDiversion(Evaluation plan, List<long> path, Func<IEnumerable<long>, bool> covers)
        {
            if (!covers(path)) return null;
            var coverage = path.Distinct().ToDictionary(system => system, _ => true);
            return RouteService.Divert(plan.Map, path, _waypoints!, plan.Gates, plan.Crossing, plan.LockedExit,
                allowNextGate: plan.AllowNextGate, maxExtraJumps: plan.MaxExtraJumps, canEnter: system =>
                {
                    if (!coverage.TryGetValue(system, out var covered)) coverage[system] = covered = covers([system]);
                    return covered;
                });
        }

        private async Task ApplyDiversionAsync(DiversionWrite write, EsiPage<List<SystemKills>>? hourly, RerouteAlerts alerts, CancellationToken stop)
        {
            var pilotId = write.Warning.PilotId;
            var grant = write.Position.Who!.GrantId;
            using var timeout = new CancellationTokenSource(WriteBudget, _owner._time);
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(stop, timeout.Token);
            DateTime started;
            lock (_routeGate) started = BeginWaypointWrite();
            var failure = await ReplaceWaypointsAsync(pilotId, write.Detour.Waypoints, grant, Validate, batch.Token, ValidateFirst);
            var sameGrant = failure is null && HasGrant(pilotId, grant);
            lock (_routeGate)
            {
                if (failure is null && (!sameGrant || !CanFinish(Fix)))
                    failure = new(new WaypointContextChangedException(), MayHaveChanged: true);
                if (failure is null)
                {
                    SetPinnedWatch(write.Detour.Path, write.Detour.Waypoints, write.Route.SetBy,
                        write.Route.AttributionSource, write.Route.TripId);
                    _detourEnd = (write.Detour.Path, DetourEndIndex(write.Route, write.Detour));
                    WroteWaypoints(started, $"{DetourSet} around {write.Warning.CampSystem}.");
                    _pendingFork = null;
                    write.Incident.Attempted = true;
                    _avoidedCamp = write.Warning with { Title = "Camp avoided", Detail = null };
                    _routeWarning = null;
                    _warningRoute = null;
                    Publish(write.Warning with
                    {
                        Title = "Rerouted",
                        Place = $"Avoided {write.Warning.Place}",
                        Detail = WithSecurity(RouteService.DetourLength(write.Detour.ExtraJumps),
                            write.Detour.Security - write.Detour.PreviousSecurity, signed: true),
                        Expires = null,
                        ExtraJumps = write.Detour.ExtraJumps,
                        StopRouteId = write.RouteId
                    }, "Rerouted");
                    SaveRoute(pilotId);
                    return;
                }
            }

            if (failure.MayHaveChanged) alerts.BeforeIo();
            var restored = failure.MayHaveChanged && await RestoreWaypointsAsync(pilotId, write.RouteId, grant, wasStopped: false);
            if (failure.MayHaveChanged && !restored)
                InvalidateUnconfirmedRoute(pilotId, write.RouteId, write.Route.TripId);
            lock (_routeGate)
            {
                if (!failure.MayHaveChanged && failure.Error is WaypointContextChangedException)
                    return;
                write.Incident.Failures++;
                write.Incident.RetryAt = Now + RetryDelay;
                Publish(write.Warning with
                {
                    Title = "Reroute failed",
                    Detail = restored ? "Waypoints restored" : failure.MayHaveChanged ? "Waypoints unconfirmed" : null,
                    Expires = null,
                    Reason = WaypointAccess
                }, restored ? "Previous waypoints restored" : failure.MayHaveChanged ? "Outcome unconfirmed" : "Failed");
            }

            bool CanFinish(PilotFix fix)
            {
                var now = Now;
                if (!IsCurrent(write, fix)
                    || write.Detour.ExtraJumps > _owner._settings.Current.MaxDetourExtraJumps
                    || Blocker(fix, write.Route, write.Warning.Crossing!.Value, now, write.AtPendingFork) is not null) return false;
                if (HasCoverage(write.Signal, write.Route, write.Detour, now)
                    || HasHourlyActivity(hourly, write.Signal.System, now)
                    && CanCorroborate(write.Signal, write.Route, write.Detour, HostileGateIntel(pilotId, now), now)) return true;
                MarkNotRerouted(write.Warning, write.Incident, DetourCoverage, alerts);
                return false;
            }

            void Validate()
            {
                lock (_routeGate)
                    if (!CanFinish(Fix)) throw new WaypointContextChangedException();
            }

            void ValidateFirst()
            {
                lock (_routeGate)
                {
                    // Search results may have added camp evidence after this path was evaluated.
                    if (write.HistoryRevision != _owner._killfeed.RouteHistoryRevision)
                        throw new WaypointContextChangedException();
                    // Auth or rate limiting may have delayed the first POST past re-engagement.
                    if (write.ForkDistance > 1 && !FreeToReroute(Fix, Now)) throw new WaypointContextChangedException();
                    if (!HasActionableCamp(Fix, write.Route, write.Warning.Crossing!.Value, Now)) throw new WaypointContextChangedException();
                    Validate();
                }
            }

            void Publish(RouteNotice notice, string outcome)
            {
                var destination = write.Detour.Waypoints[^1];
                _owner._receipts?.Record("Board Computer", pilotId, "destination", destination.Id.ToString(), destination.Name,
                    outcome, WriteSource.Computer);
                if (Fix.Who?.GrantId == grant && (_managedRouteId == write.RouteId || Watch.Current is null)
                    && !_autoStopped)
                {
                    _routeChange = notice;
                    _changeUntil = Now.AddSeconds(30);
                }
                alerts.Add(() => Announce(notice, RerouteResult));
            }
        }

        private static int DetourEndIndex(RouteWatch.State original, RouteService.Diversion detour)
        {
            // The detour rejoins at the start of the shared tail. A shared destination alone has no onward leg.
            var last = detour.Path.Count - 1;
            var rejoin = last;
            var before = original.Systems.Count - 1;
            while (rejoin > 0 && before > original.Index && detour.Path[rejoin - 1] == original.Systems[before - 1])
            {
                rejoin--;
                before--;
            }
            if (rejoin < last) return rejoin;

            var lastPin = detour.Waypoints.FindLastIndex(point => point.Via);
            return lastPin >= 0 && RouteWatch.WaypointIndices(detour.Path,
                detour.Waypoints.Select(point => point.SystemId!.Value).ToArray()) is { } stops ? stops[lastPin] : last;
        }

        private void FinishDetour(RouteWatch.State? route)
        {
            if (_detourEnd is not { } end) return;
            if (route is { } current)
            {
                var ahead = ReferenceEquals(current.Systems, end.Path) ? current.Index < end.Index
                    : current.Systems.Skip(current.Index + 1).Contains(end.Path[end.Index]);
                if (ahead) return;
            }
            _detourEnd = null;
            _avoidedCamp = null;
            if (_routeChange is { Title: "Rerouted" }) _routeChange = null;
        }

        private static string WithSecurity(string detail, Galaxy.SecurityCounts counts, bool signed = false)
        {
            if (counts.Low != 0) detail += $" · {Count(counts.Low)} low-sec";
            if (counts.Null != 0) detail += $" · {Count(counts.Null)} null-sec";
            return detail;

            string Count(int count) => signed ? $"{count:+0;-0}" : count.ToString();
        }

        private void SetPinnedWatch(List<long> path, List<RouteService.Destination> waypoints, string? actor,
            WriteSource source, Guid? tripId)
        {
            _destination = waypoints[^1].Name;
            _unwatchedDestination = null;
            _watchOnly = false;
            _ended = _endedReason = null;
            _announceWatchEnd = false;
            _arrival = null;
            _failure = null;
            LeadTime?.Reset();

            var now = Now;
            Watch.Restore(new(waypoints.Select(w => w.SystemId!.Value).ToList(), path,
                Index: 0, Secure: false, Source: "set", Following: true, SetAt: now, LastMove: now, Pinned: true)
            {
                TripId = tripId ?? Guid.NewGuid(), SetBy = actor, AttributionSource = source,
                WaypointLocations = waypoints.Select(w => w.Id).ToList()
            });
            _waypoints = waypoints;
            _evaluation = null;
        }

        private void InvalidateUnconfirmedRoute(long pilotId, Guid? routeId, Guid? tripId)
        {
            lock (_routeGate)
            {
                if (_managedRouteId != routeId || Watch.Current?.TripId != tripId) return;
                // A pending Stop remains retryable even when the batch left the EVE queue unknown.
                if (_autoStopped && !_stopSaved)
                {
                    _managedGrant = null;
                    _failure = "Waypoints unconfirmed";
                }
                else
                {
                    Watch.Clear();
                    ForgetWaypoints();
                    _failure = "Waypoints unconfirmed";
                }
                SaveRoute(pilotId);
            }
        }

        private async Task<bool> RestoreWaypointsAsync(long pilotId, Guid routeId, Guid grant, bool wasStopped)
        {
            PilotFix position;
            RouteWatch.State route;
            List<RouteService.Destination> queue;
            lock (_routeGate)
            {
                position = Fix;
                FollowMoves(Now, position);
                if (_managedRouteId != routeId || _managedGrant != grant || _autoStopped != wasStopped
                    || !OwnsWaypoints(position) || !CanSetRoute(position, Now) || position.Sde is not { } map || !MapMatchesArchive(map)
                    || Watch.Current is not { Following: true } current || current.Here != position.SystemId
                    || !QueueMatches(current, _waypoints) || Watch.WaypointVisitPending()
                    || !RouteService.WaypointsForcePath(map, current.Systems.Skip(current.Index).ToList(), current.Destinations,
                        position.ZarzakhLock?.ExitSystem)) return false;
                route = current;
                queue = _waypoints!;
            }

            using var timeout = new CancellationTokenSource(RecoveryBudget, _owner._time);
            if (await ReplaceWaypointsAsync(pilotId, queue, grant, Validate, timeout.Token) is not null || !HasGrant(pilotId, grant))
                return false;
            lock (_routeGate)
            {
                if (!StillCurrent()) return false;
                if (_writingSince is { } started) WroteWaypoints(started, "Waypoints restored.");
                return true;
            }

            bool StillCurrent()
            {
                var fix = Fix;
                return SamePosition(position, fix) && CanSetRoute(fix, Now) && OwnsWaypoints(fix) && MapMatchesArchive(fix.Sde)
                    && Watch.Current == route && _managedRouteId == routeId && _autoStopped == wasStopped;
            }

            void Validate()
            {
                lock (_routeGate)
                    if (!StillCurrent()) throw new WaypointContextChangedException();
            }
        }

        private async Task<WaypointFailure?> ReplaceWaypointsAsync(long pilotId, List<RouteService.Destination> queue, Guid grant,
            Action validate, CancellationToken ct, Action? validateFirst = null)
        {
            for (var i = 0; i < queue.Count; i++)
            {
                try
                {
                    var check = i == 0 ? validateFirst ?? validate : validate;
                    check();
                    if (ct.IsCancellationRequested) return new(new OperationCanceledException(ct), i > 0, i);
                    await _owner._characters!.SetWaypointAsync(pilotId, queue[i].Id, i != 0, first: false, ct, grant, check);
                }
                catch (Exception ex) when (WriteFailed(ex) || ex is WaypointContextChangedException)
                {
                    _owner._logger?.LogWarning(ex, "Waypoint write {Index} of {Count} failed for {Pilot}", i + 1, queue.Count, pilotId);
                    return new(ex, i > 0 || WriteUnconfirmed(ex), i);
                }
            }
            return null;
        }

        private void Announce(RouteNotice notice, string rule)
        {
            var text = string.Join(" · ", new[] { NoticeTitle(notice), notice.Pilot, notice.Place, notice.Reason, notice.Detail }.OfType<string>());
            _owner._alerts.Raise(2, "route", text, facts: new AlertFacts(rule, Subject: notice.Place,
                Payload: notice, CharacterId: notice.PilotId));
        }

    }
}
