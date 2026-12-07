using EveBoardComputer.Services;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class RouteFeature
{
    internal const string AutopilotStopped = "route.autopilot_stopped";
    internal const string AutopilotWaiting = "route.autopilot_waiting";
    internal const string AutopilotWaitingTitle = "Autopilot waiting";
    internal const string AutopilotWaitingText = "Confirm in EVE.";
    internal const string HoldBeforeJump = "route.hold";
    internal const string CampBrakeStopped = "route.camp_brake";
    internal const string CampBrakeResumed = "route.camp_brake_resumed";
    internal const string CampBrakeClear = "route.camp_brake_clear";

    internal enum CampBrakeStatus { Manual, AutopilotOn, Pending, Applying, Unconfirmed }

    internal static string WaypointStopText(string system)
        => "Stopped at a board waypoint. In EVE, turn off Disable Autopilot at each Waypoint.";

    internal bool ObserveAutopilot(long pilotId, bool engaged, bool waypointReached, DateTime at)
        => RouteFor(pilotId).ObserveAutopilot(engaged, waypointReached, at);

    internal void ObserveAutopilotQuestion(long pilotId, string question, DateTime at)
        => RouteFor(pilotId).ObserveAutopilotQuestion(question, at);

    internal void ResetAutopilot(long pilotId, bool forgetState = true)
    {
        if (_routes.TryGetValue(pilotId, out var route)) route.ResetAutopilot(forgetState);
    }

    internal bool IsStopCurrent(AlertDelivery delivery) => RouteFor(delivery.PilotId).IsStopCurrent(delivery);
    internal bool IsAutopilotWaitingCurrent(PilotFix fix, AlertDelivery delivery)
        => RouteFor(fix).IsAutopilotWaitingCurrent(fix, delivery);
    internal bool IsCampBrakeCurrent(AlertDelivery delivery) => RouteFor(delivery.PilotId).IsCampBrakeCurrent(delivery);

    private sealed partial class PilotRoute
    {
        private static readonly TimeSpan CampReminderInterval = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan AutopilotLogFreshness = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan AutopilotWaitingLifetime = TimeSpan.FromMinutes(15);
        private const int MaxCampStopAlerts = 4;
        private sealed record AutopilotStop(Guid? Trip, Guid Grant, long System, DateTime At, bool AtPin)
        {
            internal string Incident { get; } = $"autopilot:{Guid.NewGuid():N}";
            internal DateTime RepeatAt;
            internal int Alerts;
            internal DateTime CampRepeatAt;
            internal int CampAlerts;
        }

        private sealed record CampBrakeWrite(Guid RouteId, PilotFix Position, RouteWatch.State Route, Incident Camp,
            RouteNotice Warning, string Reason)
        {
            internal string IncidentId { get; } = $"camp-brake:{Guid.NewGuid():N}";
            internal long Next => Route.Systems[Route.Index + 1];
            internal string System => CampName(Warning, Position);
            internal string HoldText => $"{CampAhead} in {System}. Autopilot stopped. Hold.";
            internal string ResumeText => $"{CampAhead} in {System}. Autopilot on. Hold.";
            internal string ResumeIncident => IncidentId + ":resumed";
            internal DateTime StartedAt;
            internal bool Finished;
            internal bool Succeeded;
            internal bool Cleared;
            internal bool Resumed;
            internal bool Reengaged;

            internal bool OnApproach(PilotFix fix, RouteWatch.State? route)
                => fix.Who?.GrantId == Position.Who!.GrantId && fix.SystemId == Position.SystemId && fix.Docked != true
                    && route is { Following: true, JumpsLeft: > 0 } && route.TripId == Route.TripId && route.Here == fix.SystemId
                    && route.Systems[route.Index + 1] == Next;
        }

        private sealed record AutopilotDialog(Guid Trip, int Crossing, AlertDelivery Delivery, CancellationTokenSource Resolved);

        private AutopilotStop? _stop;
        private AutopilotDialog? _dialog;
        private (Guid Grant, bool Engaged)? _autopilot;
        private CampBrakeWrite? _campBrake;
        private (Guid Trip, int Crossing, string Reason, string Autopilot)? _lastBrakeSkip;
        private (Guid Trip, long System, DateTime At)? _visitedPin;
        private DateTime? _writingSince;
        private (Guid Trip, DateTime Start, DateTime Finished, string Reason)? _recentWrite;

        internal void ResetAutopilot(bool forgetState)
        {
            lock (_routeGate)
            {
                if (forgetState) _autopilot = null;
                _recentWrite = null;
                _stop = null;
                ClearAutopilotDialog();
            }
        }

        private void ClearAutopilotDialog()
        {
            _dialog?.Resolved.Cancel();
            _dialog = null;
        }

        internal void ObserveAutopilotQuestion(string question, DateTime at)
        {
            AlertDelivery delivery;
            lock (_routeGate)
            {
                var fix = Fix;
                var now = Now;
                if (fix.Who is not { } pilot || !fix.HasTravelPosition(now) || !AutopilotIs(fix, engaged: true)
                    || at > now || now - at > AutopilotLogFreshness || fix.ConfirmedDocked(now)) return;
                FollowMoves(now, fix);
                var route = Watch.Current;
                if (route is not { JumpsLeft: > 0 } || State(fix, route) != "watching" || at < route.SetAt.AddSeconds(-1)) return;
                if (_dialog is { } pending && pending.Trip == route.TripId && pending.Crossing == route.Index
                    && pending.Delivery.Source == question) return;

                ClearAutopilotDialog();
                var until = at + AutopilotWaitingLifetime;
                var resolved = new CancellationTokenSource();
                delivery = new($"autopilot-dialog:{Guid.NewGuid():N}", 1, AutopilotWaitingTitle,
                    pilot.CharacterId, pilot.Name, fix.SystemName, at, until, until,
                    FromSystem: route.Here, NextSystem: route.Systems[route.Index + 1], Source: question)
                    { Resolved = resolved.Token };
                _dialog = new(route.TripId, route.Index, delivery, resolved);
            }
            _owner._alerts.Raise(2, "route", AutopilotWaitingText, $"{AutopilotWaitingTitle}. {AutopilotWaitingText}",
                facts: new(AutopilotWaiting, SystemId: delivery.FromSystem), delivery: delivery);
        }

        internal bool IsAutopilotWaitingCurrent(PilotFix fix, AlertDelivery delivery)
        {
            lock (_routeGate)
            {
                var now = Now;
                return _dialog is { } dialog && dialog.Delivery == delivery && !fix.ConfirmedDocked(now) && AutopilotIs(fix, engaged: true)
                    && Watch.Current is { JumpsLeft: > 0 } route && route.TripId == dialog.Trip && route.Index == dialog.Crossing
                    && route.Systems[route.Index + 1] == delivery.NextSystem && State(fix, route) == "watching"
                    && fix.HasTravelPosition(now) && fix.Sde is { } sde
                    && !Evidence(route, fix, sde, now, route.JumpsLeft)
                        .Any(report => report.IndicatesCamp && report.Crossing > 0 && report.Crossing <= route.JumpsLeft)
                    && RerouteViewLocked(fix)?.Change?.Title != "Reroute failed";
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
                if (_dialog is { } dialog && at >= dialog.Delivery.Observed && at <= now) ClearAutopilotDialog();
                if (fix.Who is not { } pilot || at > now || now - at > AutopilotLogFreshness)
                    return watching;
                _autopilot = (pilot.GrantId, engaged);
                if (engaged)
                {
                    if (_campBrake is { Succeeded: true } brake && brake.OnApproach(fix, route))
                    {
                        if (brake.Cleared) brake.Resumed = true;
                        if (!brake.Reengaged && !brake.Cleared && _warningRoute == route
                            && _routeWarning is { Braked: true, Expires: { } expiry } warning && expiry > now)
                        {
                            var until = now + CampReminderInterval;
                            var delivery = new AlertDelivery(brake.ResumeIncident, 1, CampAhead, pilot.CharacterId,
                                pilot.Name, warning.Place, now, expiry < until ? expiry : until, expiry,
                                FromSystem: fix.SystemId, NextSystem: brake.Next, Source: brake.ResumeText);
                            announce = () => _owner._alerts.Raise(2, "route", brake.ResumeText,
                                facts: new(CampBrakeResumed, Payload: warning.Attribution, CharacterId: pilot.CharacterId),
                                delivery: delivery);
                        }
                        brake.Reengaged = true;
                    }
                    if (_stop is not null || _recentWrite is { } write && at >= write.Finished)
                        _recentWrite = null;
                    if (_visitedPin is { } pin && at >= pin.At) _visitedPin = null;
                    _stop = null;
                }
                else if (!SuppressStop(fix, route) && !fix.ConfirmedDocked(now)
                    && (_writingSince is not null || watching && route is not null
                        && (route.JumpsLeft > 0 || WriteReason(route.TripId, at) is not null))
                    && (_stop is null || _stop.Trip != route?.TripId || _stop.Grant != pilot.GrantId)
                    && (route is null || at.AddSeconds(1) >= route.SetAt || _writingSince is not null
                        || WriteReason(route.TripId, at) is not null))
                {
                    var atPin = _visitedPin is { } pin && pin.Trip == route?.TripId && pin.System == fix.SystemId
                        && at >= pin.At.AddSeconds(-1) && (waypointReached || at <= pin.At.AddSeconds(5));
                    _stop = new(route?.TripId, pilot.GrantId, fix.SystemId, at, atPin);
                    announce = PrepareAutopilotStop(fix, now);
                }
            }
            announce?.Invoke();
            return watching;
        }

        private bool AutopilotIs(PilotFix fix, bool engaged)
            => _autopilot is { } state && state.Grant == fix.Who?.GrantId && state.Engaged == engaged;

        private bool CanBrake(PilotFix fix, RouteWatch.State route, DateTime now)
        {
            var config = _owner._settings.Current;
            return config.CampBrake && config.Enabled && config.Killfeed && AutopilotIs(fix, engaged: true)
                && CanWriteCampApproach(fix, route, now);
        }

        private bool CanWriteCampApproach(PilotFix fix, RouteWatch.State route, DateTime now)
            => fix.Online && fix.HasOnlineEvidence(now) && fix.HasTravelPosition(now) && fix.Docked != true
                && HasWaypointAccess(fix, route) && MapMatchesArchive(fix.Sde);

        private bool BrakeAttempted(PilotFix fix, RouteWatch.State route)
            => _campBrake is { } brake && brake.OnApproach(fix, route);

        private CampBrakeStatus NextGateBrakeStatus(PilotFix fix, RouteWatch.State? route, RouteNotice? warning, DateTime now)
        {
            if (route is not null && _campBrake is { Succeeded: false } brake && brake.OnApproach(fix, route))
                return !brake.Finished && _writingSince is not null ? CampBrakeStatus.Applying : CampBrakeStatus.Unconfirmed;
            if (!AutopilotIs(fix, engaged: true)) return CampBrakeStatus.Manual;
            return route is not null && CanBrake(fix, route, now) && !BrakeAttempted(fix, route)
                && warning is not { Crossing: 1, Reason: WaypointAccess }
                ? CampBrakeStatus.Pending : CampBrakeStatus.AutopilotOn;
        }

        private void LogCampBrakeSkipped(RouteWatch.State route, PilotFix fix, string reason)
        {
            var autopilot = AutopilotIs(fix, engaged: true) ? "engaged"
                : AutopilotIs(fix, engaged: false) ? "disengaged" : "unknown";
            var decision = (route.TripId, route.Index, reason, autopilot);
            if (_lastBrakeSkip == decision) return;
            _lastBrakeSkip = decision;
            _owner._logger?.LogInformation(
                "Camp brake skipped at {System} toward {NextSystem} ({Reason}). Autopilot {Autopilot}, brake enabled {BrakeEnabled}, waypoint access {WaypointAccess}.",
                route.Here, route.Systems[route.Index + 1], reason, autopilot, _owner._settings.Current.CampBrake, HasWaypointAccess(fix, route));
        }

        private async Task ApplyCampBrakeAsync(CampBrakeWrite brake, RerouteAlerts alerts, CancellationToken stop)
        {
            var pilot = brake.Position.Who!;
            List<RouteService.Destination> queue;
            lock (_routeGate)
            {
                var fix = Fix;
                if (!SameQueueContext(fix))
                {
                    LogCampBrakeSkipped(brake.Route, fix, "waypoint context changed before the write");
                    return;
                }
                if (!CanBrake(fix, brake.Route, Now) || !HasActionableCamp(fix, brake.Route, 1, Now))
                {
                    LogCampBrakeSkipped(brake.Route, fix, "autopilot or camp eligibility changed before the write");
                    return;
                }
                _campBrake = brake;
                brake.StartedAt = BeginWaypointWrite();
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
                brake.Finished = true;
                _owner._logger?.LogInformation(
                    "Camp brake {Outcome} at {System} toward {NextSystem}. EVE acknowledged {Written} of {Total} waypoint writes.",
                    complete ? "confirmed" : "unconfirmed", brake.Route.Here, brake.Next, failure?.Written ?? queue.Count, queue.Count);
                if (!complete && (failure is null || failure.MayHaveChanged) && _managedRouteId == brake.RouteId
                    && _managedGrant == pilot.GrantId && Watch.Current?.TripId == brake.Route.TripId)
                {
                    // Keep the local watch, but drop authority over an unconfirmed queue.
                    _managedGrant = null;
                    SaveRoute(pilot.CharacterId);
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
                && Watch.Current == brake.Route && SamePosition(brake.Position, fix) && CanWriteCampApproach(fix, brake.Route, Now);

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
                    if (!StillCurrent(fix) || !CanBrake(fix, brake.Route, Now) || !HasActionableCamp(fix, brake.Route, 1, Now))
                        throw new WaypointContextChangedException();
                }
            }
        }

        private bool SuppressStop(PilotFix fix, RouteWatch.State? route)
            => _campBrake is { Succeeded: true, Resumed: false } brake && brake.OnApproach(fix, route);

        private void CheckCampBrakeClear(PilotFix fix, RouteWatch.State route, DateTime now, RerouteAlerts alerts, bool camped)
        {
            if (_campBrake is not { Succeeded: true, Resumed: false } brake || !brake.OnApproach(fix, route)) return;
            if (camped)
            {
                brake.Cleared = false;
                return;
            }
            if (brake.Cleared || !fix.HasCurrentPosition(now) || !HasBrakeCoverage(brake, now)) return;

            brake.Cleared = true;
            if (brake.Reengaged && AutopilotIs(fix, engaged: true)) brake.Resumed = true;
            else alerts.Add(PrepareCampBrake(brake, cleared: true, now.AddSeconds(30)));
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
                    && Watch.Current is { } route && brake.OnApproach(fix, route) && fix.HasCurrentPosition(now)
                    && (delivery.Incident == brake.ResumeIncident
                        ? brake.Reengaged && AutopilotIs(fix, engaged: true) && CampStillAhead()
                        : delivery.Incident == brake.IncidentId && (delivery.Stage == 1 ? !brake.Reengaged && CampStillAhead()
                            : brake.Cleared && !brake.Resumed && _routeWarning?.Crossing != 1 && HasBrakeCoverage(brake, now)
                                && fix.Sde is { } sde && !HasDisplayedCamp(route, sde, now)
                                && !HasHostileGateIntel(HostileGateIntel(delivery.PilotId, now), brake.Position.SystemId, brake.Next)));

                bool CampStillAhead() => _campBrake is { Cleared: false } && HasActionableCamp(fix, route!, 1, now);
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
            lock (_routeGate)
            {
                var route = Watch.Current;
                return _stop?.Incident == delivery.Incident && StopOnRoute(Fix, route)
                    && (delivery.Stage == 2) == (StopCamp(route, Now) is not null);
            }
        }

        private bool WatchingAutopilot(PilotFix fix, RouteWatch.State? route)
            => State(fix, route) is "watching" or "approaching";

        private bool StopOnRoute(PilotFix fix, RouteWatch.State? route)
            => _stop is { } stop && AutopilotIs(fix, engaged: false) && !SuppressStop(fix, route)
                && route is not null && stop.Trip == route.TripId
                && (route.JumpsLeft > 0 || WriteReason(route.TripId, stop.At) is not null)
                && fix.Who?.GrantId == stop.Grant && stop.System == fix.SystemId && fix.Online
                && !fix.ConfirmedDocked(Now) && WatchingAutopilot(fix, route);

        private RouteNotice? StopCamp(RouteWatch.State? route, DateTime now)
            => _warningRoute == route && _routeWarning is { Crossing: 1, Title: "Hold before jumping" } warning
                && route is not null && HasActionableCamp(Fix, route, 1, now) ? warning : null;

        private string? WaypointStopNote(PilotFix fix, RouteWatch.State route, DateTime now)
            => _stop is { AtPin: true } stop && StopOnRoute(fix, route) && StopCamp(route, now) is null
                && WriteReason(route.TripId, stop.At) is null
                ? WaypointStopText(SystemName(fix, fix.SystemId)) : null;

        private Action? PrepareAutopilotStop(PilotFix fix, DateTime now)
        {
            if (_stop is not { } stop || _writingSince is not null) return null;
            var route = Watch.Current;
            if (!StopOnRoute(fix, route))
            {
                _stop = null;
                return null;
            }
            var here = SystemName(fix, fix.SystemId);
            long? next = route!.JumpsLeft > 0 ? route.Systems[route.Index + 1] : null;
            var camp = StopCamp(route, now);
            string text;
            var until = now + CampReminderInterval;
            if (camp is not null)
            {
                if (stop.CampAlerts >= MaxCampStopAlerts || stop.CampRepeatAt > now) return null;
                stop.CampAlerts++;
                stop.CampRepeatAt = until;
                if (camp.Expires is { } expiry && expiry < until) until = expiry;
                text = $"{CampAhead} in {CampName(camp, fix)}. Autopilot stopped. Hold.";
            }
            else
            {
                if (stop.Alerts >= 2 || stop.RepeatAt > now) return null;
                stop.Alerts++;
                stop.RepeatAt = now.AddSeconds(_owner._settings.Current.AutopilotReminderSeconds);
                text = WriteReason(route.TripId, stop.At) is { } reason
                    ? $"{reason} Re-engage autopilot." + (next is { } gate ? $" Next gate {SystemName(fix, gate)}." : "")
                    : stop.AtPin ? WaypointStopText(here)
                    : $"Autopilot off at {here}, {route.JumpsLeft} {(route.JumpsLeft == 1 ? "jump" : "jumps")} left. Re-engage.";
            }
            var pilot = fix.Who!;
            var delivery = new AlertDelivery(stop.Incident, camp is null ? 1 : 2, camp is null ? "Autopilot off" : CampAhead,
                pilot.CharacterId, pilot.Name, here, now, until, until, AwayAlerts.Autopilot,
                FromSystem: fix.SystemId, NextSystem: next, Source: text);
            return () => _owner._alerts.Raise(2, "route", text,
                facts: new(AutopilotStopped, SystemId: fix.SystemId, CharacterId: pilot.CharacterId), delivery: delivery);
        }
    }
}
