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
    [InlineData("19722\tNaglfar\tNaglfar\t3.4 AU\n22456\tSabre\tSabre\t1 AU", DScanVerdict.Capitals, true)]
    [InlineData("22456\tSabre\tSabre\t1 AU\n587\tRifter\tRifter\t20 km", DScanVerdict.Bubbles, true)]
    [InlineData("11969\tArazu\tArazu\t2 AU\n587\tRifter\tRifter\t20 km", DScanVerdict.Cloaky, true)]
    [InlineData("587\tRifter\tRifter\t20 km\n602\tKestrel\tKestrel\t2 AU", DScanVerdict.Quiet, false)]
    [InlineData("14\tMoon\tMoon\t2 AU", DScanVerdict.NoShips, false)]
    public void DScan_VerdictAndUrgency_AreTyped(string scan, DScanVerdict verdict, bool urgent)
    {
        var r = DScanAnalyzer.Analyze(scan, Sde.Value);
        Assert.Equal(verdict, r.Verdict);
        Assert.Equal(urgent, r.Urgent);
    }

    [SdeFact]
    public void DScan_FifteenShips_IsAFleet()
    {
        var scan = string.Join("\n", Enumerable.Range(1, 15).Select(i => $"587\tRifter\tRifter\t{i} AU"));
        var r = DScanAnalyzer.Analyze(scan, Sde.Value);
        Assert.Equal(DScanVerdict.FleetSized, r.Verdict);
        Assert.StartsWith("Fleet-sized presence (15 ships)", r.Read);
        Assert.True(r.Urgent);
    }

    private static SdeLite ScanMap()
    {
        var sde = new SdeLite
        {
            Groups = { [1] = new("Mobile Warp Disruptor", 22), [2] = new("Interceptor", 6) },
            Types = { [10] = new("Mobile Large Warp Disruptor I", 1, true, 1), [20] = new("Stiletto", 2, true, 1) }
        };
        sde.Index();
        return sde;
    }

    [Theory]
    [InlineData("Mobile Large Warp Disruptor I", DScanVerdict.Bubbles, 0, "warp bubble deployed", "Warp bubble deployed.")]
    [InlineData("Stiletto", DScanVerdict.Tackle, 1, "fast tackle", "Fast tackle on scan.")]
    public void BubbleOrTackleAloneIsAnUrgentHazard(string type, DScanVerdict verdict, int ships, string threat, string headline)
    {
        var result = DScanAnalyzer.Analyze($"{type}\t{type}\t100 km", ScanMap());

        Assert.Equal((verdict, ships, headline), (result.Verdict, result.Ships, result.Read));
        Assert.True(result.Urgent);
        Assert.Equal(threat, Assert.Single(result.Threats).Threat);
    }

    [Fact]
    public void NearbyShipsUseTheDocumentedDistanceCutoff()
    {
        var result = DScanAnalyzer.Analyze("A\tStiletto\t999,999 km\nB\tStiletto\t1,000,000 km\nC\tStiletto\t1,000,001 km", ScanMap());

        Assert.Equal(3, result.Ships);
        Assert.Equal(1, result.NearbyShips);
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
