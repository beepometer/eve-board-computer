using System.Text.Json;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    /// <summary>The fight (flight assistant): live state, and the pilot pinning HP or the repairer.</summary>
    internal static WebApplication MapFightEndpoints(this WebApplication app, BoardComputer computer)
    {
        app.MapGet("/api/fight", () => Results.Json(computer.FightSnapshot(), Json));
        app.MapPost("/api/fight/anchor", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var layer = body.TryGetProperty("layer", out var l) ? l.GetString() : null;
            if (!body.TryGetProperty("pct", out var p) || p.ValueKind != JsonValueKind.Number || layer is not ("shield" or "armor" or "hull"))
                return Results.BadRequest(new { error = "layer (shield/armor/hull) and pct (0-100) are required" });
            var f = Math.Clamp(p.GetDouble(), 0, 100) / 100;
            computer.FightAnchor(layer == "shield" ? f : null, layer == "armor" ? f : null, layer == "hull" ? f : null, $"{char.ToUpperInvariant(layer[0])}{layer[1..]} set to {p.GetDouble():0}%");
            return Results.Json(computer.FightSnapshot(), Json);
        });
        app.MapPost("/api/fight/repairer", (RepairerRequest request) =>
        {
            if (request.On is not { } on)
                return Results.BadRequest(new { error = "Set the repairer on or off." });
            computer.FightRepairer(on);
            return Results.Json(computer.FightSnapshot(), Json);
        });
        return app;
    }

    internal sealed record RepairerRequest(bool? On);
}
