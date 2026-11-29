using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    /// <summary>Run the tools used by the dedicated web pages, with a separate contract action.</summary>
    internal static WebApplication MapToolEndpoints(this WebApplication app, ToolInvoker tools, SemaphoreSlim gate)
    {
        app.MapPost("/api/tool/{name}", async (string name, HttpContext http) =>
        {
            if (name == ToolInvoker.OpenWindow)
                return Results.NotFound();
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            if (body.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "Expected a JSON object." });
            return await RunLimitedAsync(name, body.TryGetProperty("args", out var args) ? args : default, false, http.RequestAborted);
        });
        app.MapPost("/api/contracts/{id:long}/open", (long id, OpenContractRequest request, CancellationToken ct) =>
            id <= 0 ? Task.FromResult(Results.BadRequest(new { error = "Invalid contract ID." }))
                : RunLimitedAsync(ToolInvoker.OpenWindow, JsonSerializer.SerializeToElement(new { window = "contract", target = id }), request.Confirm, ct));
        return app;

        async Task<IResult> RunLimitedAsync(string name, JsonElement args, bool confirmed, CancellationToken ct)
        {
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(30), ct))
                return Results.Json(new { error = "Other requests are still running. Try again." }, statusCode: 429);
            try
            {
                return await RunWebToolAsync(tools, name, args, confirmed, ct);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    internal sealed record OpenContractRequest(bool Confirm);

    internal static async Task<IResult> RunWebToolAsync(ToolInvoker tools, string name, JsonElement args, bool confirmed, CancellationToken ct)
    {
        try
        {
            var (text, failed) = await tools.InvokeAsync(name, args, confirmed, ct);
            return failed
                ? Results.BadRequest(new { error = text })
                : Results.Text(text, text.StartsWith('{') || text.StartsWith('[') ? "application/json" : "text/plain",
                    statusCode: StatusCodes.Status200OK);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
}
