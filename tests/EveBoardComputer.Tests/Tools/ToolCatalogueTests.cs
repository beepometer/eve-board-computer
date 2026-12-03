using System.IO.Pipelines;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit.Abstractions;

namespace EveBoardComputer.Tests.Tools;

public sealed class ToolCatalogueTests(ITestOutputHelper output)
{
    private static readonly string[] Flight =
    [
        "eve_computer", "eve_danger", "eve_dscan", "eve_exploration", "eve_fleet", "eve_hot_systems", "eve_intel_pilots",
        "eve_lookup", "eve_route_danger", "eve_session", "eve_set_destination",
        "eve_watch_propose"
    ];

    private static readonly string[] CompactWrites =
    [
        "eve_auth_login", "eve_auth_logout", "eve_board_save", "eve_calendar_respond", "eve_computer_write",
        "eve_fleet_write", "eve_open_window", "eve_redlist", "eve_save_fitting", "eve_send_mail", "eve_set_contact"
    ];

    private static readonly string[] AbyssTools = ["eve_abyss_check", "eve_abyss_last_run", "eve_abyss_room_detail"];

    [Fact]
    public async Task AllToolAnnotationsAreExplicitAndPreservedByTheCatalogue()
    {
        var native = new Dictionary<string, ToolAnnotations>();
        await WithClient(Builder("native", abyssEnabled: true), async (client, ct) =>
        {
            foreach (var tool in await client.ListToolsAsync(cancellationToken: ct))
            {
                var annotations = tool.ProtocolTool.Annotations;
                Assert.NotNull(annotations);
                Assert.True(Regex.IsMatch(annotations.Title ?? "", @"\A[A-Z][A-Za-z0-9]*(?: [A-Z][A-Za-z0-9]*){0,3}\z"),
                    $"{tool.Name} needs a Title Case annotation of one to four words.");
                Assert.Equal(annotations.Title, tool.ProtocolTool.Title);
                Assert.True(annotations.ReadOnlyHint.HasValue, $"{tool.Name} is missing readOnlyHint.");
                Assert.True(annotations.DestructiveHint.HasValue, $"{tool.Name} is missing destructiveHint.");
                Assert.True(annotations.IdempotentHint.HasValue, $"{tool.Name} is missing idempotentHint.");
                Assert.True(annotations.OpenWorldHint.HasValue, $"{tool.Name} is missing openWorldHint.");
                native.Add(tool.Name, annotations);
            }
        });

        Assert.Equal(ToolSafetyAttribute.ToolMethods.Keys.Order(), native.Keys.Order());
        Assert.False(native["eve_logs_chat"].OpenWorldHint);
        Assert.True(native["eve_contract_deals"].OpenWorldHint);
        Assert.True(native["eve_send_mail"].DestructiveHint);

        await WithClient(Builder("compact", abyssEnabled: true), async (client, ct) =>
        {
            foreach (var tool in await client.ListToolsAsync(cancellationToken: ct))
            {
                var expected = tool.Name switch
                {
                    CatalogueTools.IndexName => ("Tool Index", true, false, true, false),
                    CatalogueTools.ReadName => ("Read Catalogue Tool", true, false, false, true),
                    _ => Annotations(native[tool.Name])
                };
                Assert.Equal(expected, Annotations(tool.ProtocolTool.Annotations));
                Assert.Equal(expected.Item1, tool.ProtocolTool.Title);
            }

            foreach (var (name, annotations) in native)
            {
                var entry = await CallIndex(client, ct, ("name", name));
                var indexed = entry.GetProperty("annotations").Deserialize<ToolAnnotations>(McpJsonUtilities.DefaultOptions);
                Assert.Equal(Annotations(annotations), Annotations(indexed));
            }
        });

        static (string? Title, bool?, bool?, bool?, bool?) Annotations(ToolAnnotations? annotations) =>
            (annotations?.Title, annotations?.ReadOnlyHint, annotations?.DestructiveHint, annotations?.IdempotentHint, annotations?.OpenWorldHint);
    }

    [Theory]
    [InlineData(null, 25)]
    [InlineData("compact", 25)]
    [InlineData("native", 83)]
    public async Task ProfileListsOnlyItsPublicToolsWithFlightFirst(string? profile, int expected)
    {
        var b = Builder(profile);
        await WithClient(b, async (client, ct) =>
        {
            var tools = (await client.ListToolsAsync(cancellationToken: ct)).Select(tool => tool.ProtocolTool).ToArray();
            Assert.Equal(expected, tools.Length);
            Assert.Equal(Flight, tools.Take(Flight.Length).Select(tool => tool.Name));
            var lookup = Assert.Single(tools, t => t.Name == "eve_lookup");
            Assert.True(lookup.Annotations!.ReadOnlyHint);
            Assert.Equal(["question", "detail", "limit", "cursor"],
                lookup.InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
            var result = new ListToolsResult { Tools = tools };
            output.WriteLine($"{profile ?? "default"} tools/list result: {JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions).Length:N0} bytes");

            if (profile == "native")
            {
                Assert.Equal(ToolSafetyAttribute.ToolMethods.Keys.Except(AbyssTools).Order(), tools.Select(tool => tool.Name).Order());
                return;
            }

            Assert.Equal(new[] { CatalogueTools.IndexName, CatalogueTools.ReadName }.Concat(CompactWrites).Order(),
                tools.Skip(Flight.Length).Select(tool => tool.Name).Order());
            foreach (var tool in tools.Skip(Flight.Length))
            {
                var properties = tool.InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray();
                if (tool.Name is CatalogueTools.IndexName or CatalogueTools.ReadName)
                {
                    Assert.True(tool.Annotations!.ReadOnlyHint);
                    Assert.False(tool.Annotations.DestructiveHint);
                    Assert.Equal(tool.Name == CatalogueTools.IndexName ? ["name", "category", "query", "limit", "cursor"] : ["name", "arguments"],
                        properties);
                    continue;
                }
                Assert.Equal(["arguments"], properties);
                Assert.False(tool.Annotations!.ReadOnlyHint);
                var safety = ToolSafetyAttribute.For(ToolSafetyAttribute.ToolMethods[tool.Name])!;
                Assert.Equal(safety.Destructive, tool.Annotations.DestructiveHint);
                Assert.Equal(safety.Idempotent, tool.Annotations.IdempotentHint == true);
            }
        });
    }

    [Theory]
    [InlineData("native", false)]
    [InlineData("native", true)]
    [InlineData("compact", false)]
    [InlineData("compact", true)]
    public Task AbyssFlagControlsDiscoveryAndInstructions(string profile, bool enabled)
        => WithClient(Builder(profile, enabled), async (client, ct) =>
        {
            if (enabled)
                Assert.Contains("eve_abyss_check", client.ServerInstructions);
            else
                Assert.DoesNotContain("abyss", client.ServerInstructions, StringComparison.OrdinalIgnoreCase);

            if (profile == "native")
            {
                var abyss = (await client.ListToolsAsync(cancellationToken: ct)).Where(tool => AbyssTools.Contains(tool.Name)).ToArray();
                Assert.Equal(enabled ? AbyssTools : [], abyss.Select(tool => tool.Name).Order());
                Assert.All(abyss, tool => Assert.StartsWith("Alpha: ", tool.ProtocolTool.Description));
            }
            else
            {
                var page = await CallIndex(client, ct, ("category", "abyss"));
                var abyss = page.GetProperty("tools").EnumerateArray().ToArray();
                Assert.Equal(enabled ? AbyssTools : [], abyss.Select(tool => tool.GetProperty("name").GetString()).Order());
                Assert.All(abyss, tool => Assert.StartsWith("Alpha: ", tool.GetProperty("description").GetString()));
            }
        });

    [Fact]
    public Task CompactLookupReturnsAbyssRulesWithoutHttpOrPilot()
        => WithClient(Builder("compact"), async (client, ct) =>
        {
            var response = Payload(await client.CallToolAsync("eve_lookup",
                Args(("question", "How do Gamma filaments work?"), ("detail", "abyss")), cancellationToken: ct));
            var excerpt = Assert.Single(response.GetProperty("excerpts").EnumerateArray());
            Assert.Equal("Abyss entry rules", excerpt.GetProperty("source").GetString());
            Assert.Contains("matching filament", excerpt.GetProperty("excerpt").GetString());
        });

    [Fact]
    public async Task IndexPagesAllTiersAndResolvesEachToolToItsCallableEntry()
    {
        await WithClient(Builder(abyssEnabled: true), async (client, ct) =>
        {
            await client.ListToolsAsync(cancellationToken: ct);
            var overview = Payload(await client.CallToolAsync(CatalogueTools.IndexName, cancellationToken: ct));
            Assert.Equal(86, overview.GetProperty("total").GetInt32());
            Assert.Equal(86, overview.GetProperty("categories").EnumerateArray().Sum(category => category.GetProperty("count").GetInt32()));

            var matches = await Index(("category", "ABYSS"), ("query", "room"), ("limit", 1));
            Assert.Equal(2, matches.GetProperty("total").GetInt32());
            Assert.Equal("eve_abyss_room_detail", matches.GetProperty("tools")[0].GetProperty("name").GetString());
            string next = matches.GetProperty("next_cursor").GetString()!;
            var second = await Index(("category", "abyss"), ("query", "room"), ("cursor", next));
            Assert.Equal("eve_abyss_check", second.GetProperty("tools")[0].GetProperty("name").GetString());
            Assert.False(second.TryGetProperty("next_cursor", out _));
            Assert.Contains("cursor", Error(await client.CallToolAsync(CatalogueTools.IndexName,
                Args(("category", "market"), ("query", "room"), ("cursor", next)), cancellationToken: ct)));

            var entries = new List<JsonElement>();
            string? cursor = null;
            do
            {
                var page = await Index(("limit", 20), ("cursor", cursor));
                var tools = page.GetProperty("tools");
                Assert.Equal(tools.GetArrayLength(), page.GetProperty("returned").GetInt32());
                entries.AddRange(tools.EnumerateArray());
                cursor = page.TryGetProperty("next_cursor", out var n) ? n.GetString() : null;
            } while (cursor is not null);

            Assert.Equal(86, entries.Count);
            Assert.Equal(86, entries.Select(entry => entry.GetProperty("name").GetString()).Distinct().Count());
            Assert.Equal([12, 37, 37], entries.GroupBy(entry => entry.GetProperty("tier").GetString()).Select(group => group.Count()));
            int deferredReads = 0;
            foreach (var entry in entries)
            {
                string name = entry.GetProperty("name").GetString()!;
                var exact = await Index(("name", name));
                Assert.Equal(name, exact.GetProperty("name").GetString());
                if (AbyssTools.Contains(name)) Assert.StartsWith("Alpha: ", exact.GetProperty("description").GetString());
                var invocation = exact.GetProperty("invocation");
                var schema = exact.GetProperty("input_schema");
                string call = invocation.GetProperty("tool").GetString()!;
                var safety = ToolSafetyAttribute.Of(ToolSafetyAttribute.ToolMethods[name]);
                var annotations = exact.GetProperty("annotations");
                Assert.Equal(safety == ToolSafety.ReadOnly, annotations.GetProperty("readOnlyHint").GetBoolean());
                if (Flight.Contains(name))
                {
                    Assert.Equal(name, call);
                    Assert.False(invocation.TryGetProperty("argument_wrapper", out _));
                    continue;
                }

                Assert.Equal("arguments", invocation.GetProperty("argument_wrapper").GetString());
                var arguments = new Dictionary<string, object?> { ["unrecognized_argument"] = true };
                Dictionary<string, object?> envelope = Args(("arguments", arguments));
                if (safety == ToolSafety.ReadOnly)
                {
                    deferredReads++;
                    Assert.Equal(CatalogueTools.ReadName, call);
                    Assert.Equal(name, invocation.GetProperty("name").GetString());
                    envelope.Add("name", name);
                }
                else
                {
                    Assert.Equal(name, call);
                    Assert.Contains("Unknown argument 'name'", Error(await client.CallToolAsync(name,
                        Args(("name", "eve_board_save"), ("arguments", arguments)), cancellationToken: ct)));
                }

                string error = Error(await client.CallToolAsync(call, envelope, cancellationToken: ct));
                if (schema.TryGetProperty("required", out var required) && required.GetArrayLength() > 0)
                    Assert.Equal($"Missing required argument(s): {string.Join(", ", required.EnumerateArray().Select(p => p.GetString()))}.", error);
                else
                    Assert.Contains("Unknown argument 'unrecognized_argument'", error);
            }
            Assert.Equal(63, deferredReads);

            Task<JsonElement> Index(params (string Key, object? Value)[] args)
                => CallIndex(client, ct, args);
        });
    }

    [Fact]
    public async Task IndexPrefersAllWordsAcrossFieldsAndFallsBackToRankedPartialMatches()
    {
        await WithClient(Builder(abyssEnabled: true), async (client, ct) =>
        {
            var partial = await CallIndex(client, ct, ("query", "Mission\tagents"));
            Assert.Contains("eve_find_agents", Names(partial));
            Assert.Contains("eve_mission_info", Names(partial));
            Assert.Contains("eve_mission_plan", Names(partial));

            var all = await CallIndex(client, ct, ("query", "activities agents nearby"));
            Assert.Equal(["eve_find_agents"], Names(all));

            var wiki = await CallIndex(client, ct, ("query", "EVE University wiki"), ("category", "reference"));
            Assert.Equal(["eve_lookup"], Names(wiki));

            var ranked = await CallIndex(client, ct, ("query", "abyss room unmatched"), ("category", "abyss"));
            Assert.Equal(["eve_abyss_room_detail", "eve_abyss_check", "eve_abyss_last_run"], Names(ranked));

            var none = await CallIndex(client, ct, ("query", "unmatched xyz"));
            Assert.Empty(Names(none));
        });

        static string[] Names(JsonElement result)
            => result.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!).ToArray();
    }

    [Fact]
    public async Task DeferredCallsUseTheOriginalBindingResultAndActor()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var calls = new List<(BoardResultDraft Draft, string Actor)>();
        var savedId = Guid.NewGuid();
        var share = Guid.NewGuid().ToString("D");
        var view = new EngineChannelTests.FakeEngine
        {
            OnBoardSave = (draft, actor, ct) =>
            {
                Assert.True(ct.CanBeCanceled);
                calls.Add((draft, actor));
                return Task.FromResult(savedId);
            }
        };
        var (esi, http) = TestEsiClientFactory.Create();
        using var esiClient = esi;
        await WithClient(Builder(), async (client, ct) =>
        {
            await client.ListToolsAsync(cancellationToken: ct);
            await Assert.ThrowsAsync<McpProtocolException>(() => client.CallToolAsync("eve_get_server_status", cancellationToken: ct).AsTask());
            foreach (string name in Flight.Concat(CompactWrites).Concat([CatalogueTools.IndexName, CatalogueTools.ReadName, "eve_calendar"]))
                Assert.Equal("Unknown, disabled or non-deferred read tool.", Error(await Read(name, new { })));

            Assert.Contains("arguments must be an object", Error(await Read("eve_get_server_status", new[] { 1 })));
            Assert.Equal("Invalid argument type or format. Use the tool's input schema.",
                Error(await Read("eve_war", new { warId = "bad" })));
            Assert.Contains("only to the war list", Error(await Read("eve_war", new { warId = 5, maxWarId = 6 })));
            Assert.Empty(http.Requests);

            http.QueueJsonResponse(new { players = 123, server_version = "123", start_time = now, vip = false });
            Assert.Equal(123, Payload(await Read("eve_get_server_status", new { })).GetProperty("players").GetInt32());
            Assert.Single(http.Requests);
            Assert.Equal("War ID. Omit for recent IDs.", (await CallIndex(client, ct, ("name", "eve_war")))
                .GetProperty("input_schema").GetProperty("properties").GetProperty("warId").GetProperty("description").GetString());

            var saved = Payload(await client.CallToolAsync("eve_board_save", Args(("arguments", new
            {
                kind = "fight_debrief", objectRef = share, conclusion = "Review the approach.",
                evidenceRefs = new[] { share }, evidenceAt = now, dedupeKey = "catalogue-save"
            })), cancellationToken: ct));
            Assert.Equal(savedId, saved.GetProperty("id").GetGuid());
            var (draft, actor) = Assert.Single(calls);
            Assert.Equal(share, draft.ObjectRef);
            Assert.Equal([share], draft.EvidenceRefs);
            Assert.Equal("Codex", actor);

            ValueTask<CallToolResult> Read(string name, object arguments) => client.CallToolAsync(CatalogueTools.ReadName,
                Args(("name", name), ("arguments", arguments)), cancellationToken: ct);
        }, services =>
        {
            services.AddSingleton(new GameplayService(esi));
            services.AddSingleton<IBoardComputerView>(view);
        });
    }

    [Theory]
    [InlineData("compact", "99")]
    [InlineData("compact", "\"99\"")]
    [InlineData("native", "99")]
    [InlineData("native", "\"99\"")]
    public async Task UndefinedViewsAreRejectedBeforeCallingEsiOrResolvingAPilot(string profile, string json)
    {
        var (esi, http) = TestEsiClientFactory.Create();
        using var esiClient = esi;
        var view = JsonSerializer.Deserialize<JsonElement>(json);
        await WithClient(Builder(profile), async (client, ct) =>
        {
            foreach (var (name, message) in new[]
            {
                ("eve_industry_sites", "Use facilities or indices."),
                ("eve_me_ships", "Use inventory or eligibility."),
                ("eve_me_orders", "Use open or closed.")
            })
            {
                var response = profile == "native"
                    ? await client.CallToolAsync(name, Args(("view", view)), cancellationToken: ct)
                    : await client.CallToolAsync(CatalogueTools.ReadName, Args(("name", name),
                        ("arguments", new { view })), cancellationToken: ct);
                Assert.Contains(message, Error(response));
            }
            Assert.Empty(http.Requests);
        }, services => services.AddSingleton(new InfrastructureService(esi)));
    }

    [Theory]
    [InlineData("compact")]
    [InlineData("native")]
    public async Task PermissionsApplyToListingsAndCalls(string profile)
    {
        var b = Builder(profile);
        b.Configuration["EVEBC_MCP_ALLOW"] = "eve_get_server_status, eve_map, eve_board_save";
        b.Configuration["EVEBC_MCP_DENY"] = "eve_get_server_status, eve_board_save";
        await WithClient(b, async (client, ct) =>
        {
            var names = (await client.ListToolsAsync(cancellationToken: ct)).Select(tool => tool.Name);
            Assert.Equal(profile == "compact" ? [CatalogueTools.IndexName, CatalogueTools.ReadName] : ["eve_map"], names);
            await Assert.ThrowsAsync<McpProtocolException>(() => client.CallToolAsync("eve_get_server_status", cancellationToken: ct).AsTask());
            await Assert.ThrowsAsync<McpProtocolException>(() => client.CallToolAsync("eve_board_save", cancellationToken: ct).AsTask());
            if (profile == "compact")
            {
                var page = Payload(await client.CallToolAsync(CatalogueTools.IndexName, Args(("limit", 10)), cancellationToken: ct));
                Assert.Equal("eve_map", page.GetProperty("tools").EnumerateArray().Single().GetProperty("name").GetString());
                foreach (string name in new[] { "eve_get_server_status", "eve_board_save", "eve_war" })
                {
                    Assert.Equal("Unknown or disabled tool.", Error(await client.CallToolAsync(CatalogueTools.IndexName,
                        Args(("name", name)), cancellationToken: ct)));
                    Assert.Equal("Unknown, disabled or non-deferred read tool.", Error(await client.CallToolAsync(CatalogueTools.ReadName,
                        Args(("name", name), ("arguments", new { })), cancellationToken: ct)));
                }
            }
        });
    }

    private static HostApplicationBuilder Builder(string? profile = null, bool abyssEnabled = false)
    {
        var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [], DisableDefaults = true });
        if (profile is not null) b.Configuration["EVEBC_MCP_CATALOGUE"] = profile;
        if (abyssEnabled) b.Configuration["Abyss:Enabled"] = "true";
        return b;
    }

    private static async Task WithClient(HostApplicationBuilder b, Func<McpClient, CancellationToken, Task> test,
        Action<IServiceCollection>? configure = null)
    {
        using var data = new FakeSde();
        b.Configuration["DataPath"] = data.Folder;
        b.Services.AddDataServices(new DataPathOptions(data.Folder));
        b.AddEveCore().AddMcpSurface().AddRemoteBoardComputer();
        configure?.Invoke(b.Services);
        await using var services = b.Services.BuildServiceProvider();
        var toServer = new Pipe();
        var toClient = new Pipe();
        var options = services.GetRequiredService<IOptions<McpServerOptions>>().Value;
        await using var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()),
            options, serviceProvider: services);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var running = server.RunAsync(stop.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
                new McpClientOptions { ClientInfo = new Implementation { Name = "codex", Version = "test" } }, cancellationToken: stop.Token);
            await test(client, stop.Token);
        }
        finally
        {
            await stop.CancelAsync();
            try { await running; } catch (OperationCanceledException) { }
        }
    }

    private static async Task<JsonElement> CallIndex(McpClient client, CancellationToken ct, params (string Key, object? Value)[] args)
        => Payload(await client.CallToolAsync(CatalogueTools.IndexName, Args(args), cancellationToken: ct));

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] args)
        => args.ToDictionary(pair => pair.Key, pair => pair.Value);

    private static JsonElement Payload(CallToolResult result)
    {
        string text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.False(result.IsError == true, text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static string Error(CallToolResult result)
    {
        Assert.True(result.IsError);
        return Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
    }
}
