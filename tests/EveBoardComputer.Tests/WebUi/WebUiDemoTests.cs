using System.Text.Json.Nodes;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace EveBoardComputer.Tests.WebUi;

/// <summary>The sample data behind the README's phone screenshots (--render-web, #34).</summary>
public sealed class WebUiDemoTests
{
    private static readonly JsonNode Demo = WebUiDemo.LoadDemo();

    [Fact]
    public void Demo_AnswersWhatThePhotographedPagesRead()
    {
        // Fight screen, threats, mission plan and contract deals: the fields app.js draws
        Assert.Equal("tackled", (string?)Demo["fight"]!["verdict"]);
        Assert.NotEmpty(Demo["fight"]!["attackers"]!.AsArray());
        Assert.NotNull(Demo["fight"]!["hp"]!["armor"]!["mid"]);
        Assert.NotNull(Demo["fight"]!["mission"]!["title"]);
        Assert.NotNull(Demo["fight"]!["mission"]!["next_wave"]);
        Assert.NotEmpty(Demo["threats"]!["camps"]!.AsArray());
        Assert.NotEmpty(Demo["threats"]!["gangs"]!.AsArray());
        Assert.NotEmpty(Demo["mission"]!["waves"]!.AsArray());
        Assert.NotNull(Demo["mission"]!["your_fit"]!["ehp_vs_this_mission"]);
        Assert.NotEmpty(Demo["tools"]!["eve_contract_deals"]!["results"]!.AsArray());
        Assert.NotNull(Demo["tools"]!["eve_briefing"]);
        Assert.NotNull(Demo["config"]!["ContractWatch"]);
    }

    [Fact]
    public void Demo_HasNoRealPilot()
    {
        // Sample data only: the one pilot is the demo pilot of BoardComputer.UseDemoData
        Assert.Equal("Demo Pilot", (string?)Demo["tools"]!["eve_briefing"]!["character"]);
        foreach (var a in Demo["fight"]!["attackers"]!.AsArray())
            Assert.False((bool)a!["Player"]!);
    }

    [Fact]
    public void Shots_CoverTheDefaultPagesSettingsAndPairing()
    {
        Assert.Equal(["web-now", "web-fight", "web-alerts", "web-intel", "web-contracts", "web-settings", "web-pair"], WebUiDemo.Shots.Select(s => s.Name));
        Assert.Equal("web-pair", Assert.Single(WebUiDemo.Shots, s => s.Pairing).Name);
        Assert.All(WebUiDemo.Shots, s => Assert.DoesNotContain(' ', s.Hash));
        Assert.True(WebUiDemo.Width < 500, "a phone-sized frame (headless Chrome's own windows are wider)");
    }

    [Fact]
    public async Task DemoRoutes_MatchTheDedicatedWorkflows()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();
        WebUiDemo.Map(app, null!, Demo);
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText).ToHashSet();

        Assert.Contains("/api/mission", routes);
        Assert.Contains("/api/mission/clear", routes);
        Assert.Contains("/api/contracts/{id:long}/open", routes);
        Assert.DoesNotContain("/api/tools", routes);
        Assert.DoesNotContain("/api/trust", routes);
        Assert.DoesNotContain("/api/say", routes);
        Assert.DoesNotContain("/api/mute", routes);
    }
}
