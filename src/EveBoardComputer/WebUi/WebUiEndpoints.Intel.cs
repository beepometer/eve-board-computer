using System.Text.Json;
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
        app.MapPost("/api/mission", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            string? S(string k) => body.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (S("name") is not { Length: > 0 } name)
            {
                await missions.ClearAsync(http.RequestAborted);
                return Results.Json(new { cleared = true }, Json);
            }
            var level = body.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.Number ? lv.GetInt32() : 0;
            try
            {
                var result = await missions.ArmAsync(name, level, S("faction"), null, http.RequestAborted);
                return Results.Text(JsonSerializer.Serialize(result.Analysis, Tools.ToolRunner.OutputOptions), "application/json");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
        return app;
    }
}
