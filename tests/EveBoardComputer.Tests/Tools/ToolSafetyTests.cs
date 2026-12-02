using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit.Abstractions;

namespace EveBoardComputer.Tests.Tools;

public sealed class ToolSafetyTests(ITestOutputHelper output)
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
            new HashSet<string> { "eve_send_mail", "eve_set_contact", "eve_fleet_write", "eve_calendar_respond", "eve_auth_login", "eve_auth_logout", "eve_computer_write" },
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
    }

    [Fact]
    public void McpHints_FollowTheAttribute()
    {
        var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [], ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true });
        b.Configuration["EVEBC_MCP_CATALOGUE"] = "native";
        b.Configuration["Abyss:Enabled"] = "true";
        b.Services.AddDataServices(new DataPathOptions(Path.GetTempPath()));
        b.AddEveCore().AddMcpSurface().AddRemoteBoardComputer();
        using var sp = b.Services.BuildServiceProvider();
        var tools = sp.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!.ToDictionary(t => t.ProtocolTool.Name);
        Assert.Equal(ToolSafetyAttribute.ToolMethods.Keys.Order(), tools.Keys.Order());
        foreach (var (name, tool) in tools)
        {
            var method = ToolSafetyAttribute.ToolMethods[name];
            var safety = ToolSafetyAttribute.For(method)!;
            var readOnly = safety.Safety == ToolSafety.ReadOnly;
            Assert.Equal(readOnly, tool.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.Equal(!readOnly && safety.Destructive, tool.ProtocolTool.Annotations?.DestructiveHint);
            Assert.Equal(safety.Idempotent, tool.ProtocolTool.Annotations?.IdempotentHint == true);
            Assert.Equal(method.GetCustomAttribute<DescriptionAttribute>()?.Description, tool.ProtocolTool.Description);
        }
        Assert.Equal(["eve_auth_logout", "eve_calendar_respond", "eve_computer_write", "eve_fleet_write", "eve_redlist", "eve_send_mail", "eve_set_contact", "eve_set_destination"],
            tools.Where(pair => pair.Value.ProtocolTool.Annotations?.DestructiveHint == true).Select(pair => pair.Key).Order());
        Assert.True(tools["eve_computer"].ProtocolTool.Annotations!.ReadOnlyHint);
        foreach (var name in new[] { "eve_set_destination", "eve_save_fitting", "eve_open_window", "eve_computer_write", "eve_redlist" })
            Assert.False(tools[name].ProtocolTool.Annotations!.ReadOnlyHint);
        var destination = tools["eve_set_destination"].ProtocolTool.InputSchema.GetProperty("properties");
        Assert.False(destination.GetProperty("addWaypoint").GetProperty("default").GetBoolean());
        Assert.True(destination.GetProperty("checkedRoute").GetProperty("properties").TryGetProperty("systems", out _));
        Assert.True(destination.TryGetProperty("checkedRouteRef", out _));
        Assert.Equal(88, tools.Count);
        Assert.True(tools["eve_fleet"].ProtocolTool.Annotations!.ReadOnlyHint);
        var save = tools["eve_board_save"].ProtocolTool;
        Assert.False(save.Annotations!.ReadOnlyHint);
        Assert.False(save.Annotations.DestructiveHint);
        Assert.True(save.Annotations.IdempotentHint);
        Assert.False(save.InputSchema.GetProperty("properties").TryGetProperty("server", out _));
        Assert.False(tools["eve_save_fitting"].ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("receipts", out _));

        foreach (var (name, selector, choices) in new (string, string, string[])[]
        {
            ("eve_map", "kind", ["region", "constellation", "system", "star", "station", "stargate", "planet", "moon"]),
            ("eve_item_catalog", "kind", ["type", "group", "category", "market_group", "dogma_attribute", "dogma_effect"]),
            ("eve_entity", "kind", ["character", "corporation", "alliance", "faction", "race", "bloodline", "ancestry"]),
            ("eve_resolve", "direction", ["names", "ids"]),
            ("eve_exploration", "kind", ["wormhole", "signature"]),
            ("eve_hot_systems", "scope", ["nearby", "global", "systems"]),
            ("eve_route_danger", "view", ["risk", "path"]),
            ("eve_price_check", "view", ["quote", "compare_hubs"]),
            ("eve_reprocess", "view", ["lot", "ore_rank"]),
            ("eve_lp_store", "view", ["ranked", "catalog"]),
            ("eve_logs_gamelog", "view", ["summary", "lines"]),
            ("eve_static_data_status", "view", ["status", "changes"])
        })
        {
            var tool = tools[name].ProtocolTool;
            var properties = tool.InputSchema.GetProperty("properties");
            Assert.True(tool.Annotations!.ReadOnlyHint);
            Assert.Equal(choices, properties.GetProperty(selector).GetProperty("enum").EnumerateArray().Select(choice => choice.GetString()));
            Assert.DoesNotContain(properties.EnumerateObject(), property => property.Name is "svc" or "universe" or "market" or "infrastructure" or "characters"
                or "sdeService" or "search" or "me" or "wormholes" or "infra" or "zkill" or "hazard"
                or "logs" or "sde" or "setup" or "httpFactory");
        }

        Assert.DoesNotContain(tools.Keys, name => name is
            "eve_get_system_jumps" or "eve_get_system_kills" or "eve_get_route" or "eve_signature" or "eve_wormhole"
            or "eve_compare_hubs" or "eve_ore_values" or "eve_get_loyalty_store_offers");

        var listing = new ListToolsResult { Tools = tools.Values.Select(tool => tool.ProtocolTool).ToArray() };
        output.WriteLine($"tools/list result: {JsonSerializer.SerializeToUtf8Bytes(listing, McpJsonUtilities.DefaultOptions).Length:N0} bytes");

        var prompts = sp.GetServices<McpServerPrompt>().ToDictionary(prompt => prompt.ProtocolPrompt.Name);
        Assert.NotEmpty(prompts);
        foreach (var method in typeof(EvePrompts).GetMethods())
        {
            if (method.GetCustomAttribute<McpServerPromptAttribute>() is not { Name: { } name })
                continue;
            Assert.Contains(name, prompts.Keys);
            var arguments = method.GetParameters().Select(_ => (object)"example").ToArray();
            CheckToolReferences(Assert.IsType<string>(method.Invoke(null, arguments)));
        }
        CheckToolReferences(AssistantQuestions.Fight(Guid.NewGuid()).Instruction);
        CheckToolReferences(AssistantQuestions.Order(1, 2).Instruction);
        CheckToolReferences(AssistantQuestions.Haul(1, "quote", new("jita", "amarr", 34, 100)).Instruction);

        void CheckToolReferences(string text)
        {
            foreach (Match reference in Regex.Matches(text, @"\beve_[a-z0-9_]+\b"))
                Assert.Contains(reference.Value, tools.Keys.Append(CatalogueTools.IndexName));
        }
    }
}
