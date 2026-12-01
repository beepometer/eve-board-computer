using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal sealed record Cue(string Tone, string Title, string? Place = null, string? Source = null,
        int? ExtraJumps = null, string? Detail = null, int? Crossing = null, int? HullSeconds = null,
        bool Webbed = false, bool Neuted = false, string? Pilot = null, long? PilotId = null, DateTime? At = null);
    internal sealed record PhoneEvent(string Title, string Text, string? Pilot, string? Place, string? Source, DateTime At);
    internal sealed record GateEvidence(string Kind, string? Source, string Gate, string System, DateTime? At,
        string Side, int? Kills = null, int? SpanMinutes = null);
    internal sealed record Gate(string System, string State, bool Checked = false, GateEvidence? Evidence = null)
    {
        public string DisplayState => State == "unreported" && Checked ? "clear" : State;
    }
    internal sealed record Route(string Destination, string State, int? JumpsLeft, IReadOnlyList<Gate> Gates,
        int Passed = 0, string? SetBy = null, int? WatchCrossing = null, bool WatchOnly = false, string? Issue = null);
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
                watched.WatchCrossing, view.WatchOnly, view.Issue)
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
        if (FlightCue(computer.CombatPressure(followed), reroute, route) is { } primary)
            cues.Add(primary);

        if (computer.LiveAlert is { RuleId: GameLogFeature.UndockChargeWarning, Delivery: { } undock }
            && undock.PilotId == followed.Who?.CharacterId)
            cues.Add(new("fit-warning", undock.Title));

        AddWatchCue(match, followed: true);
        var watches = computer.AlertsMutedUntil is null ? computer.Feature<AssistantWatches>() : null;
        foreach (var fix in others)
        {
            if (fix.Who is not { } pilot) continue;
            if (FlightCue(computer.CombatPressure(fix), null, null) is { } combat)
                cues.Add(combat with { Pilot = pilot.Name, PilotId = pilot.CharacterId });
            if (routes?.RerouteView(fix) is { Change: not null } state
                && FlightCue(null, state with { Warning = null }, null) is { } change)
                cues.Add(change with { Pilot = pilot.Name, PilotId = pilot.CharacterId });
            AddWatchCue(watches?.CurrentAlert(pilot.CharacterId, phone: true), followed: false);
        }

        // Keep the followed pilot first among equally urgent cues.
        return cues.OrderByDescending(cue => cue.Tone switch
        {
            "scram" => 4, "point" => 3, "fire" => 2, "reroute" => 1, _ => 0
        }).ToArray();

        void AddWatchCue(WatchRuleView? watch, bool followed)
        {
            if (watch?.LastMatch is not { } hit) return;
            cues.Add(new("watch-warning", hit.Title, hit.Place, hit.Source, Crossing: hit.Jumps,
                Pilot: followed ? null : watch.Pilot, PilotId: followed ? null : watch.PilotId, At: hit.EvidenceAt));
        }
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
            var failureCrossing = GateAt(route, failure.Crossing) is { State: "camp" } gate && gate.System == failure.CampSystem
                ? failure.Crossing : null;
            return new("waypoint-warning", failure.Detail ?? RouteFeature.NotRerouted, failure.Place,
                Detail: failure.Reason, Crossing: failureCrossing);
        }
        if (reroute?.Warning is { Crossing: { } crossing, Reason: { } reason }
            && GateAt(route, crossing) is { State: "camp" } warnedGate)
            return new("warning", RouteFeature.NotRerouted, warnedGate.System, Detail: reason, Crossing: crossing);
        if (reroute?.Change is { Title: "Rerouted" } change)
            return new("reroute", change.Title, change.CampSystem, ExtraJumps: change.ExtraJumps,
                Detail: change.Crossing is { } avoided ? $"{avoided} ahead" : null);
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
                return new Gate(system, "camp", Evidence: Evidence(camp));
            if (warning?.Crossing == index + 1 && warning.CampSide is { } side)
                return new Gate(system, "camp", Evidence: new("likely_camp", null, warning.Place ?? system,
                    warning.CampSystem ?? system, warning.Expires?.AddMinutes(-5), side));
            if (reports.Where(report => report.Kind == "gate_kill").MaxBy(report => report.At) is { } kill)
                return new Gate(system, "kill", Evidence: Evidence(kill));
            var clear = reports.Any(report => report is { Kind: "intel_clear", Side: "arrival" })
                && reports.Any(report => report is { Kind: "intel_clear", Side: "departure" });
            return new Gate(system, clear ? "clear" : "unreported", checkedGate || clear);
        }).ToArray();

        static GateEvidence Evidence(GateReport report) => new(report.Kind, report.Source, report.Gate, report.System,
            report.At, report.Side, report.Kills, report.SpanMinutes);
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
