using System.IO.Pipelines;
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
        var options = new McpServerOptions
        {
            ToolCollection =
            [
                McpServerTool.Create(() => ToolRunner.RunAsync<object>(() => throw new NotLoggedInException("Log in first.")),
                    new McpServerToolCreateOptions { Name = "fails" }),
                McpServerTool.Create(() => ToolRunner.RunAsync<object>(() => Task.FromResult<object?>(new { ok = true })),
                    new McpServerToolCreateOptions { Name = "works" })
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

        var failed = await client.CallToolAsync("fails", cancellationToken: stop.Token);
        Assert.True(failed.IsError);
        Assert.Equal("Log in first.", Assert.IsType<TextContentBlock>(failed.Content.Single()).Text);

        var worked = await client.CallToolAsync("works", cancellationToken: stop.Token);
        Assert.NotEqual(true, worked.IsError);
        Assert.Contains("\"ok\":true", Assert.IsType<TextContentBlock>(worked.Content.Single()).Text);

        await stop.CancelAsync();
        try { await running; } catch (OperationCanceledException) { }
    }
}
