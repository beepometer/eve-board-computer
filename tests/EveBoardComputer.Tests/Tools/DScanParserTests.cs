using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class DScanParserTests
{
    [Fact]
    public void Parse_ReadsBothColumnLayouts_AndSkipsJunk()
    {
        var text = "12345\tBob's Rifter\tRifter\t1,234 km\r\n"
                   + "Customs Office (Jita IV)\tCustoms Office\t2.5 AU\n"
                   + "just some text\n"
                   + "\n"
                   + "Scanner Probe\tCombat Scanner Probe\t-\n";
        var entries = DScanParser.Parse(text);

        Assert.Equal(3, entries.Count);
        Assert.Equal(new DScanParser.Entry("Bob's Rifter", "Rifter", 1234), entries[0]);
        Assert.Equal("Customs Office", entries[1].Type);
        Assert.Equal(2.5 * DScanParser.KmPerAu, entries[1].Km!.Value, 1);
        Assert.Null(entries[2].Km);
    }

    [Theory]
    [InlineData("1 234 km", 1234.0)]
    [InlineData("800 m", 0.8)]
    [InlineData("3.2 au", 3.2 * DScanParser.KmPerAu)]
    [InlineData("", null)]
    [InlineData("far", null)]
    public void ParseDistance_HandlesClientNumberFormats(string text, double? km)
    {
        var v = DScanParser.ParseDistance(text);
        if (km is null) Assert.Null(v);
        else Assert.Equal(km.Value, v!.Value, 1);
    }

    [Fact]
    public void ScanMemory_UsesTheSameParser()
    {
        var memory = new ScanMemory();
        var t0 = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        memory.Scan("1\tHunter\tSabre\t10 AU", t0);
        var diff = memory.Scan("1\tHunter\tSabre\t2 AU\n2\tProbe\tCombat Scanner Probe\t-", t0.AddSeconds(4));
        var closing = Assert.Single(diff.Closing);
        Assert.Equal("Sabre", closing.Type);
        Assert.Equal(2, closing.AuPerSecond);
        Assert.True(diff.CombatProbes);
    }
}
