using EveBoardComputer.Services;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class RouteFeature
{
    internal const string AutopilotStopped = "route.autopilot_stopped";
    internal const string HoldBeforeJump = "route.hold";
    internal const string CampBrakeStopped = "route.camp_brake";
    internal const string CampBrakeClear = "route.camp_brake_clear";

    internal bool ObserveAutopilot(long pilotId, bool engaged, bool waypointReached, DateTime at)
        => RouteFor(pilotId).ObserveAutopilot(engaged, waypointReached, at);

    internal void ResetAutopilot(long pilotId, bool forgetState = true)
    {
        if (_routes.TryGetValue(pilotId, out var route)) route.ResetAutopilot(forgetState);
    }

    internal bool IsStopCurrent(AlertDelivery delivery) => RouteFor(delivery.PilotId).IsStopCurrent(delivery);
    internal bool IsCampBrakeCurrent(AlertDelivery delivery) => RouteFor(delivery.PilotId).IsCampBrakeCurrent(delivery);

    private sealed partial class PilotRoute
    {
        private const int MaxStopAlerts = 4;
        private sealed record AutopilotStop(Guid? Trip, Guid Grant, long System, DateTime At, bool AtPin)
        {
            internal string Incident { get; } = $"autopilot:{Guid.NewGuid():N}";
            internal DateTime RepeatAt;
            internal int Alerts;
        }

        private sealed record CampBrakeWrite(Guid RouteId, PilotFix Position, RouteWatch.State Route, Incident Camp,
            RouteNotice Warning, string Reason)
        {
            internal string IncidentId { get; } = $"camp-brake:{Guid.NewGuid():N}";
            internal long Next => Route.Systems[Route.Index + 1];
            internal string System => CampName(Warning, Position);
            internal string HoldText => $"{CampAhead} in {System}. Autopilot stopped. Hold.";
            internal DateTime StartedAt;
            internal bool Succeeded;
            internal bool Cleared;
            internal bool Resumed;

            internal bool OnApproach(PilotFix fix, RouteWatch.State? route)
                => fix.Who?.GrantId == Position.Who!.GrantId && fix.SystemId == Position.SystemId && fix.Docked != true
                    && route is { Following: true, JumpsLeft: > 0 } && route.TripId == Route.TripId && route.Here == fix.SystemId
                    && route.Systems[route.Index + 1] == Next;
        }

        private AutopilotStop? _stop;
        private (Guid Grant, bool Engaged)? _autopilot;
        private CampBrakeWrite? _campBrake;
        private (Guid Trip, long System)? _visitedPin;
        private bool _hintShown;
        private DateTime? _writingSince;
        private (Guid Trip, DateTime Start, DateTime Finished, string Reason)? _recentWrite;

        internal void ResetAutopilot(bool forgetState)
        {
            lock (_routeGate)
            {
                if (forgetState) _autopilot = null;
                _recentWrite = null;
                _stop = null;
            }
        }

        internal bool ObserveAutopilot(bool engaged, bool waypointReached, DateTime at)
        {
            Action? announce = null;
            bool watching;
            lock (_routeGate)
            {
                var fix = Fix;
                var now = Now;
                FollowMoves(now, fix);
                var route = Watch.Current;
                watching = WatchingAutopilot(fix, route);
                if (fix.Who is not { } pilot || at > now || now - at > TimeSpan.FromSeconds(15))
                    return watching;
                _autopilot = (pilot.GrantId, engaged);
                if (engaged)
                {
                    if (_campBrake is { Cleared: true } brake) brake.Resumed = true;
                    if (_stop is not null || _recentWrite is { } write && at >= write.Finished)
                        _recentWrite = null;
                    _stop = null;
                }
                else if (!SuppressStop(fix, route) && (watching || _writingSince is not null) && !fix.ConfirmedDocked(now)
                    && (_stop is null || _stop.Trip != route?.TripId || _stop.Grant != pilot.GrantId)
                    && (route is null || at.AddSeconds(1) >= route.SetAt || _writingSince is not null
                        || WriteReason(route.TripId, at) is not null))
                {
                    var pin = waypointReached && route is not null && _visitedPin == (route.TripId, fix.SystemId);
                    _stop = new(route?.TripId, pilot.GrantId, fix.SystemId, at, pin);
                    announce = PrepareAutopilotStop(fix, now);
                }
            }
            announce?.Invoke();
            return watching;
        }

        private bool AutopilotIs(PilotFix fix, bool engaged)
            => _autopilot is { } state && state.Grant == fix.Who?.GrantId && state.Engaged == engaged;

        private bool CanBrake(PilotFix fix, DateTime now)
        {
            var config = _owner._settings.Current;
            return config.CampBrake && config.Enabled && config.Killfeed && CanSetRoute(fix, now) && fix.Docked != true
                && AutopilotIs(fix, engaged: true);
        }

        private bool BrakeAttempted(PilotFix fix, Incident camp)
            => _campBrake is { } brake && brake.Camp == camp && brake.Position.SystemId == fix.SystemId
                && brake.Position.Who!.GrantId == fix.Who?.GrantId;

        private async Task ApplyCampBrakeAsync(CampBrakeWrite brake, RerouteAlerts alerts, CancellationToken stop)
        {
            var pilot = brake.Position.Who!;
            List<RouteService.Destination> queue;
            lock (_routeGate)
            {
                var fix = Fix;
                if (!SameQueueContext(fix)) return;
                if (brake.Warning.CynoOnly && !_owner._killfeed.CynoFallbackAvailable) return;
                if (!CanBrake(fix, Now) || brake.Warning.Expires <= Now)
                {
                    MarkNotRerouted(brake.Warning, brake.Camp, brake.Reason, alerts);
                    return;
                }
                _campBrake = brake;
                _writingSince = brake.StartedAt = Now;
                queue = _waypoints!;
            }

            using var timeout = new CancellationTokenSource(WriteBudget, _owner._time);
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(stop, timeout.Token);
            var failure = await ReplaceWaypointsAsync(pilot.CharacterId, queue, pilot.GrantId, Validate, batch.Token, ValidateFirst);
            var sameGrant = HasGrant(pilot.CharacterId, pilot.GrantId);
            lock (_routeGate)
            {
                var fix = Fix;
                var complete = failure is null && sameGrant && StillCurrent(fix);
                if (!complete && (failure is null || failure.MayHaveChanged) && _managedRouteId == brake.RouteId
                    && _managedGrant == pilot.GrantId && Watch.Current?.TripId == brake.Route.TripId)
                {
                    // Keep the local watch, but drop authority over an unconfirmed queue.
                    _managedGrant = null;
                }
                if (Watch.Current != brake.Route) return;
                if (!complete)
                {
                    if (failure is { MayHaveChanged: false, Error: WaypointContextChangedException } && _campBrake == brake)
                        _campBrake = null;
                    MarkNotRerouted(brake.Warning, brake.Camp, WaypointAccess, alerts);
                    return;
                }

                brake.Succeeded = true;
                _stop = null;
                _recentWrite = null;
                MarkNotRerouted(brake.Warning, brake.Camp, brake.Reason, alerts);
                if (brake.Warning.Expires is { } expires && expires > Now)
                    alerts.Add(PrepareCampBrake(brake, cleared: false, expires));
            }

            bool StillCurrent(PilotFix fix) => _campBrake == brake && SameQueueContext(fix);

            bool SameQueueContext(PilotFix fix) => _managedRouteId == brake.RouteId
                && Watch.Current == brake.Route && SamePosition(brake.Position, fix) && fix.Docked != true
                && CanSetRoute(fix, Now) && HasWaypointAccess(fix, brake.Route) && MapMatchesArchive(fix.Sde);

            void Validate()
            {
                lock (_routeGate)
                    if (!StillCurrent(Fix)) throw new WaypointContextChangedException();
            }

            void ValidateFirst()
            {
                lock (_routeGate)
                {
                    var fix = Fix;
                    if (!StillCurrent(fix) || !CanBrake(fix, Now) || brake.Warning.Expires <= Now
                        || brake.Warning.CynoOnly && !_owner._killfeed.CynoFallbackAvailable)
                        throw new WaypointContextChangedException();
                }
            }
        }

        private bool SuppressStop(PilotFix fix, RouteWatch.State? route)
            => _campBrake is { Succeeded: true, Resumed: false } brake && brake.OnApproach(fix, route);

        private void CheckCampBrakeClear(PilotFix fix, RouteWatch.State route, SdeLite sde, DateTime now, RerouteAlerts alerts, bool camped)
        {
            if (_campBrake is not { Succeeded: true, Resumed: false } brake || !brake.OnApproach(fix, route)) return;
            if (camped || HasDisplayedCamp(route, sde, now))
            {
                brake.Cleared = false;
                return;
            }
            if (brake.Cleared || !fix.HasCurrentPosition(now) || !HasBrakeCoverage(brake, now)) return;

            brake.Cleared = true;
            alerts.Add(PrepareCampBrake(brake, cleared: true, now.AddSeconds(30)));
        }

        private bool HasDisplayedCamp(RouteWatch.State route, SdeLite sde, DateTime now)
            => _owner._killfeed.GateReports(RouteWatch.TravelLegs(route.Systems, route.Index, 1), sde, now)
                .Any(report => report.Crossing == 1 && report.IndicatesCamp);

        internal bool IsCampBrakeCurrent(AlertDelivery delivery)
        {
            lock (_routeGate)
            {
                var now = Now;
                var fix = Fix;
                return _owner._settings.Current.Killfeed && _campBrake is { Succeeded: true } brake
                    && brake.IncidentId == delivery.Incident && Watch.Current is { } route
                    && brake.OnApproach(fix, route) && fix.HasCurrentPosition(now)
                    && (delivery.Stage == 1 ? !brake.Cleared && _routeWarning is { Braked: true }
                        : brake.Cleared && !brake.Resumed && _routeWarning?.Crossing != 1 && HasBrakeCoverage(brake, now)
                            && fix.Sde is { } sde && !HasDisplayedCamp(route, sde, now)
                            && !HasHostileGateIntel(HostileGateIntel(delivery.PilotId, now), brake.Position.SystemId, brake.Next));
            }
        }

        private bool HasBrakeCoverage(CampBrakeWrite brake, DateTime now)
            => !_owner._killfeed.FeedsDown()
                && _owner._killfeed.CoversRoute([brake.Position.SystemId, brake.Next], brake.StartedAt, now - KillfeedFeature.Freshness);

        private Action PrepareCampBrake(CampBrakeWrite brake, bool cleared, DateTime expires)
        {
            var text = cleared ? $"{brake.System} clear. Re-engage autopilot." : brake.HoldText;
            var warning = brake.Warning;
            var delivery = new AlertDelivery(brake.IncidentId, cleared ? 2 : 1, cleared ? "Autopilot off" : CampAhead, warning.PilotId, warning.Pilot, warning.Place,
                Now, expires, expires, cleared ? AwayAlerts.Autopilot : AwayAlerts.Autopilot | AwayAlerts.Gate,
                FromSystem: brake.Position.SystemId, NextSystem: brake.Next, Source: text);
            return () => _owner._alerts.Raise(2, "route", text, facts: new(cleared ? CampBrakeClear : CampBrakeStopped,
                Payload: warning.Attribution, CharacterId: warning.PilotId), delivery: delivery);
        }

        private void WroteWaypoints(DateTime started, string reason)
        {
            if (Watch.Current is not { } route) return;
            _recentWrite = (route.TripId, started, Now, reason);
            if (_stop is { } stop && stop.At.AddSeconds(1) >= started)
                _stop = stop with { Trip = route.TripId };
        }

        // Log timestamps have one-second precision. A disable can be read after the entire batch completes.
        private string? WriteReason(Guid trip, DateTime at) => _recentWrite is { } write && write.Trip == trip
            && at.AddSeconds(1) >= write.Start && at <= write.Finished.AddSeconds(3) ? write.Reason : null;

        internal bool IsStopCurrent(AlertDelivery delivery)
        {
            lock (_routeGate) return _stop?.Incident == delivery.Incident && StopOnRoute(Fix, Watch.Current);
        }

        private bool WatchingAutopilot(PilotFix fix, RouteWatch.State? route)
        {
            if (route is null) return false;
            var state = State(fix, route);
            // A station or structure in this system stays in the queue until the pilot docks there.
            return state == "watching" || state == "pending" && route.Following && route.Here == fix.SystemId
                && route.JumpsLeft == 0 && route.WaypointLocations is { Count: > 0 } locations && locations[0] != route.Here;
        }

        private bool StopOnRoute(PilotFix fix, RouteWatch.State? route)
            => _stop is { } stop && AutopilotIs(fix, engaged: false) && !SuppressStop(fix, route)
                && route is not null && stop.Trip == route.TripId
                && fix.Who?.GrantId == stop.Grant && stop.System == fix.SystemId && fix.Online
                && !fix.ConfirmedDocked(Now) && WatchingAutopilot(fix, route);

        private Action? PrepareAutopilotStop(PilotFix fix, DateTime now)
        {
            if (_stop is not { } stop || _writingSince is not null) return null;
            var route = Watch.Current;
            if (!StopOnRoute(fix, route))
            {
                _stop = null;
                return null;
            }
            if (stop.Alerts >= MaxStopAlerts || stop.RepeatAt > now) return null;

            var here = SystemName(fix, fix.SystemId);
            long? next = route!.JumpsLeft > 0 ? route.Systems[route.Index + 1] : null;
            var text = WriteReason(route.TripId, stop.At) is { } reason
                ? $"{reason} Re-engage autopilot." + (next is { } gate ? $" Next gate {SystemName(fix, gate)}." : "")
                : $"Autopilot off at {here}, {route.JumpsLeft} {(route.JumpsLeft == 1 ? "jump" : "jumps")} left. Re-engage.";
            var camp = _warningRoute == route && _routeWarning is { Crossing: 1, Title: "Hold before jumping" } warning
                && warning.Expires > now ? warning : null;
            if (camp is not null)
                text = $"{CampAhead} in {CampName(camp, fix)}. Autopilot stopped. Hold.";
            var pilot = fix.Who!;
            var hint = stop.AtPin && !_hintShown && !File.Exists(HintPath(pilot.CharacterId));
            if (hint) text += " Uncheck Disable Autopilot at each Waypoint.";
            stop.RepeatAt = now.AddSeconds(_owner._settings.Current.AutopilotReminderSeconds);
            stop.Alerts++;
            var delivery = new AlertDelivery(stop.Incident, 1, camp is null ? "Autopilot off" : CampAhead, pilot.CharacterId, pilot.Name, here,
                now, stop.RepeatAt, stop.RepeatAt, AwayAlerts.Autopilot, FromSystem: fix.SystemId, NextSystem: next, Source: text);
            if (hint) _hintShown = true;
            return () =>
            {
                var alert = _owner._alerts.Raise(2, "route", text,
                    facts: new(AutopilotStopped, SystemId: fix.SystemId, CharacterId: pilot.CharacterId), delivery: delivery);
                if (!hint) return;
                if (alert is null)
                {
                    lock (_routeGate) _hintShown = false;
                    return;
                }
                if (HintPath(pilot.CharacterId) is { } path)
                    try
                    {
                        Directory.CreateDirectory(_owner._routeFolder!);
                        File.WriteAllText(path, "");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { _owner._logger?.LogWarning(ex, "Could not save autopilot hint for {Pilot}", pilot.CharacterId); }
            };
        }

        private string? HintPath(long pilotId) => _owner._routeFolder is { } folder
            ? Path.Combine(folder, $"autopilot-hint-{pilotId}") : null;
    }
}
