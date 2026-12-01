using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal sealed record Cue(string Tone, string Title, string? Place = null, string? Source = null,
        int? ExtraJumps = null, string? Detail = null, int? Crossing = null, int? HullSeconds = null,
        bool Webbed = false, bool Neuted = false, string? Pilot = null, long? PilotId = null, Guid? StopRouteId = null);
    internal sealed record PhoneEvent(string Title, string Text, string? Pilot, string? Place, string? Source, DateTime At);
    internal sealed record CampEvidence(int? Kills, int? SpanMinutes, DateTime? At, string Side);
    internal sealed record Gate(string System, string State, bool Checked = false, CampEvidence? Camp = null)
    {
        public string DisplayState => State == "unreported" && Checked ? "clear" : State;
    }
    internal sealed record Route(string Destination, string State, int? JumpsLeft, IReadOnlyList<Gate> Gates,
        int Passed = 0, string? SetBy = null, int? WatchCrossing = null);
    internal sealed record PhoneWatchRule(int MaxJumps, string Actor);
    internal sealed record PhoneStatus(bool Active, bool Enabled, DateTime At, long? CharacterId, string? Character,
        string? System, string Position, Cue? Cue, Guid? StopRouteId, Route? Route, PhoneWatchRule? Watch,
        IReadOnlyList<Cue>? OtherCues = null, DateTime? MutedUntil = null);

    internal static PhoneStatus StatusForPage(BoardComputer computer) =>
        computer.ForCharacter(null, fix => StatusForPage(computer, fix));

    private static PhoneStatus StatusForPage(BoardComputer computer, PilotFix fix)
    {
        var now = computer.UtcNow;
        var active = computer.Summary.Active;
        var config = computer.Config;
        var session = fix.Who is null ? null : computer.SessionFor(fix.Who.CharacterId);
        var position = fix.Who is null ? "no_pilot" : !fix.Online ? "offline" : fix.Docked switch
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
            ? new Route(view.Destination, view.State, view.JumpsLeft, NextGates(view, warning), view.Passed, view.SetBy, watched.WatchCrossing)
            : null;
        var cues = active ? PilotCues(computer, fix, route, reroute, routes) : [];
        var cue = cues.FirstOrDefault();
        return new(active, config.Enabled, now, fix.Who?.CharacterId, fix.Who?.Name,
            fix.SystemName ?? session?.System, position, cue, cue?.StopRouteId, route,
            watch is null ? null : new(watch.MaxJumps, watch.Actor), cues.Length > 1 ? cues[1..] : null, mutedUntil);
    }

    internal static Cue[] PilotCues(BoardComputer computer, PilotFix followed, Route? route,
        RouteFeature.RerouteState? reroute, RouteFeature? routes)
    {
        var cues = new List<Cue>();
        if (FlightCue(computer.CombatPressure(followed), reroute, route) is { } primary)
            cues.Add(primary);

        if (computer.LiveAlert is { RuleId: GameLogFeature.UndockChargeWarning, Delivery: { } undock }
            && undock.PilotId == followed.Who?.CharacterId)
            cues.Add(new("fit-warning", undock.Title));

        foreach (var fix in computer.PilotFixes())
        {
            if (fix.Who is not { } pilot || pilot.CharacterId == followed.Who?.CharacterId) continue;
            if (FlightCue(computer.CombatPressure(fix), null, null) is { } combat)
                cues.Add(combat with { Pilot = pilot.Name, PilotId = pilot.CharacterId });
            if (routes?.RerouteView(fix) is { Change: not null } state
                && FlightCue(null, state with { Warning = null }, null) is { } change)
                cues.Add(change with { Pilot = pilot.Name, PilotId = pilot.CharacterId });
        }

        // Keep the followed pilot first among equally urgent cues.
        return cues.OrderByDescending(cue => cue.Tone switch
        {
            "scram" => 4, "point" => 3, "fire" => 2, "reroute" => 1, _ => 0
        }).ToArray();
    }

    internal static Cue? FlightCue(FightState.PlayerPressure? pressure, RouteFeature.RerouteState? reroute, Route? route)
    {
        if (pressure is not null)
        {
            var source = pressure.Hull is { } hull ? $"{pressure.Attacker} · {hull}" : pressure.Attacker;
            return new(pressure.Kind, FightState.CueTitle(pressure.Kind), Source: source, HullSeconds: pressure.HullSeconds,
                Webbed: pressure.Webbed, Neuted: pressure.Neuted);
        }
        if (reroute?.Change is { Title: "Reroute failed" } failure)
        {
            var place = GateAt(route, failure.Crossing) is { State: "camp" } failedGate && failedGate.System == failure.CampSystem
                ? failedGate.System : null;
            return new("warning", failure.Title, place, Detail: failure.Reason, Crossing: place is not null ? failure.Crossing : null);
        }
        if (reroute?.Warning is { Crossing: { } crossing, Reason: { } reason }
            && GateAt(route, crossing) is { State: "camp" } warnedGate)
            return new("warning", RouteFeature.NotRerouted, warnedGate.System, Detail: reason, Crossing: crossing);
        if (reroute?.Change is { Title: "Rerouted" } change)
            return new("reroute", change.Title, change.CampSystem, ExtraJumps: change.ExtraJumps,
                Detail: change.Crossing is { } avoided ? $"{avoided} ahead" : null, StopRouteId: change.StopRouteId);
        return null;
    }

    private static Gate? GateAt(Route? route, int? crossing) =>
        crossing is > 0 && route is not null && crossing.Value <= route.Gates.Count ? route.Gates[crossing.Value - 1] : null;

    internal static Gate[] NextGates(RouteFeature.WatchedRoute route, RouteFeature.RouteNotice? warning = null)
    {
        // A departure report at the current system belongs to crossing one.
        var byCrossing = route.Reports.Where(report => report.Kind != "crossing")
            .ToLookup(report => report.Jumps + (report.Side == "departure" ? 1 : 0));
        return route.Ahead.Select((system, index) =>
        {
            var reports = byCrossing[index + 1];
            var camp = reports.Where(report => report.Kind is "likely_camp" or "possible_camp" or "intel_report")
                .OrderByDescending(report => warning?.Crossing == index + 1 && report.Side == warning.CampSide)
                .ThenByDescending(report => report.Kind == "likely_camp")
                .ThenByDescending(report => report.At).FirstOrDefault();
            var checkedGate = index < route.Checked.Length && route.Checked[index];
            if (camp is not null)
                return new Gate(system, "camp", Camp: new(camp.Kills, camp.SpanMinutes, camp.At, camp.Side));
            if (warning?.Crossing == index + 1 && warning.CampSide is { } side)
                return new Gate(system, "camp", Camp: new(null, null, warning.Expires?.AddMinutes(-5), side));
            if (reports.Any(report => report.Kind == "gate_kill"))
                return new Gate(system, "kill");
            var clear = reports.Any(report => report is { Kind: "intel_clear", Side: "arrival" })
                && reports.Any(report => report is { Kind: "intel_clear", Side: "departure" });
            return new Gate(system, clear ? "clear" : "unreported", checkedGate || clear);
        }).ToArray();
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
