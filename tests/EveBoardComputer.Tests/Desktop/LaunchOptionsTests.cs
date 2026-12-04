using EveBoardComputer.Setup;

namespace EveBoardComputer.Tests.Desktop;

public sealed class LaunchOptionsTests
{
    [Theory]
    [InlineData(true, false, "", "Desktop")]
    [InlineData(true, true, "", "Mcp")]
    [InlineData(false, false, "", "Computer")]
    [InlineData(false, true, "", "Mcp")]
    [InlineData(false, true, "--desktop", "Desktop")]
    [InlineData(true, true, "--computer", "Computer")]
    [InlineData(true, true, "--pair-phone", "PairPhone")]
    [InlineData(true, false, "--mcp", "Mcp")]
    public void ExplicitModesAndStdinSelectTheHost(bool graphical, bool redirected, string flag, string expected)
        => Assert.Equal(expected, LaunchOptions.Parse(flag == "" ? [] : [flag], graphical, redirected).Mode.ToString());

    [Fact]
    public void EngineAndRenderFlagsAreSeparateFromConfiguration()
    {
        var engine = LaunchOptions.Parse(["--computer", "--on-demand", "--Computer:DataPath", "my data"], true, true);
        Assert.True(engine.OnDemand);
        Assert.Equal(["--Computer:DataPath", "my data"], engine.Configuration);
        var render = LaunchOptions.Parse(["--render-desktop", "my shots"], false, true);
        Assert.Equal("my shots", render.Folder);
        Assert.Equal(LaunchMode.RenderDesktop, render.Mode);
        Assert.Throws<ArgumentException>(() => LaunchOptions.Parse(["--render-desktop"], true, false));
        Assert.Throws<ArgumentException>(() => LaunchOptions.Parse(["--unknown"], true, false));
    }
}
