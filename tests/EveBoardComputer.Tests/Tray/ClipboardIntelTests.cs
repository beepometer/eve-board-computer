using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

public sealed class ClipboardIntelTests
{
    [Theory]
    [InlineData(100u, 100u, true, true)]
    [InlineData(100u, 200u, true, false)]
    [InlineData(100u, 0u, true, false)]
    [InlineData(100u, 100u, false, false)]
    public void AutomaticAnalysis_RequiresTheForegroundEveProcessToOwnTheClipboard(
        uint foreground, uint owner, bool isEve, bool automaticallyAnalyze)
    {
        Assert.Equal(automaticallyAnalyze, ClipboardIntel.CanReadAutomatically(foreground, owner, pid => pid == 100 && isEve));
    }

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
    public void EftFit_IsRecognisedButNotAnnounced()
        => Assert.Equal(ClipboardIntel.Kind.Fit, ClipboardIntel.Classify("[Confessor, Abyssal T2 Pulse]\nSmall Focused Pulse Laser II"));

    [Theory]
    [InlineData("just one name")]
    [InlineData("Some sentence with punctuation, like this! And more?\nAnother line here, also long enough to be prose.")]
    [InlineData("https://zkillboard.com/kill/1/\nhttps://zkillboard.com/kill/2/")]
    [InlineData("")]
    public void OtherText_IsIgnored(string text)
        => Assert.Equal(ClipboardIntel.Kind.None, ClipboardIntel.Classify(text));
}
