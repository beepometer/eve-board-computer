using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class RouteFeature
{
    internal const string AutopilotStopped = "route.autopilot_stopped";
    internal const string HoldBeforeJump = "route.hold";

    internal bool ObserveAutopilot(long pilotId, bool engaged, bool waypointReached, DateTime at)
        => RouteFor(pilotId).ObserveAutopilot(engaged, waypointReached, at);

    internal void ResetAutopilot(long pilotId, bool forgetState = true)
    {
        if (_routes.TryGetValue(pilotId, out var route)) route.ResetAutopilot(forgetState);
    }

    internal bool IsStopCurrent(AlertDelivery delivery) => RouteFor(delivery.PilotId).IsStopCurrent(delivery);

    private sealed partial class PilotRoute
    {
        private const int MaxStopAlerts = 4;
        private sealed record AutopilotStop(Guid? Trip, Guid Grant, long System, DateTime At, bool AtPin)
        {
            internal string Incident { get; } = $"autopilot:{Guid.NewGuid():N}";
            internal DateTime RepeatAt;
            internal int Alerts;
        }

        private AutopilotStop? _stop;
        private Guid? _autopilotOffGrant;
        private (Guid Trip, long System)? _visitedPin;
        private bool _hintShown;
        private DateTime? _writingSince;
        private (Guid Trip, DateTime Start, DateTime Finished, string Reason)? _recentWrite;

        internal void ResetAutopilot(bool forgetState)
        {
            lock (_routeGate)
            {
                if (forgetState) _autopilotOffGrant = null;
                _recentWrite = null;
                _stop = null;
            }
        }

        internal bool ObserveAutopilot(bool engaged, bool waypointReached, DateTime at)
        {
            lock (_routeGate)
            {
                var fix = Fix;
                var now = Now;
                FollowMoves(now, fix);
                var route = Watch.Current;
                var watching = WatchingAutopilot(fix, route);
                if (fix.Who is not { } pilot || at > now || now - at > TimeSpan.FromSeconds(15))
                    return watching;
                _autopilotOffGrant = engaged ? null : pilot.GrantId;
                if (engaged)
                {
                    if (_stop is not null || _recentWrite is { } write && at >= write.Finished)
                        _recentWrite = null;
                    _stop = null;
                }
                else if ((watching || _writingSince is not null) && !fix.ConfirmedDocked(now)
                    && (_stop is null || _stop.Trip != route?.TripId || _stop.Grant != pilot.GrantId)
                    && (route is null || at.AddSeconds(1) >= route.SetAt || _writingSince is not null
                        || WriteReason(route.TripId, at) is not null))
                {
                    var pin = waypointReached && route is not null && _visitedPin == (route.TripId, fix.SystemId);
                    _stop = new(route?.TripId, pilot.GrantId, fix.SystemId, at, pin);
                    CheckAutopilotStop(fix, now);
                }
                return watching;
            }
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
            => _stop is { } stop && stop.Grant == _autopilotOffGrant && route is not null && stop.Trip == route.TripId
                && fix.Who?.GrantId == stop.Grant && stop.System == fix.SystemId && fix.Online
                && !fix.ConfirmedDocked(Now) && WatchingAutopilot(fix, route);

        private void CheckAutopilotStop(PilotFix fix, DateTime now)
        {
            if (_stop is not { } stop || _writingSince is not null) return;
            var route = Watch.Current;
            if (!StopOnRoute(fix, route))
            {
                _stop = null;
                return;
            }
            if (stop.Alerts >= MaxStopAlerts || stop.RepeatAt > now) return;

            var here = SystemName(fix, fix.SystemId);
            long? next = route!.JumpsLeft > 0 ? route.Systems[route.Index + 1] : null;
            var text = WriteReason(route.TripId, stop.At) is { } reason
                ? $"{reason} Re-engage autopilot." + (next is { } gate ? $" Next gate {SystemName(fix, gate)}." : "")
                : $"Autopilot stopped at {here}, {route.JumpsLeft} {(route.JumpsLeft == 1 ? "jump" : "jumps")} left. Re-engage.";
            if (_warningRoute == route && _routeWarning is { Crossing: 1, Title: "Hold before jumping" } warning && warning.Expires > now)
                text = $"Autopilot stopped. {HoldText(warning, fix)}";
            var pilot = fix.Who!;
            var hint = stop.AtPin && !_hintShown && !File.Exists(HintPath(pilot.CharacterId));
            if (hint) text += " Uncheck Disable Autopilot at each Waypoint.";
            stop.RepeatAt = now.AddSeconds(_owner._settings.Current.AutopilotReminderSeconds);
            var alert = _owner._alerts.Raise(2, "route", text, facts: new(AutopilotStopped, SystemId: fix.SystemId, CharacterId: pilot.CharacterId),
                delivery: new(stop.Incident, 1, "Autopilot stopped", pilot.CharacterId, pilot.Name, here,
                    now, stop.RepeatAt, stop.RepeatAt, AwayAlerts.Autopilot, FromSystem: fix.SystemId,
                    NextSystem: next, Source: text));
            stop.Alerts++;
            if (hint && alert is not null)
            {
                _hintShown = true;
                if (HintPath(pilot.CharacterId) is { } path)
                    try
                    {
                        Directory.CreateDirectory(_owner._routeFolder!);
                        File.WriteAllText(path, "");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { _owner._logger?.LogWarning(ex, "Could not save autopilot hint for {Pilot}", pilot.CharacterId); }
            }
        }

        private string? HintPath(long pilotId) => _owner._routeFolder is { } folder
            ? Path.Combine(folder, $"autopilot-hint-{pilotId}") : null;
    }
}
