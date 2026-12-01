#if WINDOWS
using EveBoardComputer.Tray;
#endif
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.WebUi;

public sealed class WebUiScriptTests
{
#if WINDOWS
    [Fact]
    [Trait("Platform", "Windows")]
    public void PairingDirectionsPointToTheDesktopPhoneSection()
    {
        const string section = "Phone";
        Assert.Contains(section, MainWindow.SettingsSections);
        using var stream = typeof(WebUiEndpoints).Assembly.GetManifestResourceStream("webui/index.html");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        Assert.Contains($"Settings → {section} → Pair phone", reader.ReadToEnd(), StringComparison.Ordinal);
    }

#endif

    [Fact]
    public void TheAppScript_IsShipped()
    {
        using var stream = typeof(WebUiEndpoints).Assembly.GetManifestResourceStream("webui/app.js");
        Assert.NotNull(stream);
    }
}
