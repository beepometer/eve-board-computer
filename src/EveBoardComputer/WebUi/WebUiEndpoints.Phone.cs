using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal sealed record Cue(string Tone, string Title, string? Place = null, string? Source = null,
        DateTime? At = null, int? ExtraJumps = null, string? Detail = null);
    internal sealed record PhoneEvent(string Title, string Text, string? Pilot, string? Place, string? Source, DateTime At);
    internal sealed record Gate(string System, string State, IReadOnlyList<GateReport> Reports);
    internal sealed record Route(string Destination, string State, int? JumpsLeft, IReadOnlyList<Gate> Gates,
        string? Issue, string? SetBy = null);
    internal sealed record PhoneWatchRule(int MaxJumps, string State, string Actor, string Delivery, DateTime ExpiresAt, WatchMatch? LastMatch);
    internal sealed record Timer(string Kind, string Pilot, string? Subject, DateTime? At)
    {
        public string Label => Kind switch
        {
            "training" => "Training ends", "training_paused" => "Training paused", "queue_empty" => "Queue empty",
            "job_due" => "Job ends", "job_ready" => "Job ready", "jobs_ready" => "Jobs ready", "jobs_paused" => "Jobs paused",
            "extractor" => "Extractor expires", "contract_expires" => "Contract expires", "contract_due" => "Courier due",
            "courier_overdue" => "Courier overdue", "war_starts" => "War starts", "war_ends" => "War ends", "war_active" => "War active",
            "order_undercut" => "Order undercut", "order_outbid" => "Order outbid", _ => Kind
        };
    }
    internal sealed record PhoneStatus(bool Active, bool Enabled, DateTime At, long? CharacterId, string? Character,
        string? System, string Position, DateTime? MutedUntil, Cue? Cue, Guid? StopRouteId, Route? Route,
        IReadOnlyList<Timer> Soon, IReadOnlyList<string> WatchRules, IReadOnlyList<PhoneWatchRule> TripWatches);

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
            ? new Route(view.Destination, view.State, view.JumpsLeft, NextGates(view), view.Issue, view.SetBy)
            : null;
        var tripWatches = active && fix.Who is not null ? computer.Feature<AssistantWatches>() : null;
        var rules = tripWatches?.Views(fix.Who!.CharacterId) ?? [];
        var match = computer.AlertsMutedUntil is null ? tripWatches?.CurrentAlert(fix.Who!.CharacterId, phone: true) : null;
        var cue = FlightCue(live, reroute, route, now, match);
        var watchers = computer.Feature<WatchersFeature>();
        return new(active, config.Enabled, now, fix.Who?.CharacterId, fix.Who?.Name,
            fix.SystemName ?? session?.System, position, computer.AlertsMutedUntil, cue, reroute?.Change?.StopRouteId,
            route, Soon(watchers?.Deadlines() ?? [], watchers?.OrderExceptions() ?? [], now),
            WatchRules(config, computer.Receipts?.ContractWatch()),
            rules.Where(rule => rule.State != "proposed")
                .Select(rule => new PhoneWatchRule(rule.MaxJumps, rule.State, rule.Actor, rule.Delivery, rule.ExpiresAt, rule.LastMatch)).ToArray());
    }

    internal static Cue? FlightCue(AlertDelivery? live, RouteFeature.RerouteState? reroute, Route? route, DateTime now, WatchRuleView? match = null)
    {
        if (live is { NextSystem: null } && live.Fresh(now))
            return new(live.Away == AwayAlerts.Tackle ? "danger" : "caution", live.Title, live.Place, live.Source, live.Observed);
        if (live is not null && live.Fresh(now))
            return new("caution", live.Title == "Likely gate camp" ? "Camp ahead" : live.Title, live.Place, live.Source, live.Observed);
        if (reroute?.Warning is { } warning)
            return new("caution", "Camp ahead", warning.Place, Detail: warning.NotRerouted ? RouteFeature.NotRerouted : null);
        if (route?.Gates.FirstOrDefault()?.Reports.FirstOrDefault(FreshCamp) is { } camp)
            return CampCue(camp);
        if (reroute?.Change is { } change)
            return new(change.Title == "Rerouted" ? "reroute" : "caution", change.Title, change.Place,
                change is { ExtraJumps: null, Detail: { } detail } ? $"Board Computer · {detail}" : "Board Computer",
                ExtraJumps: change.ExtraJumps);
        if (match?.LastMatch is { } hit)
            return new("caution", hit.Title, hit.Place, $"{hit.Source} · {match.Actor} watch", hit.EvidenceAt);
        return route?.Gates.Skip(1).SelectMany(gate => gate.Reports).FirstOrDefault(FreshCamp) is { } later ? CampCue(later) : null;

        bool FreshCamp(GateReport report) => (report.Kind is "likely_camp" or "intel_report")
            && report.At is { } at && at >= now.AddMinutes(-5) && at <= now;
        static Cue CampCue(GateReport report) => new("caution", "Camp ahead", $"{report.System} · {report.Gate}", At: report.At);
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
                : reports.Any(report => report.Kind == "gate_kill") ? "kill"
                : reports.Any(report => report is { Kind: "intel_clear", Side: "arrival" })
                    && reports.Any(report => report is { Kind: "intel_clear", Side: "departure" }) ? "clear"
                : "unreported";
            return new Gate(system, state, reports);
        }).ToArray();
    }

    internal static Timer[] Soon(IEnumerable<WatchersFeature.PilotDeadlines> pilots,
        IEnumerable<WatchersFeature.TradingInboxOrder> orders, DateTime now)
    {
        var deadlines = from pilot in pilots
                        from check in pilot.Checks
                        where check.State is "ready" or "partial"
                        from item in check.Items
                        select (When: item.At ?? check.Attempted, Row: new Timer(item.Kind, pilot.Pilot, item.Subject, item.At));
        var exceptions = from order in orders
                         where order.Coverage is "ready" or "partial" && order.RivalPrice is not null
                             && order.BookUntil > now && order.ExpiresAt > now
                             && order.EvidenceAt <= now && order.EvidenceAt > now.AddHours(-1)
                         select (When: order.EvidenceAt.UtcDateTime, Row: new Timer(
                             order.Status == "Outbid" ? "order_outbid" : "order_undercut", order.Pilot, order.Item, null));
        return deadlines.Concat(exceptions).OrderBy(item => item.When).ThenBy(item => item.Row.Pilot)
            .ThenBy(item => item.Row.Kind).ThenBy(item => item.Row.Subject)
            .Select(item => item.Row).Distinct().Take(5).ToArray();
    }

    internal static string[] WatchRules(ComputerConfig config, WriteReceipt? receipt)
        => config is { Enabled: true, Watchers: true, ContractWatch: { Length: > 0 } target }
            && receipt is { Source: WriteSource.Assistant, SettingValue: { } value }
            && target == value
                ? [$"Contract watch · {target} · {WriteReceipt.AssistantActor(receipt.Source, receipt.Actor)}"] : [];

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

    private sealed record RouteStop(long PilotId, Guid RouteId);
}
