using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Sde;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tests.Tools;

public sealed class McpProtocolTests
{
    private const string ModernVersion = "2026-07-28";

    [Fact]
    public Task ModernRequestsUsePerRequestMetadataAndConformOnTheWire() => WithServer(async client =>
    {
        var meta = new JsonObject
        {
            [MetaKeys.ProtocolVersion] = ModernVersion,
            [MetaKeys.ClientCapabilities] = new JsonObject(),
            [MetaKeys.ClientInfo] = new JsonObject { ["name"] = "protocol-test", ["version"] = "1" }
        };

        Task<JsonElement> Send(string method, JsonObject? parameters = null)
        {
            parameters ??= new JsonObject();
            parameters["_meta"] = meta.DeepClone();
            return client.Request(method, parameters);
        }

        // An ordinary request can be first on the wire, before discovery or any handshake.
        var tools = CachedResult(await Send("tools/list"), "tools");
        Assert.Contains("eve_tool_index", Names(tools));
        Assert.Contains("eve_catalog_read", Names(tools));

        var discover = CompleteResult(await Send("server/discover"));
        AssertCacheHints(discover);
        Assert.Contains(ModernVersion, discover.GetProperty("supportedVersions").EnumerateArray().Select(v => v.GetString()));
        var capabilities = discover.GetProperty("capabilities");
        foreach (string capability in new[] { "tools", "resources", "prompts" })
            Assert.Equal(JsonValueKind.Object, capabilities.GetProperty(capability).ValueKind);
        foreach (string deprecated in new[] { "roots", "sampling", "logging" })
            Assert.False(capabilities.TryGetProperty(deprecated, out _));

        // Lists are independent of client identity and capabilities, and order is stable.
        meta[MetaKeys.ClientInfo]!["name"] = "another-client";
        meta[MetaKeys.ClientCapabilities] = new JsonObject
        {
            ["roots"] = new JsonObject(), ["sampling"] = new JsonObject()
        };
        Assert.Equal(Names(tools), Names(CachedResult(await Send("tools/list"), "tools")));
        Assert.Contains("pilot_now", Names(CachedResult(await Send("resources/list"), "resources")));
        Assert.Contains("sitrep", Names(CachedResult(await Send("prompts/list"), "prompts")));
        CachedResult(await Send("resources/templates/list"), "resourceTemplates");

        var index = ToolPayload(CompleteResult(await Send("tools/call", Call("eve_tool_index",
            new JsonObject { ["name"] = "eve_static_data_status" }))));
        Assert.Equal("eve_catalog_read", index.GetProperty("invocation").GetProperty("tool").GetString());
        var read = ToolPayload(CompleteResult(await Send("tools/call", DeferredRead(new JsonObject()))));
        Assert.False(read.GetProperty("wormholes_installed").GetBoolean());

        var failed = CompleteResult(await Send("tools/call", DeferredRead(new JsonObject { ["build"] = 1 })));
        Assert.True(failed.GetProperty("isError").GetBoolean());
        Assert.Contains("require view=changes", ToolText(failed));

        var badToolArgument = CompleteResult(await Send("tools/call", Call("eve_tool_index", new JsonObject { ["name"] = 42 })));
        Assert.True(badToolArgument.GetProperty("isError").GetBoolean());
        AssertRpcError(await Send("tools/call", Call("eve_nonexistent")), -32602);
        AssertRpcError(await Send("tools/call"), -32602);
        AssertRpcError(await Send("tools/call", Call("eve_tool_index", new JsonArray())), -32602);

        foreach (string list in new[] { "tools/list", "resources/list", "prompts/list", "resources/templates/list" })
            AssertRpcError(await Send(list, new JsonObject { ["cursor"] = "invalid-cursor" }), -32602);
        AssertRpcError(await Send("tools/list", new JsonObject { ["cursor"] = "" }), -32602);
        AssertRpcError(await Send("tools/list", new JsonObject { ["cursor"] = 42 }), -32602);
        AssertRpcError(await Send("resources/read", new JsonObject { ["uri"] = "eve://missing" }), -32602);
        AssertRpcError(await client.Request("tools/list"), -32602);
        AssertRpcError(await Send("ping"), -32601);
        AssertRpcError(await Send("logging/setLevel", new JsonObject { ["level"] = "debug" }), -32601);

        meta[MetaKeys.ProtocolVersion] = "1900-01-01";
        var unsupported = AssertRpcError(await Send("tools/list"), -32022).GetProperty("data");
        Assert.Equal("1900-01-01", unsupported.GetProperty("requested").GetString());
        Assert.Contains(ModernVersion, unsupported.GetProperty("supported").EnumerateArray().Select(v => v.GetString()));
    });

    [Theory]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    public Task LegacyClientsCanInitializeListAndCall(string version) => WithServer(async client =>
    {
        var initialized = AssertResult(await client.Request("initialize", new JsonObject
        {
            ["protocolVersion"] = version,
            ["clientInfo"] = new JsonObject { ["name"] = "legacy-test", ["version"] = "1" },
            ["capabilities"] = new JsonObject()
        }));
        Assert.Equal(version, initialized.GetProperty("protocolVersion").GetString());
        await client.NotifyInitialized();

        var tools = AssertResult(await client.Request("tools/list"));
        Assert.False(tools.TryGetProperty("resultType", out _));
        Assert.Contains("eve_tool_index", Names(tools.GetProperty("tools")));
        Assert.Contains("pilot_now", Names(AssertResult(await client.Request("resources/list")).GetProperty("resources")));
        Assert.Contains("sitrep", Names(AssertResult(await client.Request("prompts/list")).GetProperty("prompts")));
        var read = ToolPayload(AssertResult(await client.Request("tools/call", DeferredRead(new JsonObject()))));
        Assert.False(read.GetProperty("wormholes_installed").GetBoolean());
    });

    private static JsonObject Call(string name, JsonNode? arguments = null)
    {
        var call = new JsonObject { ["name"] = name };
        if (arguments is not null) call["arguments"] = arguments;
        return call;
    }

    private static JsonObject DeferredRead(JsonObject arguments) => Call("eve_catalog_read",
        new JsonObject { ["name"] = "eve_static_data_status", ["arguments"] = arguments });

    private static string?[] Names(JsonElement list) => list.EnumerateArray().Select(item => item.GetProperty("name").GetString()).ToArray();

    private static string ToolText(JsonElement result)
    {
        var block = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("text", block.GetProperty("type").GetString());
        return block.GetProperty("text").GetString()!;
    }

    private static JsonElement ToolPayload(JsonElement result)
    {
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        return JsonSerializer.Deserialize<JsonElement>(ToolText(result));
    }

    private static JsonElement CachedResult(JsonElement response, string key)
    {
        var result = CompleteResult(response);
        AssertCacheHints(result);
        Assert.False(result.TryGetProperty("nextCursor", out _));
        return result.GetProperty(key);
    }

    private static void AssertCacheHints(JsonElement result)
    {
        Assert.True(result.GetProperty("ttlMs").GetInt64() >= 0);
        Assert.Contains(result.GetProperty("cacheScope").GetString(), new[] { "private", "public" });
    }

    private static JsonElement AssertResult(JsonElement response)
    {
        Assert.False(response.TryGetProperty("error", out _), response.ToString());
        return response.GetProperty("result");
    }

    private static JsonElement CompleteResult(JsonElement response)
    {
        var result = AssertResult(response);
        Assert.Equal("complete", result.GetProperty("resultType").GetString());
        var info = result.GetProperty("_meta").GetProperty(MetaKeys.ServerInfo);
        Assert.False(string.IsNullOrWhiteSpace(info.GetProperty("name").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(info.GetProperty("version").GetString()));
        return result;
    }

    private static JsonElement AssertRpcError(JsonElement response, int code)
    {
        Assert.False(response.TryGetProperty("result", out _), response.ToString());
        var error = response.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        return error;
    }

    private static async Task WithServer(Func<WireClient, Task> test)
    {
        var folder = Directory.CreateTempSubdirectory("evebc-mcp-protocol-");
        try
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [], DisableDefaults = true });
            builder.Configuration["DataPath"] = folder.FullName;
            builder.Services.AddDataServices(new DataPathOptions(folder.FullName));
            builder.AddEveCore().AddMcpSurface().AddRemoteBoardComputer();
            await using var services = builder.Services.BuildServiceProvider();
            var options = services.GetRequiredService<IOptions<McpServerOptions>>().Value;
            var toServer = new Pipe();
            var toClient = new Pipe();
            using var input = new StreamWriter(toServer.Writer.AsStream()) { AutoFlush = true };
            using var output = new StreamReader(toClient.Reader.AsStream());
            await using var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()),
                options, serviceProvider: services);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var running = server.RunAsync(stop.Token);
            try { await test(new WireClient(input, output, stop.Token)); }
            finally
            {
                await stop.CancelAsync();
                try { await running; } catch (OperationCanceledException) { }
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    // Read the raw wire so SDK client defaults cannot fill in omitted fields or consume unsolicited messages.
    private sealed class WireClient(StreamWriter input, StreamReader output, CancellationToken ct)
    {
        private int _id;

        internal async Task<JsonElement> Request(string method, JsonObject? parameters = null)
        {
            int id = ++_id;
            var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters is not null) request["params"] = parameters;
            await input.WriteLineAsync(request.ToJsonString().AsMemory(), ct);
            string? line = await output.ReadLineAsync(ct);
            Assert.NotNull(line);
            var response = JsonSerializer.Deserialize<JsonElement>(line);
            Assert.False(response.TryGetProperty("method", out _), line);
            Assert.Equal("2.0", response.GetProperty("jsonrpc").GetString());
            Assert.Equal(id, response.GetProperty("id").GetInt32());
            return response;
        }

        internal Task NotifyInitialized() => input.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""".AsMemory(), ct);
    }
}
