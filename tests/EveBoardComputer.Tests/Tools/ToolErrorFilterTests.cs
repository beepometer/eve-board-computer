using System.ComponentModel;
using System.IO.Pipelines;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tests.Tools;

/// <summary>The filter through a real (in-memory) MCP server and client: a failed tool run arrives with isError.</summary>
public sealed class ToolErrorFilterTests
{
    [Fact]
    public async Task FailedToolRun_ArrivesAsAnMcpError_WithItsMessage()
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var (esi, handler) = TestEsiClientFactory.Create();
        var search = new SearchService(esi);
        var characters = new CharacterService(esi);
        var market = new MarketService(esi);
        using var data = new FakeSde();
        var universe = new UniverseService(esi, data.Tables);
        var options = new McpServerOptions
        {
            ToolCollection =
            [
                McpServerTool.Create(() => ToolRunner.RunAsync<object>(() => throw new NotLoggedInException("Log in first.")),
                    new McpServerToolCreateOptions { Name = "fails" }),
                McpServerTool.Create(() => ToolRunner.RunAsync<object>(() => Task.FromResult<object?>(new { ok = true })),
                    new McpServerToolCreateOptions { Name = "works" }),
                McpServerTool.Create(() => ToolRunner.RunAsync<object>(() => throw new HttpRequestException("ESI unavailable.")),
                    new McpServerToolCreateOptions { Name = "transport_failure" }),
                McpServerTool.Create(() => new string('a', ToolOutput.ByteBudget + 1),
                    new McpServerToolCreateOptions { Name = "large_output" }),
                McpServerTool.Create((SearchTools.ResolveDirection direction, string values) => SearchTools.Resolve(search, direction, values),
                    new McpServerToolCreateOptions { Name = "eve_resolve" }),
                McpServerTool.Create((string characterIds) => CharacterTools.GetCharacterAffiliations(characters, characterIds),
                    new McpServerToolCreateOptions { Name = "eve_get_character_affiliations" }),
                McpServerTool.Create((long regionId, long typeId, long locationId, string orderType) =>
                    MarketTools.GetMarketOrders(market, regionId, orderType, typeId, locationId: locationId),
                    new McpServerToolCreateOptions { Name = "eve_get_market_orders" }),
                McpServerTool.Create((UniverseTools.MapKind kind, long id) => UniverseTools.Map(universe, kind, id),
                    new McpServerToolCreateOptions { Name = "eve_map" }),
                McpServerTool.Create([Description("Count the entries.")] ([Description("Entries to count.")] string[] entries) => entries.Length.ToString(),
                    new McpServerToolCreateOptions { Name = "accepts_array" })
            ]
        };
        options.Filters.Request.CallToolFilters.Add(ToolErrorFilter.MarkErrors);
        await using var server = McpServer.Create(
            new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "test", NullLoggerFactory.Instance),
            options, NullLoggerFactory.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = server.RunAsync(stop.Token);

        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream(), NullLoggerFactory.Instance),
            cancellationToken: stop.Token);

        var schema = Assert.Single(await client.ListToolsAsync(cancellationToken: stop.Token), tool => tool.Name == "accepts_array");
        Assert.Equal("Count the entries.", schema.ProtocolTool.Description);
        Assert.Equal("Entries to count.", schema.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("entries").GetProperty("description").GetString());
        Assert.Equal("array", schema.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("entries").GetProperty("type").GetString());

        var failed = await client.CallToolAsync("fails", cancellationToken: stop.Token);
        Assert.True(failed.IsError);
        Assert.Equal("Log in first.", Assert.IsType<TextContentBlock>(failed.Content.Single()).Text);

        var worked = await client.CallToolAsync("works", cancellationToken: stop.Token);
        Assert.NotEqual(true, worked.IsError);
        Assert.Contains("\"ok\":true", Assert.IsType<TextContentBlock>(worked.Content.Single()).Text);

        var bad = await client.CallToolAsync("eve_get_character_affiliations",
            new Dictionary<string, object?> { ["characterIds"] = "34,nope" }, cancellationToken: stop.Token);
        Assert.True(bad.IsError);
        Assert.Contains("'nope'", Assert.IsType<TextContentBlock>(bad.Content.Single()).Text);

        foreach (var (name, parameter) in new[] { ("eve_resolve", "values"), ("eve_get_character_affiliations", "characterIds") })
        {
            var arguments = new Dictionary<string, object?> { [parameter] = string.Join(',', Enumerable.Range(1, 1001)) };
            if (name == "eve_resolve")
                arguments["direction"] = "ids";
            var oversized = await client.CallToolAsync(name, arguments, cancellationToken: stop.Token);
            Assert.True(oversized.IsError);
            Assert.Contains("at most 1000", Assert.IsType<TextContentBlock>(oversized.Content.Single()).Text);
        }

        foreach (var (name, parameter, value) in new (string, string, object)[]
        {
            ("eve_resolve", "values", new[] { 34 }),
            ("accepts_array", "entries", "34"),
            ("accepts_array", "entries", new[] { 34 })
        })
        {
            var arguments = new Dictionary<string, object?> { [parameter] = value };
            if (name == "eve_resolve")
                arguments["direction"] = "ids";
            var badShape = await client.CallToolAsync(name, arguments, cancellationToken: stop.Token);
            Assert.True(badShape.IsError);
            Assert.Equal("Invalid argument type or format. Use the tool's input schema.", Assert.IsType<TextContentBlock>(badShape.Content.Single()).Text);
        }
        var orderArgs = new Dictionary<string, object?>
        {
            ["typeId"] = 98137, ["locationId"] = 60003760, ["orderType"] = "buy"
        };
        var missing = await client.CallToolAsync("eve_get_market_orders", orderArgs, cancellationToken: stop.Token);
        Assert.True(missing.IsError);
        Assert.Contains("regionId", Assert.IsType<TextContentBlock>(missing.Content.Single()).Text);
        Assert.Empty(handler.Requests);

        handler.QueueJsonResponse(Array.Empty<object>());
        orderArgs["regionId"] = 10000002;
        var marketResult = await client.CallToolAsync("eve_get_market_orders", orderArgs, cancellationToken: stop.Token);
        Assert.NotEqual(true, marketResult.IsError);
        Assert.Contains("/markets/10000002/orders", handler.LastRequest.RequestUri!.AbsolutePath);

        var absent = await client.CallToolAsync("eve_map",
            new Dictionary<string, object?> { ["kind"] = "system", ["id"] = 1 }, cancellationToken: stop.Token);
        Assert.NotEqual(true, absent.IsError);
        using var absentPayload = System.Text.Json.JsonDocument.Parse(Assert.IsType<TextContentBlock>(absent.Content.Single()).Text);
        Assert.Equal("not_found", absentPayload.RootElement.GetProperty("status").GetString());

        var unavailable = await client.CallToolAsync("transport_failure", cancellationToken: stop.Token);
        Assert.True(unavailable.IsError);
        Assert.StartsWith("A web service did not answer", Assert.IsType<TextContentBlock>(Assert.Single(unavailable.Content)).Text);

        var large = await client.CallToolAsync("large_output", cancellationToken: stop.Token);
        Assert.True(large.IsError);
        Assert.Equal(ToolOutput.OversizedMessage, Assert.IsType<TextContentBlock>(Assert.Single(large.Content)).Text);

        await stop.CancelAsync();
        try { await running; } catch (OperationCanceledException) { }
    }
}
