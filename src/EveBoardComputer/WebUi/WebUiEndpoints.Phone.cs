using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal sealed record Cue(string Tone, string Title, string? Place = null, string? Source = null,
        DateTime? At = null, int? ExtraJumps = null);
    internal sealed record Gate(string System, string State, IReadOnlyList<GateReport> Reports);
    internal sealed record Route(string Destination, string State, int? JumpsLeft, IReadOnlyList<Gate> Gates,
        KillfeedFeature.CoverageStatus? Feed, string? Issue, string? SetBy = null);
    internal sealed record Timer(string Kind, string Pilot, string? Subject, DateTime? At);
    internal sealed record PhoneStatus(bool Active, bool Enabled, DateTime At, long? CharacterId, string? Character,
        string? System, string Position, DateTime? MutedUntil, Cue? Cue, Guid? StopRouteId, Route? Route,
        IReadOnlyList<Timer> Soon, IReadOnlyList<string> WatchRules);

    internal static PhoneStatus StatusForPage(BoardComputer computer) =>
        computer.ForCharacter(null, fix => StatusForPage(computer, fix));

    private static PhoneStatus StatusForPage(BoardComputer computer, PilotFix fix)
    {
        var now = computer.UtcNow;
        var active = computer.Summary.Active;
        var config = computer.Config;
        var session = fix.Who is null ? null : computer.Session;
        var ownPosition = session is { State: not PilotSession.Where.Unknown }
            && (session.System is null || fix.SystemName is null || session.System == fix.SystemName)
            && (fix.Docked is null || now - session.LastLine <= TimeSpan.FromSeconds(30))
            ? session.State == PilotSession.Where.Docked : fix.Docked;
        var position = fix.Who is null ? "no_pilot" : !fix.Online ? "offline" : ownPosition switch
        {
            true => "docked",
            false => "space",
            _ => "unknown"
        };

        var watched = computer.Feature<RouteFeature>()?.PhoneRoute(fix);
        var reroute = active ? watched?.Reroute : null;
        var live = active && computer.AlertsMutedUntil is null ? computer.LiveAlert?.Delivery : null;
        var route = watched?.View is { State: not "arrived" } view
            ? new Route(view.Destination, view.State, view.JumpsLeft, NextGates(view), watched.Feed, view.Issue, watched.SetBy)
            : null;
        var cue = FlightCue(live, reroute, route, now);
        var rules = new List<string>();
        if (active && route?.State == "watching")
        {
            if (config.Events.GetValueOrDefault("intel")?.Enabled != false) rules.Add("Camp ahead");
            if (watched?.AutoReroute == true) rules.Add("Auto reroute");
        }
        if (active && position == "space" && session is not null && config is { Enabled: true, CombatAlerts: true }
            && config.Events.GetValueOrDefault("combat")?.Enabled != false)
            rules.Add("Tackle");

        return new(active, config.Enabled, now, fix.Who?.CharacterId, fix.Who?.Name,
            fix.SystemName ?? session?.System, position, computer.AlertsMutedUntil, cue, reroute?.Change?.StopRouteId,
            route, Soon(computer.Feature<WatchersFeature>()?.Deadlines() ?? []), rules);
    }

    private static Cue? FlightCue(AlertDelivery? live, RouteFeature.RerouteState? reroute, Route? route, DateTime now)
    {
        if (live is { NextSystem: null } && live.Fresh(now))
            return new(live.Away == AwayAlerts.Tackle ? "danger" : "caution", live.Title, live.Place, live.Source, live.Observed);
        if (reroute?.Change is { } change)
            return new(change.Title == "Rerouted" ? "reroute" : "caution", change.Title, change.Place,
                change.ExtraJumps is null ? change.Detail : null, ExtraJumps: change.ExtraJumps);
        if (live is not null && live.Fresh(now))
            return new("caution", live.Title == "Likely gate camp" ? "Camp ahead" : live.Title, live.Place, At: live.Observed);
        if (reroute?.Warning is { } warning)
            return new("caution", "Camp ahead", warning.Place);
        var camp = route?.Gates.SelectMany(gate => gate.Reports).FirstOrDefault(report =>
            (report.Kind is "likely_camp" or "intel_report") && report.At is { } at && at >= now.AddMinutes(-5) && at <= now);
        return camp is null ? null : new("caution", "Camp ahead", $"{camp.System} · {camp.Gate}", At: camp.At);
    }

    internal static Gate[] NextGates(RouteFeature.WatchedRoute route)
    {
        return route.Ahead.Take(2).Select((system, index) =>
        {
            var jump = index + 1;
            // A crossing has two sides. Departure from the current system is part of jump one.
            var reports = route.Reports.Where(report => report.Kind != "crossing" &&
                (report.Side == "arrival" && report.Jumps == jump || report.Side == "departure" && report.Jumps == jump - 1))
                .OrderByDescending(report => report.At).ToArray();
            var state = reports.Any(report => report.Kind is "likely_camp" or "possible_camp" or "intel_report") ? "camp"
                : reports.Any(report => report.Kind == "gate_kill") ? "gap"
                : reports.Any(report => report is { Kind: "intel_clear", Side: "arrival" })
                    && reports.Any(report => report is { Kind: "intel_clear", Side: "departure" }) ? "clear"
                : "gap";
            return new Gate(system, state, reports);
        }).ToArray();
    }

    internal static Timer[] Soon(IEnumerable<WatchersFeature.PilotDeadlines> pilots) =>
        (from pilot in pilots
         from check in pilot.Checks
         where check.State is "ready" or "partial"
         from item in check.Items
         orderby item.At ?? check.Attempted, pilot.Pilot, item.Kind, item.Subject
         select new Timer(item.Kind, pilot.Pilot, item.Subject, item.At)).Distinct().Take(5).ToArray();

    internal static void MapPhoneEndpoints(this WebApplication app, BoardComputer computer)
    {
        app.MapGet("/api/status", IResult (long? characterId) =>
        {
            if (characterId <= 0) return Results.BadRequest();
            try { return computer.ForCharacter(characterId, fix => Results.Json(StatusForPage(computer, fix), Json)); }
            catch (EngineCharacterMismatchException) { return Results.Conflict(); }
        });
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

    private sealed record RouteStop(long PilotId, Guid RouteId);
}
