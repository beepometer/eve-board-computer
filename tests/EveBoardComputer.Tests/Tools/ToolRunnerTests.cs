using System.Text;
using System.Text.Json;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using ModelContextProtocol.Protocol;

namespace EveBoardComputer.Tests.Tools;

public sealed class ToolRunnerTests
{
    private static Task<string> Fail(Exception ex) => ToolRunner.RunAsync<object>(() => throw ex);

    [Fact]
    public async Task PilotErrors_AreTheWholeMessage()
    {
        Assert.Equal("No character is logged in. Run eve_auth_login first.",
            await Fail(new NotLoggedInException("No character is logged in. Run eve_auth_login first.")));
        Assert.Equal("Unknown item 'Trit'. Did you mean: Tritanium?",
            await Fail(new NotFoundException("item", "Trit", ["Tritanium"])));
        Assert.Equal("zKillboard is busy right now (429); try again in a minute.", await Fail(new ZkillBusyException(429, null)));
    }

    [Fact]
    public async Task OtherErrors_KeepTheirPrefixes()
    {
        Assert.StartsWith("Invalid parameter: ", await Fail(new ArgumentException("bad")));
        Assert.StartsWith("ESI request failed: ", await Fail(new EsiApiException(502, "Bad gateway")));
        Assert.StartsWith("A web service did not answer", await Fail(new HttpRequestException("down")));
    }

    [Fact]
    public async Task Bugs_AreNotDressedUpAsToolOutput()
        => await Assert.ThrowsAsync<NullReferenceException>(() => Fail(new NullReferenceException()));

    [Fact]
    public void UserErrors_StillCountAsArgumentErrors_ForTheLoginFallbacks()
        => Assert.IsAssignableFrom<ArgumentException>(new NotLoggedInException("x"));

    private static ValueTask<CallToolResult> Call(Func<Task<string>> tool)
        => ToolRunner.TrackErrorsAsync(async () => new CallToolResult { Content = [new TextContentBlock { Text = await tool() }] });

    [Fact]
    public async Task McpCall_IsFlaggedAsError_OnlyWhenTheToolFailed()
    {
        var failed = await Call(() => Fail(new NotLoggedInException("Log in first.")));
        Assert.True(failed.IsError);
        Assert.Equal("Log in first.", ((TextContentBlock)failed.Content[0]).Text);

        var ok = await Call(() => ToolRunner.RunAsync<object>(() => Task.FromResult<object?>(new { a = 1 })));
        Assert.NotEqual(true, ok.IsError);
    }

    [Fact]
    public async Task McpCall_ToolThatHandlesAnInnerToolsError_IsNotFlagged()
    {
        var result = await Call(() => ToolRunner.RunAsync<object>(async () =>
        {
            var inner = await Fail(new ArgumentException("inner"));
            return new { inner_said = inner };
        }));
        Assert.NotEqual(true, result.IsError);
    }

    [Fact]
    public async Task McpCall_UsesTheSerializedByteBudget()
    {
        Task<string> Run(string text) => ToolRunner.RunAsync<object>(() => Task.FromResult<object?>(text));
        var atLimit = await Call(() => Run(new string('a', ToolOutput.ByteBudget - 2)));
        var json = Assert.IsType<TextContentBlock>(Assert.Single(atLimit.Content)).Text;
        Assert.Equal(ToolOutput.ByteBudget, Encoding.UTF8.GetByteCount(json));
        Assert.NotEqual(true, atLimit.IsError);

        var escaped = await Call(() => Run(string.Concat(Enumerable.Repeat("🌌", 700))));
        Assert.True(escaped.IsError);
        Assert.Equal(ToolOutput.OversizedMessage, Assert.IsType<TextContentBlock>(Assert.Single(escaped.Content)).Text);
        Assert.True(Encoding.UTF8.GetByteCount(await Run(new string('a', ToolOutput.ByteBudget))) > ToolOutput.ByteBudget);
    }

    [Fact]
    public async Task McpCall_BoundsPlainAndStructuredErrors()
    {
        var name = string.Concat(Enumerable.Repeat("🌌", 3000));
        var failed = await Call(() => ToolRunner.RunAsync<object>(
            () => throw new ArgumentException($"Unknown pilot {name}."), errorPayload: _ => new { unknown = name }));
        var message = Assert.IsType<TextContentBlock>(Assert.Single(failed.Content)).Text;
        Assert.True(failed.IsError);
        Assert.StartsWith("Invalid parameter: Unknown pilot ", message);
        Assert.EndsWith(" …", message);
        Assert.DoesNotContain("\uFFFD", message);
        Assert.True(Encoding.UTF8.GetByteCount(message) <= ToolOutput.ByteBudget);

        var miss = await ToolRunner.RunAsync<object>(() => Task.FromResult<object?>(null), notFoundMessage: name);
        using var payload = JsonDocument.Parse(miss);
        Assert.Equal("not_found", payload.RootElement.GetProperty("status").GetString());
        Assert.True(Encoding.UTF8.GetByteCount(miss) <= ToolOutput.ByteBudget);
    }

    [Fact]
    public async Task Cancellation_PropagatesWhileServiceTimeoutIsAnError()
    {
        using var canceled = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ToolRunner.RunAsync<object>(() =>
        {
            canceled.Cancel();
            return Task.FromCanceled<object?>(canceled.Token);
        }, cancellationToken: canceled.Token));

        Assert.True((await Call(() => Fail(new TaskCanceledException()))).IsError);
    }
}
