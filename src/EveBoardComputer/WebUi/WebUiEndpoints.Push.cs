using System.Text.Json;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static void MapPushEndpoints(this WebApplication app, SettingsStore settings)
    {
        app.MapGet("/api/push/key", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            using var key = WebPush.SigningKey(settings);
            return Results.Ok(new { key = WebPush.PublicKey(key), endpoint = WebUiAccess.PushEndpoint(SessionSecret(http)) });
        });
        app.MapPost("/api/push/subscribe", async (HttpContext http) =>
        {
            var push = await JsonSerializer.DeserializeAsync<PushSubscription>(http.Request.Body, JsonSerializerOptions.Web, http.RequestAborted);
            if (push?.Valid() != true) return Results.BadRequest();
            return Save(http, push);
        });
        app.MapPost("/api/push/unsubscribe", (HttpContext http) => Save(http, null));

        static IResult Save(HttpContext http, PushSubscription? push)
            => WebUiAccess.SetPush(SessionSecret(http), push) ? Results.Ok(new { ok = true }) : Results.Unauthorized();
    }
}
