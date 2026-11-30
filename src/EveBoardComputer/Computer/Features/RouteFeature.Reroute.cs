using System.Runtime.ExceptionServices;
using EveBoardComputer.Esi;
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
    private static readonly TimeSpan IncidentQuiet = TimeSpan.FromMinutes(20);

    private readonly CharacterDataService? _characters;
    private readonly ILogger<RouteFeature>? _logger;
    private readonly SemaphoreSlim _waypointWrites = new(1);
    private readonly string? _demoCampFile = Environment.GetEnvironmentVariable("EVEBC_ROUTE_CAMP_FILE");
    private readonly Dictionary<(long Pilot, long A, long B, bool Demo), Incident> _campIncidents = [];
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

    private sealed class Incident
    {
        internal DateTime Until;
        internal bool Announced;
        internal bool DetourAnnounced;
        internal bool CoverageAnnounced;
        internal bool Attempted;
    }

    private sealed record DemoCamp(long Pilot, long System, long Other, DateTime At);
    private sealed record Signal(long System, long Other, int Rank, DateTime At, DateTime? Observed, bool Demo = false);
    private sealed record Evaluation(RouteWatch.State Route, SdeLite Map, List<Signal> Evidence,
        int Crossing, long? LockedExit, RouteService.Diversion? Detour, HashSet<long> CandidateSystems);
    private sealed record DiversionWrite(Guid RouteId, RouteWatch.State Route, SdeLite Map, Signal Signal, RouteNotice Warning, Incident Incident,
        List<RouteService.Destination> Previous, RouteService.Diversion Detour);
    internal sealed record RouteNotice(long PilotId, string Pilot, string Title, string? Place = null,
        string? Detail = null, Guid? StopRouteId = null, DateTime? Expires = null, int? ExtraJumps = null, bool NotRerouted = false);
    internal sealed record RerouteState(RouteNotice? Warning, RouteNotice? Change, RouteNotice? AvoidedCamp = null);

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

    internal async Task<object> ApplyAsync(RouteRequest request, long? characterId, CancellationToken ct)
    {
        if (request.StopRerouteId is { } routeId)
        {
            if (characterId is not > 0 || routeId == Guid.Empty) throw new ArgumentException("Pilot and route ID required.");
            ct.ThrowIfCancellationRequested();
            StopReroute(characterId.Value, routeId, request.Actor, request.AttributionSource);
            return new { route_id = routeId, stopped = true };
        }

        await _waypointWrites.WaitAsync(ct);
        try
        {
            if (request.WaypointId is { } waypoint)
            {
                if (characterId is not > 0 || waypoint <= 0) throw new ArgumentException("Pilot and waypoint required.");
                return await SetWaypointAsync(request, characterId.Value, waypoint, ct);
            }
            return _pilot.ForCharacter(characterId, _ => Apply(request));
        }
        finally { _waypointWrites.Release(); }
    }

    private sealed record PinnedPlan(List<long> Path, List<RouteService.Destination> Waypoints,
        List<RouteService.Destination>? Previous);
    private sealed record WaypointFailure(Exception Error, bool MayHaveChanged);

    private async Task<object> SetWaypointAsync(RouteRequest request, long characterId, long waypoint, CancellationToken ct)
    {
        if (_characters is null) throw new InvalidOperationException("Waypoints unavailable.");
        var destination = request.DestinationName ?? waypoint.ToString();
        void Record(string outcome) => _receipts?.Record(request.Actor, characterId, "destination", waypoint.ToString(), destination, outcome, request.AttributionSource);

        var (position, pinned) = _pilot.ForCharacter(request.RequireFollowed ? characterId : null, fix =>
        {
            lock (_routeGate)
            {
                if (fix.Who?.CharacterId != characterId) return (fix, null);
                FollowMoves(Now, fix);
                return (fix, PlanPinnedRoute(request, waypoint, fix));
            }
        });

        if (pinned is null)
        {
            // ESI can set a waypoint for a pilot with an unknown route or position.
            // Keep this action available without arming a watch on an unpinned path.
            try { await _characters.SetWaypointAsync(characterId, waypoint, request.AddWaypoint, request.First, ct); }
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
                position.Who?.CharacterId == characterId ? "Route unavailable" : "Followed pilot changed");
        }

        ct.ThrowIfCancellationRequested();
        var current = _pilot.Now;
        if (current.Who?.CharacterId != characterId || current.SystemId != position.SystemId
            || current.ZarzakhLock?.ExitSystem != position.ZarzakhLock?.ExitSystem || current.Sde != position.Sde)
            throw new InvalidOperationException("Pilot position changed.");

        if (await ReplaceWaypointsAsync(characterId, pinned.Waypoints) is { } failure)
        {
            var restored = failure.MayHaveChanged && await RestoreWaypointsAsync(characterId, pinned.Previous);
            if (failure.MayHaveChanged && !restored) ForgetWrittenRoute(characterId);
            Record(restored ? "Previous waypoints restored" : failure.MayHaveChanged ? "Outcome unconfirmed" : "Failed");
            ExceptionDispatchInfo.Throw(failure.Error);
        }

        Record(request.AddWaypoint ? "Added" : "Set");
        return _pilot.ForCharacter<object>(null, fix =>
        {
            if (fix.Who?.CharacterId != characterId)
            {
                DeleteSavedRoute(characterId);
                RecordWatch(request.Actor, request.AttributionSource, characterId, waypoint, destination, "Watch unavailable");
                return new RouteService.WatchFailure(false, "unavailable", "Followed pilot changed");
            }
            lock (_routeGate)
            {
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
        });
    }

    private PinnedPlan? PlanPinnedRoute(RouteRequest request, long waypoint, PilotFix fix)
    {
        if (fix.Sde is not { } sde || fix.SystemId == 0 || request.DestinationSystemId == 0)
        {
            if (request.RequireFollowed) throw new InvalidOperationException("Route unavailable.");
            return null;
        }

        var watch = Watch.Current;
        var previous = watch is { Pinned: true } && !Watch.WaypointVisitPending() ? _waypoints : null;
        if (request.AddWaypoint && previous is null) return null;
        var point = new RouteService.Destination(waypoint, request.DestinationSystemId,
            request.DestinationName ?? SystemName(fix, request.DestinationSystemId));
        List<RouteService.Destination> destinations = request.AddWaypoint ? [.. previous!] : [];
        destinations.Insert(request.AddWaypoint && request.First ? 0 : destinations.Count, point);

        var preferSafer = RouteService.Preference(_settings.Current, fix.Who?.CharacterId) == Galaxy.RoutePreference.Safer;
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
        _pilot.ForCharacter(null, fix =>
        {
            lock (_routeGate)
            {
                if (fix.Who?.CharacterId == characterId)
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
                else DeleteSavedRoute(characterId);
            }
            return true;
        });
    }

    private static bool QueueMatches(RouteWatch.State route, List<RouteService.Destination>? queue)
        => queue is { Count: > 0 } && route.Destinations.SequenceEqual(queue.Select(w => w.SystemId ?? 0));

    private void RecordWatch(string actor, WriteSource source, long? pilotId, long? destination, string? name, string outcome)
        => _receipts?.Record(actor, pilotId, "route_watch", destination?.ToString() ?? "route_watch", name ?? "Route Watch", outcome, source);

    internal RerouteState StopReroute(long pilotId, Guid routeId, string actor = "You", WriteSource source = WriteSource.Manual)
        => _pilot.ForCharacter(pilotId, fix =>
        {
            lock (_routeGate)
            {
                if (_managedRouteId != routeId || Watch.Current is null)
                    throw new InvalidOperationException("Route changed.");

                if (!_autoStopped)
                {
                    _autoStopped = true;
                    _routeChange = null;
                    SaveRoute(pilotId);
                    _receipts?.Record(actor, pilotId, "route_watch", routeId.ToString(), _destination ?? "Route Watch", "Auto reroute stopped", source);
                    Announce(new(pilotId, fix.Who!.Name, "Auto reroute stopped"), RerouteStopped);
                }
                return RerouteViewLocked(fix) ?? new RerouteState(null, null);
            }
        });

    internal RerouteState? RerouteView(PilotFix fix)
    {
        lock (_routeGate) return RerouteViewLocked(fix);
    }

    private RerouteState? RerouteViewLocked(PilotFix fix)
    {
        if (!_settings.Current.Enabled || fix.Who is not { } pilot) return null;
        var now = Now;
        var watching = _settings.Current.Killfeed;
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
            var write = _pilot.ForCharacter(null, fix =>
            {
                lock (_routeGate) return AssessRoute(fix);
            });
            if (write is null) return;

            var start = _pilot.ForCharacter(null, fix =>
            {
                lock (_routeGate)
                {
                    if (fix.Who?.CharacterId != write.Warning.PilotId || fix.SystemId != write.Route.Here
                        || _managedRouteId != write.RouteId || Watch.Current != write.Route || fix.Sde != write.Map || !AutoEnabled(fix))
                        return false;
                    if (!HasCoverage(write.Signal, write.Route, write.Detour, Now))
                    {
                        MarkNotRerouted(write.Warning, write.Incident);
                        return false;
                    }
                    ct.ThrowIfCancellationRequested();
                    write.Incident.Attempted = true;
                    return true;
                }
            });
            if (start) await ApplyDiversionAsync(write);
        }
        finally { _waypointWrites.Release(); }
    }

    private bool AutoEnabled(PilotFix fix) => _settings.Current is { Enabled: true, Killfeed: true, AutoReroute: true }
        && !_autoStopped && fix.Online && _characters is not null
        && fix.Who?.Scopes.Contains(CharacterDataService.WaypointScope) == true;

    private DiversionWrite? AssessRoute(PilotFix fix)
    {
        _routeWarning = null;
        _warningRoute = null;
        var now = Now;
        FollowMoves(now, fix);
        if (fix.Who is not { } pilot || Watch.Current is not { } route
            || State(fix, route) != "watching" || fix.Sde is not { } sde) return null;

        ReadDemoCamp(fix, route, now);
        var signals = _killfeed.Threats.Camps(now)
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
            var key = (pilot.CharacterId, Math.Min(signal.System, signal.Other), Math.Max(signal.System, signal.Other), signal.Demo);
            if (!_campIncidents.TryGetValue(key, out var incident)) _campIncidents[key] = incident = new();
            var until = signal.At + IncidentQuiet;
            if (until > incident.Until) incident.Until = until;
            incidents[signal] = incident;
        }

        var path = route.Systems.Skip(route.Index).ToList();
        foreach (var leg in RouteWatch.TravelLegs(path, 0, 3))
        {
            var signal = signals.FirstOrDefault(s => incidents.ContainsKey(s) && s.System == leg.System
                && (s.Other == leg.Prev || s.Other == leg.Next));
            if (signal is null) continue;
            var crossing = signal.Other == leg.Prev ? leg.Jumps : leg.Jumps + 1;
            if (crossing == 1) return null; // The next-gate warning is handled by CheckGates.

            var incident = incidents[signal];
            var place = $"{SystemName(fix, signal.System)} / {SystemName(fix, signal.Other)} gate";
            var ahead = leg.Jumps == 1 ? "1 jump ahead" : $"{leg.Jumps} jumps ahead";
            var warning = new RouteNotice(pilot.CharacterId, pilot.Name, "Likely camp", place,
                signal.Demo ? $"{ahead} · Demo" : ahead, Expires: signal.At + CampFreshness);
            _routeWarning = warning;
            _warningRoute = route;
            var blocked = false;
            if (!incident.Attempted && !route.WatchOnly && _managedRouteId is { } routeId && AutoEnabled(fix)
                && route.Pinned && QueueMatches(route, _waypoints) && !Watch.WaypointVisitPending()
                && PlanDiversion(route, sde, path, signals.Where(s => !s.Demo || s == signal).ToList(), crossing,
                    fix.ZarzakhLock?.ExitSystem) is { } detour)
            {
                if (detour.WithinSecurityLimit)
                {
                    if (HasCoverage(signal, route, detour, now))
                        return new(routeId, route, sde, signal, warning, incident, _waypoints!, detour);

                    MarkNotRerouted(warning, incident);
                    return null;
                }

                blocked = true;
                var detail = WithSecurity($"Detour {detour.ExtraJumps:+0;-0;+0}", detour.Security);
                _routeWarning = warning = warning with { Detail = $"{warning.Detail} · {detail}" };
            }

            if (!incident.Announced || blocked && !incident.DetourAnnounced)
            {
                incident.Announced = true;
                incident.DetourAnnounced |= blocked;
                Announce(warning, RerouteWarning);
            }
            return null;
        }
        return null;

    }

    internal const string NotRerouted = "Not rerouted";

    private void MarkNotRerouted(RouteNotice warning, Incident incident)
    {
        _routeWarning = warning with { Detail = $"{warning.Detail} · {NotRerouted}", NotRerouted = true };
        if (incident.CoverageAnnounced) return;
        incident.Announced = incident.CoverageAnnounced = true;
        Announce(_routeWarning, RerouteWarning);
    }

    private bool HasCoverage(Signal signal, RouteWatch.State route, RouteService.Diversion detour, DateTime now)
        => signal.Demo || signal.Observed is { } observed && observed >= signal.At
            && _killfeed.CoveredThrough(signal.System, signal.At) >= observed
            && _killfeed.Covers(route.Systems.Skip(route.Index).Concat(detour.Path).Distinct(),
                now.AddMinutes(-45), now - KillfeedFeature.Freshness);

    private IEnumerable<long> BackfillRouteSystems()
    {
        lock (_routeGate)
        {
            if (Watch.Current is not { } route || State(_pilot.Now, route) != "watching") return [];
            return _evaluation is { } plan && plan.Route == route
                ? [.. route.Systems.Skip(route.Index), .. plan.CandidateSystems]
                : route.Systems.Skip(route.Index).ToArray();
        }
    }

    private RouteService.Diversion? PlanDiversion(RouteWatch.State route, SdeLite sde, List<long> path,
        List<Signal> signals, int crossing, long? lockedExit)
    {
        var chat = _settings.Current.ChatIntel ? _chat?.Gates(_pilot.Now.Who?.CharacterId, Now) : null;
        if (chat is not null)
            signals.AddRange(chat.Where(report => report.Hostile).Select(report => new Signal(report.System, report.Other, 3, report.At, report.Observed)));
        if (_evaluation is { } previous && previous.Route == route && previous.Map == sde
            && previous.Crossing == crossing && previous.LockedExit == lockedExit
            && previous.Evidence.SequenceEqual(signals)) return previous.Detour;
        var gates = signals.GroupBy(s => (s.System, s.Other)).ToDictionary(g => g.Key, g => g.Max(s => s.Rank));
        var candidateSystems = new HashSet<long>();
        var detour = RouteService.Divert(sde, path, _waypoints!, gates, crossing, lockedExit, candidateSystems);
        _evaluation = new(route, sde, signals, crossing, lockedExit, detour, candidateSystems);
        return detour;
    }

    private async Task ApplyDiversionAsync(DiversionWrite write)
    {
        var pilotId = write.Warning.PilotId;
        var failure = await ReplaceWaypointsAsync(pilotId, write.Detour.Waypoints);
        var success = failure is null;
        var mayHaveChanged = failure?.MayHaveChanged == true;
        var restored = mayHaveChanged && await RestoreWaypointsAsync(pilotId, write.Previous);
        var destination = write.Detour.Waypoints[^1];
        _receipts?.Record("Board Computer", pilotId, "destination", destination.Id.ToString(), destination.Name,
            success ? "Rerouted" : restored ? "Previous waypoints restored" : mayHaveChanged ? "Outcome unconfirmed" : "Failed", WriteSource.Computer);

        _pilot.ForCharacter(null, fix =>
        {
            lock (_routeGate)
            {
                var notice = new RouteNotice(pilotId, write.Warning.Pilot,
                    success ? "Rerouted" : "Reroute failed",
                    success ? $"Avoided {write.Warning.Place}" : write.Warning.Place,
                    success ? WithSecurity(JumpCost(write.Detour.ExtraJumps),
                        write.Detour.Security - write.Detour.PreviousSecurity, signed: true)
                        : mayHaveChanged && !restored ? "Waypoints unconfirmed" : null,
                    ExtraJumps: success ? write.Detour.ExtraJumps : null);
                if (fix.Who?.CharacterId == pilotId && _managedRouteId == write.RouteId)
                {
                    if (success)
                    {
                        FollowMoves(Now, fix);
                        SetPinnedWatch(fix, write.Detour.Path, write.Detour.Waypoints, write.Route.SetBy,
                            write.Route.AttributionSource, write.Route.TripId);
                        if (_managedRouteId == write.RouteId)
                            _avoidedCamp = write.Warning with { Detail = write.Signal.Demo ? "Demo" : null };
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
                    else if (_routeChange?.StopRouteId == write.RouteId)
                        notice = notice with { StopRouteId = write.RouteId };
                    _routeChange = notice;
                    _changeUntil = Now.AddSeconds(30);
                    SaveRoute(pilotId);
                }
                else if (success || mayHaveChanged && !restored)
                    DeleteSavedRoute(pilotId);
                Announce(notice, RerouteResult);
                return true;
            }
        });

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
        _leadTime?.Reset();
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
        _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
    }

    private async Task<bool> RestoreWaypointsAsync(long pilotId, List<RouteService.Destination>? previous)
        => previous is { Count: > 0 } && await ReplaceWaypointsAsync(pilotId, previous) is null;

    private async Task<WaypointFailure?> ReplaceWaypointsAsync(long pilotId, List<RouteService.Destination> queue)
    {
        for (var i = 0; i < queue.Count; i++)
        {
            try { await _characters!.SetWaypointAsync(pilotId, queue[i].Id, i != 0, first: false, CancellationToken.None); }
            catch (Exception ex) when (WriteFailed(ex))
            {
                _logger?.LogWarning(ex, "Waypoint write {Index} of {Count} failed for {Pilot}", i + 1, queue.Count, pilotId);
                return new(ex, i > 0 || WriteUnconfirmed(ex));
            }
        }
        return null;
    }

    private static bool WriteUnconfirmed(Exception ex)
        => ex is HttpRequestException or OperationCanceledException or EsiApiException { StatusCode: 0 or >= 500 };

    internal static bool WriteFailed(Exception ex)
        => WriteUnconfirmed(ex) || ex is EsiApiException or Auth.SsoException or NotLoggedInException;

    private void Announce(RouteNotice notice, string rule)
    {
        var text = string.Join(" · ", new[] { notice.Title, notice.Pilot, notice.Place, notice.Detail }.OfType<string>());
        _alerts.Raise(2, "route", text, facts: new AlertFacts(rule, Subject: notice.Place,
            Payload: notice, CharacterId: notice.PilotId));
    }

    private void ReadDemoCamp(PilotFix fix, RouteWatch.State route, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(_demoCampFile) || !File.Exists(_demoCampFile)) return;
        try
        {
            var words = File.ReadAllText(_demoCampFile).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length != 2 || !long.TryParse(words[0], out var pilot) || pilot != fix.Who?.CharacterId
                || !int.TryParse(words[1], out var jumps) || jumps is < 2 or > 3 || route.JumpsLeft < jumps) return;
            File.Delete(_demoCampFile);
            _demoCamp = new(pilot, route.Systems[route.Index + jumps], route.Systems[route.Index + jumps - 1], now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Demo route camp file unavailable");
        }
    }
}
