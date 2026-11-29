using System.Text.Json;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    /// <summary>The Trust page (flight assistant phase E): calibration, debriefs, loss autopsies, proposals to accept.</summary>
    internal static WebApplication MapTrustEndpoints(this WebApplication app, BoardComputer computer, TrustFeature trust)
    {
        app.MapGet("/api/trust", (int? count) => Results.Json(trust.Snapshot("all", count ?? 10), Json));
        app.MapPost("/api/trust/proposal", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var id = body.TryGetProperty("id", out var i) ? i.GetString() : null;
            var accept = body.TryGetProperty("accept", out var a) && a.ValueKind == JsonValueKind.True;
            if (string.IsNullOrWhiteSpace(id))
                return Results.BadRequest(new { error = "id is required" });
            try
            {
                if (accept) trust.Accept(id, computer.Settings, SettingsScope.Web);
                else trust.Dismiss(id);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            return Results.Json(trust.Snapshot("all"), Json);
        });
        return app;
    }
}
