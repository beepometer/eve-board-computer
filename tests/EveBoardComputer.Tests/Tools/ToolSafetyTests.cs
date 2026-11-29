using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tests.Tools;

public sealed class ToolSafetyTests
{
    private static HashSet<string> With(ToolSafety safety)
        => ToolSafetyAttribute.ToolMethods.Where(kv => ToolSafetyAttribute.Of(kv.Value) == safety).Select(kv => kv.Key).ToHashSet();

    [Fact]
    public void EveryTool_HasAnExplicitSafety()
    {
        Assert.NotEmpty(ToolSafetyAttribute.ToolMethods);
        var unmarked = ToolSafetyAttribute.ToolMethods.Where(kv => ToolSafetyAttribute.For(kv.Value) is null).Select(kv => kv.Key).ToList();
        Assert.Empty(unmarked);
    }

    [Fact]
    public void Blocked_AreTheToolsThatActInThePilotsNameOrHaveTheirOwnPages()
        => Assert.Equal(
            new HashSet<string> { "eve_send_mail", "eve_set_contact", "eve_fleet", "eve_auth_login", "eve_auth_logout", "eve_sde_update", "eve_computer" },
            With(ToolSafety.Blocked));

    [Fact]
    public void InGameActions_NeedConfirming()
        => Assert.Equal(
            new HashSet<string> { "eve_set_destination", "eve_open_window", "eve_save_fitting", "eve_calendar" },
            With(ToolSafety.InGameAction));

    [Fact]
    public void LocalChanges_AreTheRedListAndTheMissionPlan()
        => Assert.Equal(new HashSet<string> { "eve_redlist", "eve_mission_plan" }, With(ToolSafety.LocalChange));

    [Fact]
    public void MethodAttribute_WinsOverItsClass()
    {
        var mail = ToolSafetyAttribute.ToolMethods["eve_send_mail"];
        Assert.Equal(ToolSafety.InGameAction, mail.DeclaringType!.GetCustomAttributes(typeof(ToolSafetyAttribute), false).Cast<ToolSafetyAttribute>().Single().Safety);
        Assert.Equal(ToolSafety.Blocked, ToolSafetyAttribute.Of(mail));
        Assert.True(ToolSafetyAttribute.For(mail)!.Destructive);
        Assert.False(ToolSafetyAttribute.For(ToolSafetyAttribute.ToolMethods["eve_computer"])!.Destructive);
    }

    [Fact]
    public void WebPage_FollowsTheAttribute()
    {
        // Services: the app's own classes and the HTTP factory (as the web server's container has them)
        var tools = ToolInvoker.Discover(t => t == typeof(IHttpClientFactory) || t.Namespace?.StartsWith("EveBoardComputer") == true && t is { IsClass: true } or { IsInterface: true })
            .ToDictionary(t => t.Name);
        foreach (var blocked in With(ToolSafety.Blocked))
            Assert.DoesNotContain(blocked, tools.Keys);
        foreach (var (name, tool) in tools)
            Assert.Equal(ToolSafetyAttribute.Of(tool.Method) == ToolSafety.InGameAction, tool.Action);
        Assert.Equal("eve_open_window", Assert.Single(tools.Values.Where(t => t.Action)).Name);
    }

    [Fact]
    public void McpHints_FollowTheAttribute()
    {
        var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [], ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true });
        b.AddEveCore().AddMcpSurface().AddRemoteBoardComputer();
        using var sp = b.Services.BuildServiceProvider();
        var tools = sp.GetServices<McpServerTool>().ToDictionary(t => t.ProtocolTool.Name);
        Assert.Equal(ToolSafetyAttribute.ToolMethods.Count, tools.Count);
        foreach (var (name, tool) in tools)
        {
            var safety = ToolSafetyAttribute.For(ToolSafetyAttribute.ToolMethods[name])!;
            Assert.Equal(safety.Safety == ToolSafety.ReadOnly, tool.ProtocolTool.Annotations?.ReadOnlyHint);
        }
        Assert.True(tools["eve_send_mail"].ProtocolTool.Annotations!.DestructiveHint);
        Assert.False(tools["eve_set_destination"].ProtocolTool.Annotations!.DestructiveHint);
        Assert.Null(tools["eve_danger"].ProtocolTool.Annotations!.DestructiveHint);
    }
}
