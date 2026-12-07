using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal sealed record Cue(string Title, string Text, string? Instruction = null,
        int? HullSeconds = null, int? CapSeconds = null, string? Pilot = null, long? PilotId = null,
        CynoAttribution? Attribution = null);
    internal sealed record PhoneEvent(string Title, string Text, string? Pilot, string? Place, string? Source, DateTime At);
    internal sealed record GateEvidence(string Kind, string? Source, string Gate, string System, DateTime? At,
        string Side, int? Kills = null, int? SpanMinutes = null, CynoAttribution? Attribution = null, string? KillDetail = null);
    internal sealed record Gate(string System, string State, bool Checked = false, GateEvidence? Evidence = null);
    internal sealed record Route(string Destination, string State, int? JumpsLeft, IReadOnlyList<Gate> Gates,
        int Passed = 0, bool AutopilotOff = false, string? WaypointStop = null);
    internal sealed record PhoneStatus(bool Active, bool Enabled, DateTime At, long? CharacterId, string? Character,
        string? System, string Position, Cue? Cue, Route? Route, IReadOnlyList<Cue>? OtherCues = null,
        RouteFeature.RouteControl? RouteControl = null, IReadOnlyList<RouteFeature.RouteControl>? OtherRouteControls = null,
        DateTime? MutedUntil = null);

    internal static PhoneStatus StatusForPage(BoardComputer computer) =>
        computer.ForCharacter(null, fix => StatusForPage(computer, fix));

    private static PhoneStatus StatusForPage(BoardComputer computer, PilotFix fix)
    {
        var now = computer.UtcNow;
        var active = computer.Summary.Active;
        var enabled = computer.Config.Enabled;
        var position = Position(fix, now);
        var routes = computer.Feature<RouteFeature>();
        var match = active && enabled ? WatchAlert(computer, fix) : null;
        var watched = routes?.PhoneRoute(fix, match);
        var route = PhoneRoute(watched);
        var others = active && enabled
            ? computer.PilotFixes().Where(other => other.Who?.CharacterId != fix.Who?.CharacterId).ToArray() : [];
        var live = active && enabled ? PilotCues(computer, fix, route, watched?.Reroute, routes, others, watched) : [];
        var unavailable = Unavailable(active, enabled, position);
        var cues = live.Length == 0 && unavailable is not null ? [new Cue(RouteFeature.NotWatching, unavailable)] : live;
        var controls = others.Select(other => routes?.PhoneRouteControl(other)).OfType<RouteFeature.RouteControl>().ToArray();

        if (route is not null && unavailable is not null)
            route = route with { JumpsLeft = null, Gates = [], AutopilotOff = false, WaypointStop = null };
        else if (route is not null && cues.Any(cue => cue.PilotId is null && cue.Title == RouteFeature.CampAhead))
            route = route with { AutopilotOff = false, WaypointStop = null };
        else if (route is { WaypointStop: null } && cues.Any(cue => cue.PilotId is null && cue.Title == RouteFeature.DetourSet))
            route = route with { AutopilotOff = false };

        return new(active, enabled, now, fix.Who?.CharacterId, fix.Who?.Name,
            fix.HasTravelPosition(now) ? fix.SystemName : null, position, cues.FirstOrDefault(), route,
            cues.Length > 1 ? cues[1..] : null, active && enabled ? watched?.Control : null,
            controls.Length > 0 ? controls : null, computer.AlertsMutedUntil);
    }

    internal static string? Unavailable(bool active, bool enabled, string position) => (active, enabled, position) switch
    {
        (false, _, _) => "Computer unreachable",
        (_, false, _) => "Board paused",
        (_, _, "no_pilot") => "No pilot",
        (_, _, "offline") => "Pilot offline",
        (_, _, "unknown") => "Position unknown",
        _ => null
    };

    private static string Position(PilotFix fix, DateTime now) =>
        fix.Who is null ? "no_pilot" : !fix.HasOnlineEvidence(now) ? "unknown" : !fix.Online ? "offline"
        : !fix.HasTravelPosition(now) ? "unknown" : fix.Docked switch
        {
            true when fix.ConfirmedDocked(now) => "docked",
            false => "space",
            null => "located",
            _ => "unknown"
        };

    private static WatchMatch? WatchAlert(BoardComputer computer, PilotFix fix)
        => fix.Who is { } pilot && computer.AlertsMutedUntil is null
            ? computer.Feature<AssistantWatches>()?.CurrentAlert(pilot.CharacterId, phone: true)?.LastMatch : null;

    private static Route? PhoneRoute(RouteFeature.PhoneWatch? watched)
    {
        if (watched?.View is not { State: not "arrived" } view) return null;
        return new(view.Title, view.State, view.JumpsLeft, NextGates(view,
            watched.Reroute?.Warning is { Crossing: not null, Reason: not null } warning ? warning : null),
            view.Passed, watched.ResumeAutopilot, view.WaypointStop);
    }

    internal static Cue[] PilotCues(BoardComputer computer, PilotFix followed, Route? route,
        RouteFeature.RerouteState? reroute, RouteFeature? routes, IReadOnlyList<PilotFix> others,
        RouteFeature.PhoneWatch? watched = null)
    {
        if (!computer.Config.Enabled) return [];

        var cues = new List<Cue>();
        var alerts = computer.LiveAlerts.ToArray();
        var charge = alerts.FirstOrDefault(alert => alert.RuleId == GameLogFeature.UndockChargeWarning)?.Delivery;
        AddPilotCues(followed, route, reroute, watched, showPilot: false);
        foreach (var fix in others)
        {
            var hit = WatchAlert(computer, fix);
            var alt = routes?.PhoneRoute(fix, hit);
            AddPilotCues(fix, PhoneRoute(alt), alt?.Reroute, alt, showPilot: true);
        }

        return OrderCues(cues);

        void AddPilotCues(PilotFix fix, Route? path, RouteFeature.RerouteState? state,
            RouteFeature.PhoneWatch? watch, bool showPilot)
        {
            if (fix.Who is not { } pilot) return;
            var position = Position(fix, computer.UtcNow);
            if (position != "offline") Add(CombatBanner(computer.CombatCues(fix)));
            if (Unavailable(true, true, position) is not null) return;

            var camp = RouteCue(state, path, watch?.WatchCrossing, watch?.WatchSystem, watch?.ResumeAutopilot == true,
                computer.Config.AutoReroute, watch?.DetourAdvisory, watch?.View?.WatchOnly == true,
                watch?.BrakeStatus ?? RouteFeature.CampBrakeStatus.Manual);
            Add(camp);
            if (camp is null && alerts.Any(alert => alert.RuleId == RouteFeature.AutopilotWaiting
                && alert.CharacterId == pilot.CharacterId))
                Add(new(RouteFeature.AutopilotWaitingTitle, RouteFeature.AutopilotWaitingText));
            if (path?.State == "watching")
                Add(DetourCue(state, camp is null && path.WaypointStop is null
                    && watch is { } autopilot && (autopilot.AutopilotOff || autopilot.ResumeAutopilot)));
            if (charge?.PilotId == pilot.CharacterId)
                Add(new("No charges", charge.Source ?? charge.Title));
            if (watch?.ArrivedInSpace == true)
                Add(new(RouteFeature.ArrivalTitle, RouteFeature.ArrivalText));
            if (watch?.View?.CoverageMissing == true)
                Add(new(RouteFeature.NotWatching, RouteFeature.NoCoverage));
            else if (path?.State == "paused")
                Add(new(RouteFeature.NotWatching, "Watch paused"));
            else if (path?.State == "off_route" && watch?.View?.Issue is { } reason)
                Add(new(RouteFeature.NotWatching, reason));

            void Add(Cue? cue)
            {
                if (cue is not null)
                    cues.Add(showPilot ? cue with { Pilot = pilot.Name, PilotId = pilot.CharacterId } : cue);
            }
        }
    }

    // Stable ordering keeps the followed pilot first among equally urgent cues.
    internal static Cue[] OrderCues(IEnumerable<Cue> cues) => cues.OrderBy(cue => cue.Title switch
    {
        "Tackled" => 0, "Under fire" => 1, RouteFeature.CampAhead => 2, RouteFeature.AutopilotWaitingTitle => 3,
        RouteFeature.DetourSet => 4, "No charges" => 5, RouteFeature.ArrivalTitle => 6, _ => 7
    }).ToArray();

    internal static Cue? CombatBanner(IReadOnlyList<FightState.CombatCue> calls)
    {
        if (calls.Count == 0) return null;
        var pressure = calls.FirstOrDefault(call => call.Kind is "scram" or "point" or "fire");
        var tackle = pressure?.Kind switch { "scram" => "Scram", "point" => "Point", _ => null };
        var source = pressure?.Source ?? calls.FirstOrDefault(call => call.Source is not null)?.Source;
        var text = string.Join(" · ", new[] { tackle, source }.OfType<string>());
        return new(tackle is null ? "Under fire" : "Tackled", text,
            HullSeconds: calls.FirstOrDefault(call => call.Kind == "hull")?.Seconds,
            CapSeconds: calls.FirstOrDefault(call => call.Kind == "cap")?.Seconds);
    }

    internal static Cue? RouteCue(RouteFeature.RerouteState? reroute, Route? route, int? matchCrossing = null,
        string? matchSystem = null, bool autopilotStopped = false, bool autoReroute = false,
        RouteFeature.RouteNotice? advisory = null, bool watchOnly = false,
        RouteFeature.CampBrakeStatus brakeStatus = RouteFeature.CampBrakeStatus.Manual)
    {
        if (reroute?.Warning is { AutopilotOn: true } resumed)
            return Camp(resumed.CampSystem, resumed.Crossing, Hold("Autopilot on. Hold.", resumed), resumed.Attribution);
        if (reroute?.Warning is { Braked: true } brake)
            return Camp(brake.CampSystem, brake.Crossing, Hold("Autopilot stopped. Hold.", brake), brake.Attribution);
        if (reroute?.Change is { Title: "Reroute failed" } failure)
        {
            var instruction = failure.Detail == "Waypoints restored"
                ? "Route change failed. Previous route kept." : "Route change failed. Check your route in EVE.";
            if (failure.Crossing == 1 && brakeStatus != RouteFeature.CampBrakeStatus.Manual)
                instruction = $"Stop autopilot. {instruction}";
            return Camp(failure.CampSystem, failure.Crossing, instruction, failure.Attribution);
        }

        var gates = route?.Gates ?? [];
        for (var i = 0; i < gates.Count; i++)
        {
            if (gates[i].State != "camp" && i + 1 != matchCrossing) continue;
            var warning = reroute?.Warning?.Crossing == i + 1 ? reroute.Warning : null;
            var evidence = gates[i].Evidence;
            if (warning is null && advisory?.Crossing == i + 1 && advisory.EvidenceAt == evidence?.At) warning = advisory;
            return Camp(gates[i].System, i + 1, Instruction(i + 1, warning, evidence?.Kind),
                warning?.Attribution ?? evidence?.Attribution);
        }
        return matchSystem is null ? null : Camp(matchSystem, matchCrossing, Instruction(matchCrossing, null, null));

        string? Instruction(int? crossing, RouteFeature.RouteNotice? warning, string? kind)
        {
            var actionable = GateReport.IsActionable(kind);
            var nextCamp = crossing == 1 && actionable;
            var reason = Reason(warning);
            if (reason is null && autoReroute && warning?.Reason != RouteFeature.NextGate
                && (!nextCamp || brakeStatus != RouteFeature.CampBrakeStatus.Pending))
                reason = watchOnly ? "Watch only." : actionable || warning is not null
                    ? "Checking detour." : "Camp unconfirmed.";
            if (!nextCamp) return reason;
            var hold = brakeStatus switch
            {
                RouteFeature.CampBrakeStatus.Pending => "Checking camp response.",
                RouteFeature.CampBrakeStatus.Applying => "Applying camp brake.",
                RouteFeature.CampBrakeStatus.Unconfirmed => "Camp brake unconfirmed. Stop autopilot.",
                RouteFeature.CampBrakeStatus.AutopilotOn => "Stop autopilot before jumping.",
                _ => autopilotStopped ? "Autopilot stopped. Hold." : "Hold before jumping."
            };
            return Join(hold, autoReroute ? reason : DetourReason(warning));
        }

        string Hold(string instruction, RouteFeature.RouteNotice? warning)
            => Join(instruction, autoReroute ? Reason(warning) : DetourReason(warning));

        static string Join(string instruction, string? reason)
            => reason is null ? instruction : $"{instruction} {reason}";

        static string? Reason(RouteFeature.RouteNotice? warning) => DetourReason(warning) ?? (warning?.Reason switch
        {
            RouteFeature.AwaitingFork => "Detour planned.",
            RouteFeature.AlreadyRerouted => "Already rerouted.",
            RouteFeature.AutoOff => "Auto reroute off.",
            RouteFeature.Stopped => "Auto reroute stopped.",
            RouteFeature.WatchOnly => "Watch only.",
            RouteFeature.PilotOffline => "Pilot offline.",
            RouteFeature.PositionUnknown => "Position unknown.",
            RouteFeature.WaypointAccess => "Waypoint access unavailable.",
            _ => null
        });

        static string? DetourReason(RouteFeature.RouteNotice? warning) => warning?.Reason switch
        {
            RouteFeature.DetourCoverage => "Detour coverage missing.",
            RouteFeature.DetourLimit when warning.ExtraJumps is { } extra => $"Detour +{extra} {(extra == 1 ? "jump" : "jumps")}, over limit.",
            RouteFeature.NoSaferRoute => "No safer detour.",
            RouteFeature.CommittedGate => "Detour requires changing the next gate.",
            RouteFeature.AddsLowSec => "Detour adds low-sec or null-sec.",
            RouteFeature.UnconfirmedCamp => "Camp unconfirmed.",
            _ => null
        };

        static Cue Camp(string? place, int? crossing, string? instruction, CynoAttribution? attribution = null)
        {
            var distance = crossing switch { 1 => "next gate", > 1 => $"{crossing} jumps", _ => null };
            return new(RouteFeature.CampAhead, string.Join(", ", new[] { place, distance }.OfType<string>()),
                instruction, Attribution: attribution);
        }
    }

    internal static Cue? DetourCue(RouteFeature.RerouteState? reroute, bool autopilotOff)
    {
        if (reroute?.Change is not { Title: "Rerouted" } change) return null;
        var jumps = change.ExtraJumps is { } n ? $", {n:+0;-0;0} {(Math.Abs(n) == 1 ? "jump" : "jumps")}" : "";
        return new(RouteFeature.DetourSet, $"Around {change.CampSystem}{jumps}.",
            autopilotOff ? "Re-engage autopilot." : null, Attribution: change.Attribution);
    }

    internal static Gate[] NextGates(RouteFeature.WatchedRoute route, RouteFeature.RouteNotice? warning = null)
    {
        return RouteFeature.NextCrossings(route, warning).Select((gate, index) =>
        {
            var evidence = gate.Report is { } report ? Evidence(report) :
                warning?.Crossing == index + 1 && warning.CampSide is { } side
                    ? new("likely_camp", null, warning.Place ?? gate.System,
                        warning.CampSystem ?? gate.System, warning.EvidenceAt, side, Attribution: warning.Attribution)
                    : null;
            return new Gate(gate.System, gate.State, gate.Checked, evidence);
        }).ToArray();

        static GateEvidence Evidence(GateReport report) => new(report.Kind, report.Source, report.Gate, report.System,
            report.At, report.Side, report.Kills, report.SpanMinutes, report.Attribution, report.KillDetail);
    }

    internal static PhoneEvent Event(Alert alert)
        => new(alert.Delivery?.Title ?? "Event", alert.Text, alert.Delivery?.Pilot,
            alert.Delivery?.Place, alert.Delivery?.Source, alert.Delivery?.Observed ?? alert.Time);

    internal static void MapPhoneEndpoints(this WebApplication app, BoardComputer computer)
    {
        app.MapGet("/api/status", IResult (long? characterId) =>
        {
            if (characterId <= 0) return Results.BadRequest();
            try { return computer.ForCharacter(characterId, fix => Results.Json(StatusForPage(computer, fix), Json)); }
            catch (EngineCharacterMismatchException) { return Results.Conflict(); }
        });
        app.MapGet("/api/event/{id:guid}", IResult (Guid id) =>
            computer.Journal.Find(id) is { } alert ? Results.Json(Event(alert), Json) : Results.NotFound());
        app.MapPost("/api/route/stop", IResult (RouteStop stop) =>
        {
            if (stop.PilotId <= 0 || stop.RouteId == Guid.Empty) return Results.BadRequest();
            if (!computer.Summary.Active || computer.Feature<RouteFeature>() is not { } route) return Results.Conflict();
            try
            {
                route.StopReroute(stop.PilotId, stop.RouteId);
                return Results.Json(StatusForPage(computer), Json);
            }
            catch (InvalidOperationException) { return Results.Conflict(); }
        });
    }

    internal sealed record RouteStop(long PilotId, Guid RouteId);
}
