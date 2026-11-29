using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    /// <summary>The MCP tools the page may run (<see cref="ToolInvoker"/>), at most a few at a time.</summary>
    internal static WebApplication MapToolEndpoints(this WebApplication app, ToolInvoker tools, SemaphoreSlim gate)
    {
        app.MapGet("/api/tools", () => Results.Json(tools.Tools.Values.Select(t => new { t.Name, t.Description, t.Action, t.Params }), Json));
        app.MapPost("/api/tool/{name}", async (string name, HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var args = body.TryGetProperty("args", out var a) ? a : default;
            var confirmed = body.TryGetProperty("confirm", out var cf) && cf.ValueKind == JsonValueKind.True;
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(30), http.RequestAborted))
                return Results.Json(new { error = "busy: other tool calls are still running" }, statusCode: 429);
            try
            {
                return await RunWebToolAsync(tools, name, args, confirmed, http.RequestAborted);
            }
            finally
            {
                gate.Release();
            }
        });
        return app;
    }

    internal static async Task<IResult> RunWebToolAsync(ToolInvoker tools, string name, JsonElement args, bool confirmed, CancellationToken ct)
    {
        try
        {
            var (text, failed) = await tools.InvokeAsync(name, args, confirmed, ct);
            return failed
                ? Results.BadRequest(new { error = text })
                : Results.Text(text, text.StartsWith('{') || text.StartsWith('[') ? "application/json" : "text/plain");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
}
