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
    public async Task McpCall_ToolBuiltOnAFailingTool_PassesItsMessageOn()
    {
        var result = await Call(() => ToolRunner.RunAsync<object>(async () =>
        {
            using var doc = ToolRunner.ParseOutput(await Fail(new NotLoggedInException("Log in first.")));
            return new { };
        }));
        Assert.True(result.IsError);
        Assert.Equal("Log in first.", ((TextContentBlock)result.Content[0]).Text);
    }

    [Fact]
    public void ParseOutput_ReadsJson()
    {
        using var doc = ToolRunner.ParseOutput("{\"a\":1}");
        Assert.Equal(1, doc.RootElement.GetProperty("a").GetInt32());
    }
}
