using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal sealed record Cue(string Tone, string Title, string? Place = null, string? Source = null,
        int? ExtraJumps = null, string? Detail = null, int? Crossing = null, string? Pilot = null, long? PilotId = null,
        DateTime? At = null, CynoAttribution? Attribution = null);
    internal sealed record PhoneEvent(string Title, string Text, string? Pilot, string? Place, string? Source, DateTime At);
    internal sealed record GateEvidence(string Kind, string? Source, string Gate, string System, DateTime? At,
        string Side, int? Kills = null, int? SpanMinutes = null, CynoAttribution? Attribution = null);
    internal sealed record Gate(string System, string State, bool Checked = false, GateEvidence? Evidence = null);
    internal sealed record Route(string Destination, string State, int? JumpsLeft, IReadOnlyList<Gate> Gates,
        int Passed = 0, string? SetBy = null, int? WatchCrossing = null, bool WatchOnly = false, string? Issue = null, IReadOnlyList<string>? Stops = null);
    internal sealed record PhoneWatchRule(int MaxJumps, string Actor);
    internal sealed record PhoneStatus(bool Active, bool Enabled, DateTime At, long? CharacterId, string? Character,
        string? System, string Position, Cue? Cue, Route? Route, PhoneWatchRule? Watch, IReadOnlyList<Cue>? OtherCues = null,
        RouteFeature.RouteControl? RouteControl = null, IReadOnlyList<RouteFeature.RouteControl>? OtherRouteControls = null,
        DateTime? MutedUntil = null);

    internal static PhoneStatus StatusForPage(BoardComputer computer) =>
        computer.ForCharacter(null, fix => StatusForPage(computer, fix));

    private static PhoneStatus StatusForPage(BoardComputer computer, PilotFix fix)
    {
        var now = computer.UtcNow;
        var active = computer.Summary.Active;
        var config = computer.Config;
        var position = fix.Who is null ? "no_pilot" : !fix.HasOnlineEvidence(now) ? "unknown" : !fix.Online ? "offline"
            : !fix.HasPositionEvidence(now) ? "unknown" : fix.Docked switch
        {
            true when fix.ConfirmedDocked(now) => "docked",
            false => "space",
            _ => "unknown"
        };

        var tripWatches = active && fix.Who is not null ? computer.Feature<AssistantWatches>() : null;
        var mutedUntil = computer.AlertsMutedUntil;
        var match = mutedUntil is null ? tripWatches?.CurrentAlert(fix.Who!.CharacterId, phone: true) : null;
        var watch = match ?? tripWatches?.Views(fix.Who!.CharacterId).FirstOrDefault(rule => rule.Phone && rule.State == "armed");
        var routes = computer.Feature<RouteFeature>();
        var watched = routes?.PhoneRoute(fix, match?.LastMatch);
        var reroute = active ? watched?.Reroute : null;
        var warning = reroute?.Warning is { Crossing: not null, Reason: not null } decision ? decision : null;
        var route = watched?.View is { State: not "arrived" } view
            ? new Route(view.Destination, view.State, view.JumpsLeft, NextGates(view, warning), view.Passed, view.SetBy,
                watched.WatchCrossing, view.WatchOnly, view.Issue, view.Stops)
            : null;
        var others = active ? computer.PilotFixes().Where(other => other.Who?.CharacterId != fix.Who?.CharacterId).ToArray() : [];
        var cues = active ? PilotCues(computer, fix, route, reroute, routes, others, match) : [];
        var controls = others.Select(other => routes?.PhoneRouteControl(other)).OfType<RouteFeature.RouteControl>().ToArray();
        var cue = cues.FirstOrDefault();
        return new(active, config.Enabled, now, fix.Who?.CharacterId, fix.Who?.Name,
            fix.HasPositionEvidence(now) ? fix.SystemName : null, position, cue, route,
            watch is null ? null : new(watch.MaxJumps, watch.Actor), cues.Length > 1 ? cues[1..] : null,
            active ? watched?.Control : null, controls.Length > 0 ? controls : null, mutedUntil);
    }

    internal static Cue[] PilotCues(BoardComputer computer, PilotFix followed, Route? route,
        RouteFeature.RerouteState? reroute, RouteFeature? routes, IReadOnlyList<PilotFix> others, WatchRuleView? match = null)
    {
        var cues = new List<Cue>();
        AddCombatCues(followed, showPilot: false);
        if ((cues.Count == 0 || reroute?.Warning?.Braked == true) && RouteCue(reroute, route) is { } travel)
            cues.Add(travel);

        if (computer.LiveAlert is { RuleId: GameLogFeature.UndockChargeWarning, Delivery: { } undock }
            && undock.PilotId == followed.Who?.CharacterId)
            cues.Add(new("fit-warning", undock.Title));

        foreach (var alert in computer.LiveAlerts.Where(alert => alert.RuleId is RouteFeature.AutopilotStopped or RouteFeature.CampBrakeClear))
        {
            var cue = alert.Delivery!;
            var alt = cue.PilotId != followed.Who?.CharacterId;
            cues.Add(new("waypoint-warning", alert.Text, Pilot: alt ? cue.Pilot : null, PilotId: cue.PilotId));
        }

        AddWatchCue(match, followed: true);
        var watches = computer.AlertsMutedUntil is null ? computer.Feature<AssistantWatches>() : null;
        foreach (var fix in others)
        {
            if (fix.Who is not { } pilot) continue;
            AddCombatCues(fix, showPilot: true);
            var state = routes?.RerouteView(fix);
            if (state is not null && RouteCue(state, null) is { } change)
                cues.Add(change with { Pilot = pilot.Name, PilotId = pilot.CharacterId });
            AddWatchCue(watches?.CurrentAlert(pilot.CharacterId, phone: true), followed: false);
        }

        foreach (var alert in computer.LiveAlerts.Where(alert => alert.RuleId == ChatIntelFeature.HostileReport))
        {
            var cue = alert.Delivery!;
            var alt = cue.PilotId != followed.Who?.CharacterId;
            cues.Add(new("warning", cue.Title, cue.Place, Pilot: alt ? cue.Pilot : null, PilotId: alt ? cue.PilotId : null));
        }

        // Keep the followed pilot first among equally urgent cues.
        return cues.OrderByDescending(cue => cue.Tone switch
        {
            "scram" => 6, "point" => 5, "fire" => 4, "hull" => 3, "cap" or "waypoint-warning" => 2, "reroute" => 1, _ => 0
        }).ToArray();

        void AddCombatCues(PilotFix fix, bool showPilot)
        {
            foreach (var call in computer.CombatCues(fix))
                cues.Add(new(call.Kind, call.Title, Source: call.Source,
                    Pilot: showPilot ? fix.Who?.Name : null, PilotId: showPilot ? fix.Who?.CharacterId : null));
        }

        void AddWatchCue(WatchRuleView? watch, bool followed)
        {
            if (watch?.LastMatch is not { } hit) return;
            cues.Add(new("watch-warning", hit.Title, hit.Place, hit.Source, Crossing: hit.Jumps,
                Pilot: followed ? null : watch.Pilot, PilotId: followed ? null : watch.PilotId, At: hit.EvidenceAt));
        }
    }

    internal static Cue? RouteCue(RouteFeature.RerouteState? reroute, Route? route)
    {
        if (reroute?.Warning is { Braked: true } brake)
            return new("waypoint-warning", brake.Title, brake.Place, Crossing: brake.Crossing, Attribution: brake.Attribution);
        if (reroute?.Change is { Title: "Reroute failed" } failure)
        {
            var failureCrossing = GateAt(route, failure.Crossing) is { State: "camp" } gate && gate.System == failure.CampSystem
                ? failure.Crossing : null;
            return new("waypoint-warning", failure.Detail ?? RouteFeature.NotRerouted, failure.Place,
                Detail: failure.Reason, Crossing: failureCrossing, Attribution: failure.Attribution);
        }
        if (reroute?.Warning is { Crossing: { } crossing, Reason: { } reason }
            && GateAt(route, crossing) is { State: "camp" } warnedGate)
            return new("warning", reroute.Warning.Title, warnedGate.System, Detail: reason, Crossing: crossing,
                Attribution: reroute.Warning.Attribution);
        if (reroute?.Change is { Title: "Rerouted" } change)
            return new("reroute", change.Title, change.CampSystem, ExtraJumps: change.ExtraJumps,
                Detail: change.Crossing is { } avoided ? $"{avoided} ahead" : null, Attribution: change.Attribution);
        return null;
    }

    private static Gate? GateAt(Route? route, int? crossing) =>
        crossing is > 0 && route is not null && crossing.Value <= route.Gates.Count ? route.Gates[crossing.Value - 1] : null;

    internal static Gate[] NextGates(RouteFeature.WatchedRoute route, RouteFeature.RouteNotice? warning = null)
    {
        return RouteFeature.NextCrossings(route, warning).Select((gate, index) =>
        {
            var evidence = gate.Report is { } report ? Evidence(report) :
                warning?.Crossing == index + 1 && warning.CampSide is { } side
                    ? new("likely_camp", null, warning.Place ?? gate.System,
                        warning.CampSystem ?? gate.System, warning.Expires?.AddMinutes(-5), side, Attribution: warning.Attribution)
                    : null;
            return new Gate(gate.System, gate.State, gate.Checked, evidence);
        }).ToArray();

        static GateEvidence Evidence(GateReport report) => new(report.Kind, report.Source, report.Gate, report.System,
            report.At, report.Side, report.Kills, report.SpanMinutes, report.Attribution);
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
