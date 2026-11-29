using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

public sealed class ClipboardIntelTests
{
    [Theory]
    [InlineData("EVE - Demo Pilot", "Demo Pilot", true)]
    [InlineData("EVE - Other Pilot", "Demo Pilot", false)]
    [InlineData("EVE", "Demo Pilot", false)]
    [InlineData("EVE - Demo Pilot", null, false)]
    public void AutomaticAnalysis_RequiresTheFollowedPilotWindowTitle(string title, string? pilot, bool matches)
        => Assert.Equal(matches, ClipboardIntel.IsPilotWindow(title, pilot));

    [Fact]
    public void LocalMemberList_IsRecognised()
        => Assert.Equal(ClipboardIntel.Kind.Local, ClipboardIntel.Classify("Test Pilot\r\nSome Pilot\r\nA'kira Ten-Sho\r\nX.Y. Zed"));

    [Fact]
    public void DScan_IsRecognised()
    {
        const string scan = "11176\tCrow\tCrow\t1,234 km\n12011\tVagabond\tVagabond\t4.2 AU\n29984\tTengu\tTengu\t-";
        Assert.Equal(ClipboardIntel.Kind.DScan, ClipboardIntel.Classify(scan));
    }

    [Fact]
    public void ProbeScanner_IsRecognised()
    {
        const string probe = "ABC-123\tCosmic Signature\tWormhole\tUnstable Wormhole\t100.0%\t4.32 AU\nDEF-456\tCosmic Signature\t\t\t0.0%\t12.1 AU";
        Assert.Equal(ClipboardIntel.Kind.Probe, ClipboardIntel.Classify(probe));
    }

    [Fact]
    public void EftFit_IsIgnored()
        => Assert.Equal(ClipboardIntel.Kind.None, ClipboardIntel.Classify("[Confessor, Abyssal T2 Pulse]\nSmall Focused Pulse Laser II"));

    [Theory]
    [InlineData("just one name")]
    [InlineData("100\tStiletto\tStiletto\t... AU")]
    [InlineData("100\tStiletto\tStiletto\t1.2 AU\nAn unrelated line")]
    [InlineData("Not a probe\tCosmic Signature\tWormhole\tWormhole\t100%\t4 AU")]
    [InlineData("Some sentence with punctuation, like this! And more?\nAnother line here, also long enough to be prose.")]
    [InlineData("https://zkillboard.com/kill/1/\nhttps://zkillboard.com/kill/2/")]
    [InlineData("")]
    public void OtherText_IsIgnored(string text)
        => Assert.Equal(ClipboardIntel.Kind.None, ClipboardIntel.Classify(text));
}
