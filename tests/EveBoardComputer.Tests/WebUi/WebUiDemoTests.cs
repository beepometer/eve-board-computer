using System.Text.Json.Nodes;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace EveBoardComputer.Tests.WebUi;

public sealed class WebUiDemoTests
{
    private static readonly JsonNode Demo = WebUiDemo.LoadDemo();

    [Fact]
    public void Demo_AnswersTheThreeTabs()
    {
        Assert.Equal("Demo Pilot", (string?)Demo["status"]!["Character"]);
        Assert.Equal("Scram attempt", (string?)Demo["tackle"]!["Delivery"]!["Title"]);
        Assert.NotEmpty(Demo["intel"]!["Route"]!["Reports"]!.AsArray());
        Assert.NotEmpty(Demo["intel"]!["Scans"]!.AsArray());
        Assert.NotEmpty(Demo["inbox"]!["Deadlines"]![1]!["Checks"]![0]!["Items"]!.AsArray());
        Assert.NotEmpty(Demo["inbox"]!["Matches"]![1]!["Items"]!.AsArray());
        Assert.NotNull(Demo["inbox"]!["Fight"]);
    }

    [Fact]
    public void Shots_CoverTheTabsAndPairing()
    {
        Assert.Equal(["web-now", "web-now-mission", "web-reroute-auto", "web-reroute-stopped", "web-reroute-security",
            "web-intel", "web-intel-evidence", "web-intel-off-route", "web-intel-partial", "web-scan-share", "web-scan-prompt", "web-inbox",
            "web-inbox-orders", "web-inbox-matches",
            "web-contract", "web-contract-partial", "web-contract-expired", "web-fight", "web-fight-timeline", "web-fight-partial", "web-fight-killmail",
            "web-gate-alert", "web-muted", "web-notification-event", "web-pair"], WebUiDemo.Shots.Select(s => s.Name));
        Assert.Equal("web-pair", Assert.Single(WebUiDemo.Shots, s => s.Pairing).Name);
        Assert.True(WebUiDemo.Width < 500);
    }

    [Fact]
    public async Task DemoAndLiveUseTheSameReadEndpoints()
    {
        await using var demo = WebApplication.CreateSlimBuilder().Build();
        await using var live = WebApplication.CreateSlimBuilder().Build();
        WebUiDemo.Map(demo, null!, Demo);
        live.MapPhoneEndpoints(null!);

        string[] paths = ["/api/event/{id:guid}", "/api/history", "/api/inbox", "/api/inbox/contracts/{pilotId:long}/{contractId:long}",
            "/api/inbox/fights/{id}", "/api/intel", "/api/status"];
        Assert.Equal(paths, ApiRoutes(live));
        Assert.Equal(paths, ApiRoutes(demo).Where(r => r != "/api/events"));

        static IEnumerable<string?> ApiRoutes(WebApplication app) => ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .Where(path => path?.StartsWith("/api/", StringComparison.Ordinal) == true).Order();
    }
}
