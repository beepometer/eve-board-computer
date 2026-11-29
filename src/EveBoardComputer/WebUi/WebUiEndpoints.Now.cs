using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static object StatusForPage(BoardComputer computer) => computer.ForCharacter(null, fix =>
    {
        var summary = computer.Summary;
        var config = computer.Config;
        var now = computer.UtcNow;
        var (cue, mission) = computer.Fight.Live(now);
        var session = fix.Who is null ? null : computer.Session;
        var coverage = !config.Enabled ? "paused"
            : !config.CombatAlerts ? "off"
            : session is null ? "unavailable" : "monitoring";
        return new
        {
            summary.Active, summary.Character, summary.Online, summary.System, config.Enabled, At = now,
            Combat = coverage,
            Cue = summary.Active && config.Enabled && config.CombatAlerts && fix.Who is not null
                && session?.State != PilotSession.Where.Docked
                && (summary.Online || session?.InCombat(now) == true) ? cue : null,
            Mission = config.Enabled ? mission : null,
            Gate = computer.Feature<RouteFeature>()?.PhoneNextGate()
        };
    });

    internal static void MapPhoneEndpoints(this WebApplication app, BoardComputer computer)
    {
        app.MapGet("/api/status", () => Results.Json(StatusForPage(computer), Json));
        app.MapGet("/api/intel", () => Results.Json(IntelForPage(computer), Json));
        app.MapGet("/api/inbox", () => Results.Json(InboxForPage(computer), Json));
        app.MapGet("/api/history", () => Results.Json(computer.Recent(100), Json));
    }
}
