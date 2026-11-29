using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    /// <summary>Status and the page's settings.</summary>
    /// <param name="problem">The web server's current start-up problem, shown on the settings page.</param>
    internal static WebApplication MapConfigEndpoints(this WebApplication app, BoardComputer computer, Func<string?> problem)
    {
        app.MapGet("/api/status", () => Results.Json(StatusForPage(computer), Json));

        app.MapGet("/api/config", () => Results.Json(ConfigForPage(computer, problem()), Json));
        app.MapPost("/api/config", async (HttpContext http) =>
        {
            var patch = await JsonSerializer.DeserializeAsync<JsonObject>(http.Request.Body) ?? [];
            // Property names as in computer.json; keys the page may not change are ignored
            computer.Settings.Apply(patch, SettingsScope.Web, strict: false);
            return Results.Json(ConfigForPage(computer, problem()), Json);
        });

        return app;
    }

    internal static object StatusForPage(BoardComputer computer)
    {
        var s = computer.Summary;
        return new { s.Active, s.Character, s.Online, s.System, s.Setup, computer.Config.Enabled };
    }

    private static JsonObject ConfigForPage(BoardComputer computer, string? problem)
    {
        var all = JsonSerializer.SerializeToNode(computer.Config, Json)!.AsObject();
        var node = new JsonObject();
        foreach (var key in WebEditable)
            node[key] = all[key]?.DeepClone();
        node["_web"] = new JsonObject
        {
            ["push"] = string.IsNullOrEmpty(computer.Config.PushUrl) ? "Off" : "On",
            ["addresses"] = new JsonArray(WebUiServer.Addresses(computer.Config.WebUiPort).Select(a => (JsonNode)new JsonObject { ["url"] = a.Url, ["kind"] = a.Kind }).ToArray()),
            ["modes"] = JsonSerializer.SerializeToNode(EventRule.Modes.Where(m => m != "silent")),
            ["events"] = new JsonArray(EventRule.Kinds.Where(k => k.Kind != "instructor").Select(k => (JsonNode)new JsonObject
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
