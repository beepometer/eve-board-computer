using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    /// <summary>Recent alerts, the threat picture, and arming a mission plan.</summary>
    internal static WebApplication MapIntelEndpoints(this WebApplication app, BoardComputer computer, MissionService missions)
    {
        app.MapGet("/api/alerts", (int? count) => Results.Json(computer.Recent(Math.Clamp(count ?? 100, 1, 500)), Json));

        app.MapGet("/api/threats", () => Results.Json(computer.ThreatSnapshot(), Json));

        // The same planning and arming as Claude's eve_mission_plan
        app.MapPost("/api/mission", (MissionRequest request, CancellationToken ct) => TrackMissionAsync(request, missions, ct));
        app.MapPost("/api/mission/clear", async (CancellationToken ct) => await missions.ClearAsync(ct)
            ? Results.NoContent()
            : Results.BadRequest(new { error = "Could not clear mission tracking." }));
        return app;
    }

    internal sealed record MissionRequest(string? Name, int Level, string? Faction);

    internal static async Task<IResult> TrackMissionAsync(MissionRequest request, MissionService missions, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.BadRequest(new { error = "Enter a mission name." });
        try
        {
            var result = await missions.ArmAsync(request.Name.Trim(), request.Level, request.Faction, null, ct);
            return result.Armed switch
            {
                true => Results.Json(result.Analysis, Tools.ToolRunner.OutputOptions),
                false => Results.BadRequest(new { error = $"Could not track mission: {result.Problem}" }),
                null => Results.Json(new { error = result.Problem }, statusCode: StatusCodes.Status503ServiceUnavailable)
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
}
