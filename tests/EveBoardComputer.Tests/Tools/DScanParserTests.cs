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
    public void ScanMemory_ReportsAdditionsOnlyWithinScope()
    {
        var memory = new ScanMemory();
        var scope = new ScanMemory.Scope(1, 30002187);
        var t0 = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var first = DScanParser.Parse("1\tHunter\tSabre\t10 AU");
        var next = DScanParser.Parse("1\tHunter\tSabre\t2 AU\n2\tProbe\tCombat Scanner Probe\t-");
        Assert.Empty(memory.Scan(scope, first, t0));
        Assert.Empty(memory.Scan(scope with { PilotId = 2 }, next, t0.AddSeconds(2)));
        Assert.Empty(memory.Scan(scope with { SystemId = 30000142 }, next, t0.AddSeconds(3)));
        Assert.Equal(["Combat Scanner Probe"], memory.Scan(scope, next, t0.AddSeconds(4)));
        Assert.Empty(memory.Scan(scope, first, t0.AddSeconds(1)));
        Assert.Empty(memory.Scan(scope, next, t0.AddSeconds(5)));
    }
}
