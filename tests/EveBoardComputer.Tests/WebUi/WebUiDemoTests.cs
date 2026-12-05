using System.Text.Json.Nodes;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace EveBoardComputer.Tests.WebUi;

public sealed class WebUiDemoTests
{
    private static readonly JsonNode Demo = WebUiDemo.LoadDemo();

    [Fact]
    public void DemoCoversAllSixHeadlinesAndTheREADMEPhoneViews()
    {
        var phone = Demo["phone"]!;
        var states = Demo["phone-states"]!.AsObject();
        string[] titles = ["Camp ahead", "Detour set", "No charges", "Not watching", "Tackled", "Under fire"];
        Assert.Equal(titles, states.Select(pair => (string?)pair.Value?["Cue"]?["Title"])
            .OfType<string>().Distinct().Order(StringComparer.Ordinal));
        Assert.Equal("Demo Pilot", (string?)phone["Character"]);
        Assert.Null(phone["Cue"]);
        Assert.Equal(9, (int?)phone["Route"]!["JumpsLeft"]);
        Assert.NotNull(states["detour-set"]!["RouteControl"]!["StopRouteId"]);
        Assert.True((bool?)states["stopped"]!["RouteControl"]!["Stopped"]);
        Assert.Equal(8, (int?)states["tackled"]!["Cue"]!["HullSeconds"]);
        Assert.Equal(36, (int?)states["tackled"]!["Cue"]!["CapSeconds"]);
        Assert.Equal(7, (int?)Demo["phone-routes"]!["camp"]!["Gates"]![0]!["Evidence"]!["Kills"]);
        foreach (var name in new[] { "route", "camp-ahead", "detour-set", "tackled", "docked" })
        {
            Assert.Contains(WebUiDemo.Shots, shot => shot.Name == "web-" + name);
            Assert.DoesNotContain("Codex", (states[name] ?? phone).ToJsonString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.All(states.Where(pair => pair.Key != "stopped"),
            pair => Assert.Contains(WebUiDemo.Shots, shot => shot.Scenario == pair.Key));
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
