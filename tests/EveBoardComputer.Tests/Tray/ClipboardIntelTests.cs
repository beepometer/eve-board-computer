using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

[Trait("Platform", "Windows")]
public sealed class ClipboardIntelTests
{
    [Theory]
    [InlineData("EVE - Demo Pilot", "Demo Pilot", true)]
    [InlineData("EVE - Other Pilot", "Demo Pilot", false)]
    [InlineData("EVE", "Demo Pilot", false)]
    [InlineData("EVE - Demo Pilot", null, false)]
    public void AutomaticAnalysis_RequiresTheFollowedPilotWindowTitle(string title, string? pilot, bool matches)
        => Assert.Equal(matches, ClipboardIntel.IsPilotWindow(title, pilot));

    [Theory]
    [InlineData(41u, 42u, false, false)]
    [InlineData(41u, 41u, true, true)]
    [InlineData(41u, 41u, false, true)]
    public void AutomaticAnalysis_RequiresTheValidatedSequenceAcrossRead(uint validated, uint current, bool replacedDuringRead, bool readExpected)
    {
        const string names = "Test Pilot\nSome Pilot";
        bool read = false;
        var (text, error) = ClipboardIntel.ReadClipboard(validated, () => current, () =>
        {
            read = true;
            if (replacedDuringRead) current++;
            return names;
        });

        Assert.Equal(readExpected, read);
        bool stable = !replacedDuringRead && validated == current;
        Assert.Equal(stable ? names : null, text);
        Assert.Equal(stable ? null : "Clipboard changed", error);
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
    public void HullCountsShowFiveHullTypesAndTheRemainingIdentifiedShips()
    {
        var sde = new EveBoardComputer.Sde.SdeLite();
        sde.Groups[1] = new("Frigate", 6);
        sde.Groups[2] = new("Scanner Probe", 90);
        sde.Types[10] = new("Combat Scanner Probe", 2, true, 1);
        for (var i = 1; i <= 7; i++) sde.Types[i] = new($"Hull {i}", 1, true, 1);
        sde.Index();
        var rows = Enumerable.Range(1, 7).Select(i => $"Contact {i}\tHull {i}\t-")
            .Concat(["1\tSecond contact\tLocalized hull\t-", "999\tThird contact\tHull 1\t-",
                "10\tProbe\tHull 2\t-", "Unknown\tUnclassified\t-"]);

        Assert.Equal(["3 × Hull 1", "1 × Hull 2", "1 × Hull 3", "1 × Hull 4", "1 × Hull 5", "2 other identified ships"],
            ClipboardIntel.DScanShipLines(string.Join("\n", rows), sde));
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
