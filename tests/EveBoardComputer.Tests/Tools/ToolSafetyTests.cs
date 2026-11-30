using EveBoardComputer.Tools;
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
            new HashSet<string> { "eve_send_mail", "eve_set_contact", "eve_fleet_write", "eve_calendar_respond", "eve_auth_login", "eve_auth_logout", "eve_sde_update", "eve_computer_write" },
            With(ToolSafety.Blocked));

    [Fact]
    public void InGameActions_NeedConfirming()
        => Assert.Equal(
            new HashSet<string> { "eve_set_destination", "eve_open_window", "eve_save_fitting" },
            With(ToolSafety.InGameAction));

    [Fact]
    public void LocalChanges_StayOnTheBoardComputer()
        => Assert.Equal(new HashSet<string> { "eve_redlist", "eve_board_save", "eve_watch_propose" }, With(ToolSafety.LocalChange));

    [Fact]
    public void MethodAttribute_WinsOverItsClass()
    {
        var mail = ToolSafetyAttribute.ToolMethods["eve_send_mail"];
        Assert.Equal(ToolSafety.InGameAction, mail.DeclaringType!.GetCustomAttributes(typeof(ToolSafetyAttribute), false).Cast<ToolSafetyAttribute>().Single().Safety);
        Assert.Equal(ToolSafety.Blocked, ToolSafetyAttribute.Of(mail));
        Assert.True(ToolSafetyAttribute.For(mail)!.Destructive);
        Assert.True(ToolSafetyAttribute.For(ToolSafetyAttribute.ToolMethods["eve_computer_write"])!.Destructive);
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
            var readOnly = safety.Safety == ToolSafety.ReadOnly;
            Assert.Equal(readOnly, tool.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.Equal(!readOnly && safety.Destructive, tool.ProtocolTool.Annotations?.DestructiveHint);
        }
        Assert.True(tools["eve_send_mail"].ProtocolTool.Annotations!.DestructiveHint);
        Assert.True(tools["eve_set_destination"].ProtocolTool.Annotations!.DestructiveHint);
        Assert.True(tools["eve_computer_write"].ProtocolTool.Annotations!.DestructiveHint);
        Assert.False(tools["eve_danger"].ProtocolTool.Annotations!.DestructiveHint);
        Assert.True(tools["eve_computer"].ProtocolTool.Annotations!.ReadOnlyHint);
        Assert.False(tools["eve_computer_write"].ProtocolTool.Annotations!.ReadOnlyHint);
        Assert.True(tools["eve_calendar"].ProtocolTool.Annotations!.ReadOnlyHint);
        Assert.True(tools["eve_fleet"].ProtocolTool.Annotations!.ReadOnlyHint);
        var save = tools["eve_board_save"].ProtocolTool;
        Assert.False(save.Annotations!.ReadOnlyHint);
        Assert.False(save.Annotations.DestructiveHint);
        Assert.True(save.Annotations.IdempotentHint);
        Assert.False(save.InputSchema.GetProperty("properties").TryGetProperty("server", out _));
        Assert.False(tools["eve_save_fitting"].ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("receipts", out _));
        foreach (var name in new[] { "eve_send_mail", "eve_set_contact", "eve_fleet_write", "eve_calendar_respond" })
            Assert.EndsWith("Requires Settings → Assistant → Mail, contacts, fleet, calendar.", tools[name].ProtocolTool.Description);
        foreach (var name in new[] { "eve_set_destination", "eve_save_fitting", "eve_open_window", "eve_computer_write" })
            Assert.EndsWith("Works with the Assistant write setting off.", tools[name].ProtocolTool.Description);
    }
}
