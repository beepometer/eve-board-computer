using System.Text.Json.Nodes;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.WebUi;

/// <summary>The sample data behind the README's phone screenshots (--render-web, #34).</summary>
public sealed class WebUiDemoTests
{
    private static readonly JsonNode Demo = WebUiDemo.LoadDemo();

    [Fact]
    public void Demo_AnswersWhatThePhotographedPagesRead()
    {
        // Fight screen, threats, mission plan and contract deals: the fields app.js draws
        Assert.Equal("thinning", (string?)Demo["fight"]!["verdict"]);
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
        // Trust page: calibration lines, a rule speaking more carefully, a debrief, an autopsy, a proposal
        Assert.NotEmpty(Demo["trust"]!["trust"]!["summary"]!.AsArray());
        Assert.Contains(Demo["trust"]!["trust"]!["rules"]!.AsArray(), r => (int)r!["demoted"]! > 0);
        Assert.NotEmpty(Demo["trust"]!["debriefs"]!.AsArray());
        Assert.NotEmpty(Demo["trust"]!["autopsies"]!.AsArray());
        Assert.NotEmpty(Demo["trust"]!["trust"]!["proposals"]!.AsArray());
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
    public void Shots_CoverThePagesTheReadmeShows()
    {
        Assert.Equal(["web-bridge", "web-fight", "web-mission", "web-intel", "web-contracts", "web-trust"], WebUiDemo.Shots.Select(s => s.Name));
        Assert.All(WebUiDemo.Shots, s => Assert.DoesNotContain(' ', s.Hash));
        Assert.True(WebUiDemo.Width < 500, "a phone-sized frame (headless Chrome's own windows are wider)");
    }
}
