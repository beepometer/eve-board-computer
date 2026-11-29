using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.WebUi;

public sealed class WebUiScriptTests
{
    [Fact]
    public void TheAppScript_IsShipped()
    {
        using var stream = typeof(WebUiEndpoints).Assembly.GetManifestResourceStream("webui/app.js");
        Assert.NotNull(stream);
    }
}
