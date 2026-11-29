using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

/// <summary>The typed d-scan and pilot results the clipboard intel speaks from.</summary>
public sealed class IntelServiceTests
{
    private static readonly Lazy<SdeLite> Sde = new(() =>
        new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) }, NullLogger<SdeService>.Instance).GetAsync().GetAwaiter().GetResult());

    [SdeTheory]
    [InlineData("1\tNaglfar\tNaglfar\t3.4 AU\n2\tSabre\tSabre\t1 AU", DScanVerdict.Capitals, true)]
    [InlineData("1\tSabre\tSabre\t1 AU\n2\tRifter\tRifter\t20 km", DScanVerdict.Bubbles, true)]
    [InlineData("1\tArazu\tArazu\t2 AU\n2\tRifter\tRifter\t20 km", DScanVerdict.Cloaky, true)]
    [InlineData("1\tRifter\tRifter\t20 km\n2\tKestrel\tKestrel\t2 AU", DScanVerdict.Quiet, false)]
    [InlineData("1\tMoon\tMoon\t2 AU", DScanVerdict.NoShips, false)]
    public void DScan_VerdictAndUrgency_AreTyped(string scan, DScanVerdict verdict, bool urgent)
    {
        var r = DScanAnalyzer.Analyze(scan, Sde.Value);
        Assert.Equal(verdict, r.Verdict);
        Assert.Equal(urgent, r.Urgent);
    }

    [SdeFact]
    public void DScan_FifteenShips_IsAFleet()
    {
        var scan = string.Join("\n", Enumerable.Range(1, 15).Select(i => $"{i}\tRifter\tRifter\t{i} AU"));
        var r = DScanAnalyzer.Analyze(scan, Sde.Value);
        Assert.Equal(DScanVerdict.FleetSized, r.Verdict);
        Assert.StartsWith("Fleet-sized presence (15 ships)", r.Read);
        Assert.True(r.Urgent);
    }

    [Fact]
    public void Pilot_RedListAndStanding_MakeThemDangerous()
    {
        var p = new PilotIntel(1, "Kador Zealot", 2, null, -5, false) { RedListed = true };
        Assert.True(p.Dangerous);
        Assert.Equal("dangerous", p.Threat);
        Assert.Contains("RED LIST", p.Flags);

        var friend = new PilotIntel(2, "Blue", 3, null, 5, false) { RedListed = true };
        Assert.False(friend.Dangerous);
        Assert.Equal("friendly", friend.Threat);
    }
}
