using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.Tests.WebUi;

public sealed class WebUiTests
{
    private static readonly HashSet<Type> Services =
    [
        typeof(CharacterDataService), typeof(MarketService), typeof(UniverseService), typeof(EveBoardComputer.Sde.SdeService), typeof(ContractService),
        typeof(IHttpClientFactory), typeof(EveBoardComputer.Dogma.DogmaService), typeof(BoardComputer), typeof(EveBoardComputer.Sde.SdeTables), typeof(EveBoardComputer.Esi.EsiClient)
    ];

    [Fact]
    public void Tools_SendingThingsInThePilotsNameAreNeverOffered()
    {
        var tools = ToolInvoker.Discover(t => Services.Contains(t) || t.Namespace?.StartsWith("EveBoardComputer") == true && t.IsClass && !t.IsAbstract && t != typeof(string));
        Assert.Contains(tools, t => t.Name == "eve_contract_deals");
        Assert.DoesNotContain(tools, t => t.Name is "eve_send_mail" or "eve_set_contact" or "eve_fleet" or "eve_auth_logout" or "eve_computer");
        Assert.True(tools.Single(t => t.Name == "eve_set_destination").Action);
        Assert.False(tools.Single(t => t.Name == "eve_price_check").Action);
    }

    [Theory]
    [InlineData("\"12\"", typeof(int), 12)]
    [InlineData("7", typeof(int?), 7)]
    [InlineData("\"on\"", typeof(bool), true)]
    [InlineData("\"5000000\"", typeof(double), 5_000_000d)]
    public void Arguments_FromTheFormAreConverted(string json, Type type, object expected)
        => Assert.Equal(expected, ToolInvoker.Convert(JsonDocument.Parse(json).RootElement, type, "x"));

    [Fact]
    public void Arguments_ThatAreNotNumbersAreRejected()
        => Assert.Throws<ArgumentException>(() => ToolInvoker.Convert(JsonDocument.Parse("\"ten\"").RootElement, typeof(int), "jumps"));

    [Fact]
    public void Settings_FromThePageAreApplied_HiddenKeyKept()
    {
        var c = new ComputerConfig { HueKey = "secret", Radius = 5 };
        WebUiServer.ApplyTo(c, JsonNode.Parse("""{"Radius": 8, "HueKey": "••••••", "IntelChannels": ["a","b"], "Nope": 1, "_events": {"market": "silent"}}""")!.AsObject());
        Assert.Equal(8, c.Radius);
        Assert.Equal("secret", c.HueKey);
        Assert.Equal(["a", "b"], c.IntelChannels);
        Assert.Equal("silent", EventRule.ModeOf(c.Events["market"]));
        WebUiServer.ApplyTo(c, JsonNode.Parse("""{"_events": {"market": "normal"}}""")!.AsObject());
        Assert.False(c.Events.ContainsKey("market"));
    }

    [Fact]
    public void Api_NeedsTheToken()
    {
        var http = new DefaultHttpContext();
        Assert.False(WebUiServer.Authorized(http, "the-token-123456789012"));
        http.Request.Headers.Authorization = "Bearer wrong";
        Assert.False(WebUiServer.Authorized(http, "the-token-123456789012"));
        http.Request.Headers.Authorization = "Bearer the-token-123456789012";
        Assert.True(WebUiServer.Authorized(http, "the-token-123456789012"));
    }
}
