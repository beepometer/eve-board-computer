using System.Text.Json.Nodes;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace EveBoardComputer.Tests.WebUi;

public sealed class WebUiDemoTests
{
    private static readonly JsonNode Demo = WebUiDemo.LoadDemo();

    [Fact]
    public void Demo_CoversThePhoneSnapshot()
    {
        var phone = Demo["phone"]!;
        var states = Demo["phone-states"]!;
        Assert.Equal("Demo Pilot", (string?)phone["Character"]);
        Assert.Equal("Codex", (string?)phone["Route"]!["SetBy"]);
        Assert.Null(phone["Soon"]);
        Assert.Equal("Codex", (string?)phone["Watch"]!["Actor"]);
        Assert.Equal("Scrambled", (string?)states["tackle"]!["Cue"]!["Title"]);
        Assert.Null(states["tackle"]!["Cue"]!["Detail"]);
        var combat = Demo["phone-combat-cues"]!;
        Assert.Equal("Pointed", (string?)combat["pointed"]!["Cue"]!["Title"]);
        Assert.Equal("Under fire", (string?)combat["under-fire"]!["Cue"]!["Title"]);
        Assert.Equal("Hull 8 s", (string?)combat["hull"]!["Cue"]!["Title"]);
        Assert.Equal("Cap 36 s", (string?)combat["cap"]!["Cue"]!["Title"]);
        Assert.Equal(["Hull 28 s", "Cap 36 s"], combat["scrambled-hull"]!["OtherCues"]!.AsArray()
            .Select(cue => (string?)cue!["Title"]));
        Assert.Equal(5, (int?)states["reroute"]!["Cue"]!["ExtraJumps"]);
        Assert.NotNull(states["reroute"]!["RouteControl"]!["StopRouteId"]);
        Assert.Equal(5, (int?)states["reroute"]!["RouteControl"]!["ExtraJumps"]);
        Assert.True((bool?)states["stopped"]!["RouteControl"]!["Stopped"]);
        var blocked = states["camp"]!;
        var gate = blocked["Route"]!["Gates"]![0]!;
        Assert.Equal("NEXT GATE", (string?)blocked["Cue"]!["Detail"]);
        Assert.Equal((string?)gate["System"], (string?)blocked["Cue"]!["Place"]);
        Assert.Equal("camp", (string?)gate["State"]);
        Assert.Equal(7, (int?)gate["Evidence"]!["Kills"]);
    }

    [Fact]
    public void Shots_CoverRouteStatesAndPairing()
    {
        Assert.Equal(["web-docked", "web-position-unknown", "web-flight", "web-muted", "web-undock-no-charges", "web-reroute", "web-reroute-tackle", "web-camp", "web-reported",
            "web-tackle", "web-tackle-gate-kill", "web-alt-tackle", "web-alt-reroute", "web-alt-watch", "web-pointed", "web-scrambled-hull",
            "web-hull", "web-under-fire", "web-cap", "web-reroute-failed", "web-reroute-restored",
            "web-reroute-stopped", "web-event", "web-event-tackle", "web-offline", "web-push-off", "web-push-on", "web-push-blocked", "web-push-retry", "web-push-unavailable", "web-push-install", "web-pair"], WebUiDemo.Shots.Select(s => s.Name));
        Assert.True(WebUiDemo.Width < 500);
    }

    [Fact]
    public async Task DemoAndLiveUseTheSamePhoneEndpoints()
    {
        await using var demo = WebApplication.CreateSlimBuilder().Build();
        await using var live = WebApplication.CreateSlimBuilder().Build();
        WebUiDemo.Map(demo, Demo);
        live.MapPhoneEndpoints(null!);

        string[] paths = ["/api/event/{id:guid}", "/api/route/stop", "/api/status"];
        Assert.Equal(paths, ApiRoutes(live));
        Assert.Equal(paths, ApiRoutes(demo));

        static IEnumerable<string?> ApiRoutes(WebApplication app) => ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText)
            .Where(path => path?.StartsWith("/api/", StringComparison.Ordinal) == true).Order();
    }
}
