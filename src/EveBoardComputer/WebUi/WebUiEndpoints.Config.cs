using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    /// <summary>Status, the page's settings, speaking and muting.</summary>
    /// <param name="problem">The web server's current start-up problem, shown on the settings page.</param>
    internal static WebApplication MapConfigEndpoints(this WebApplication app, BoardComputer computer, Func<string?> problem)
    {
        app.MapGet("/api/status", () => Results.Json(new
        {
            summary = new { computer.Summary.Active, computer.Summary.Character, computer.Summary.Online, computer.Summary.System, computer.Summary.KillsSeen, computer.Summary.Setup },
            muted = !computer.Config.Voice,
            status = computer.Status()
        }, Json));

        app.MapGet("/api/config", () => Results.Json(ConfigForPage(computer, problem()), Json));
        app.MapPost("/api/config", async (HttpContext http) =>
        {
            var patch = await JsonSerializer.DeserializeAsync<JsonObject>(http.Request.Body) ?? [];
            // Property names as in computer.json; keys the page may not change are ignored
            computer.Settings.Apply(patch, SettingsScope.Web, strict: false);
            return Results.Json(ConfigForPage(computer, problem()), Json);
        });

        app.MapPost("/api/say", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            try
            {
                if (body.TryGetProperty("text", out var t) && t.GetString() is { Length: > 0 } text)
                    computer.Say(text.Length > 300 ? text[..300] : text);
            }
            catch (ToolUserException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            return Results.Ok();
        });
        app.MapPost("/api/mute", async (HttpContext http) =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
            var on = body.TryGetProperty("muted", out var m) && m.GetBoolean();
            computer.Configure(c => c.Voice = !on);
            return Results.Ok(new { muted = on });
        });
        return app;
    }

    private static JsonObject ConfigForPage(BoardComputer computer, string? problem)
    {
        var all = JsonSerializer.SerializeToNode(computer.Config, Json)!.AsObject();
        var node = new JsonObject();
        foreach (var key in WebEditable)
            node[key] = all[key]?.DeepClone();
        node["_web"] = new JsonObject
        {
            ["push"] = string.IsNullOrEmpty(computer.Config.PushUrl) ? "not set" : "set (change it in the board computer window)",
            ["hue"] = string.IsNullOrEmpty(computer.Config.HueKey) ? "not paired" : "paired",
            ["addresses"] = new JsonArray(WebUiServer.Addresses(computer.Config.WebUiPort).Select(a => (JsonNode)new JsonObject { ["url"] = a.Url, ["kind"] = a.Kind }).ToArray()),
            ["voices"] = JsonSerializer.SerializeToNode(computer.WindowsVoiceNames()),
            ["modes"] = JsonSerializer.SerializeToNode(EventRule.Modes),
            ["events"] = new JsonArray(EventRule.Kinds.Select(k => (JsonNode)new JsonObject
            {
                ["kind"] = k.Kind, ["label"] = k.Label, ["mode"] = EventRule.ModeOf(computer.Config.Events.GetValueOrDefault(k.Kind))
            }).ToArray()),
            ["problem"] = problem
        };
        return node;
    }

    /// <summary>What the web page may change (see <see cref="SettingsStore.WebKeys"/>).</summary>
    internal static readonly string[] WebEditable = SettingsStore.WebKeys.Where(k => !k.StartsWith('_')).ToArray();

    /// <summary>The page's rules on a plain settings object (the same path as POST /api/config, without saving).</summary>
    internal static void ApplyTo(ComputerConfig c, JsonObject patch)
    {
        SettingsStore.ApplyPatch(c, patch, SettingsScope.Web);
        SettingsStore.Normalize(c);
    }
}
