using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static object StatusForPage(BoardComputer computer) => computer.ForCharacter(null, fix => StatusForPage(computer, fix));

    private static object StatusForPage(BoardComputer computer, PilotFix fix)
    {
        var summary = computer.Summary;
        var config = computer.Config;
        var now = computer.UtcNow;
        var mission = computer.FlightMission(fix);
        var session = fix.Who is null ? null : computer.Session;
        var coverage = !config.Enabled ? "paused"
            : !config.CombatAlerts ? "off"
            : session is null ? "unavailable" : "monitoring";
        return new
        {
            summary.Active, CharacterId = fix.Who?.CharacterId, Character = fix.Who?.Name, fix.Online,
            System = fix.SystemName, config.Enabled, At = now,
            Combat = coverage,
            Cue = summary.Active ? computer.LiveAlert : null,
            MutedUntil = computer.AlertsMutedUntil,
            ScanRevision = computer.Scans.Revision(ScanMemory.Scope.For(fix)),
            Mission = mission is null ? null : new { mission.Title, mission.Next },
            Gate = computer.Feature<RouteFeature>()?.PhoneNextGate(fix),
            Reroute = summary.Active ? computer.Feature<RouteFeature>()?.RerouteView(fix) : null
        };
    }

    internal static void MapPhoneEndpoints(this WebApplication app, BoardComputer computer)
    {
        app.MapGet("/api/status", (long? characterId) => Scoped(computer, characterId, fix => StatusForPage(computer, fix)));
        app.MapGet("/api/intel", (long? characterId) => Scoped(computer, characterId, fix => IntelForPage(computer, fix)));
        app.MapGet("/api/inbox", (long? characterId) => Scoped(computer, characterId, fix => InboxForPage(computer, fix)));
        app.MapGet("/api/history", (long? characterId) => Scoped(computer, characterId, fix => computer.Recent(AlertJournal.Keep)
            .Where(a => a.CharacterId == fix.Who?.CharacterId).TakeLast(100).ToList()));
        app.MapPost("/api/route/stop", IResult (RouteStop stop) =>
        {
            if (stop.PilotId <= 0 || stop.RouteId == Guid.Empty) return Results.BadRequest();
            if (!computer.Summary.Active || computer.Feature<RouteFeature>() is not { } route) return Results.Conflict();
            try
            {
                return Results.Json(route.StopReroute(stop.PilotId, stop.RouteId), Json);
            }
            catch (InvalidOperationException) { return Results.Conflict(); }
        });
        app.MapGet("/api/event/{id:guid}", (Guid id) =>
            computer.Journal.Find(id) is { } alert ? Results.Json(alert, Json) : Results.NotFound());
        app.MapContractDetails(computer);
        app.MapFightDetails(computer);
    }

    private sealed record RouteStop(long PilotId, Guid RouteId);

    private static IResult Scoped(BoardComputer computer, long? characterId, Func<PilotFix, object> read)
    {
        if (characterId <= 0) return Results.BadRequest();
        try { return computer.ForCharacter(characterId, fix => Results.Json(read(fix), Json)); }
        catch (EngineCharacterMismatchException) { return Results.Conflict(); }
    }
}
