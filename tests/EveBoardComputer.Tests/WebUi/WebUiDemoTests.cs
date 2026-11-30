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
        Assert.Equal(5, phone["Soon"]!.AsArray().Count);
        Assert.Empty(phone["WatchRules"]!.AsArray());
        Assert.Equal("Scram attempt", (string?)states["tackle"]!["Cue"]!["Title"]);
        Assert.Equal(5, (int?)states["reroute"]!["Cue"]!["ExtraJumps"]);
        Assert.NotNull(states["reroute"]!["StopRouteId"]);
        Assert.Null(states["stopped"]!["StopRouteId"]);
        Assert.Equal("camp", (string?)states["camp"]!["Route"]!["Gates"]![0]!["State"]);
        var blocked = states["reroute-evidence"]!;
        Assert.Equal("Not rerouted", (string?)blocked["Cue"]!["Detail"]);
        Assert.Equal("camp", (string?)blocked["Route"]!["Gates"]![1]!["State"]);
    }

    [Fact]
    public void Shots_CoverFlightEvidenceAndPairing()
    {
        Assert.Equal(["web-docked", "web-flight", "web-assistant-watch-armed", "web-assistant-watch-match",
            "web-route-unattributed", "web-tackle", "web-contact", "web-camp", "web-gate-evidence",
            "web-gate-unreported", "web-reroute-evidence", "web-reroute", "web-reroute-stopped", "web-gate-after-reroute", "web-event",
            "web-off-route", "web-offline", "web-pair"],
            WebUiDemo.Shots.Select(s => s.Name));
        Assert.True(WebUiDemo.Width < 500);
    }

    [Fact]
    public async Task DemoAndLiveUseTheSamePhoneEndpoints()
    {
        await using var demo = WebApplication.CreateSlimBuilder().Build();
        await using var live = WebApplication.CreateSlimBuilder().Build();
        WebUiDemo.Map(demo, null!, Demo);
        live.MapPhoneEndpoints(null!);

        string[] paths = ["/api/event/{id:guid}", "/api/route/stop", "/api/status"];
        Assert.Equal(paths, ApiRoutes(live));
        Assert.Equal(paths, ApiRoutes(demo));

        static IEnumerable<string?> ApiRoutes(WebApplication app) => ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText)
            .Where(path => path?.StartsWith("/api/", StringComparison.Ordinal) == true).Order();
    }
}
