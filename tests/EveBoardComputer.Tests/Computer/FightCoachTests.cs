using EveBoardComputer.Computer;
using EveBoardComputer.Logs;

namespace EveBoardComputer.Tests.Computer;

public sealed class FightCoachTests
{
    private static readonly DateTime T = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    private static List<LogLine> Fight(int glancing, int good, int incomingFromPithi)
    {
        var lines = new List<LogLine>();
        for (var i = 0; i < glancing; i++) lines.Add(new(T.AddSeconds(i), "combat", null, "40 to Pithi Arrogator - Small Focused Pulse Laser II - Glances Off"));
        for (var i = 0; i < good; i++) lines.Add(new(T.AddSeconds(i), "combat", null, "120 to Pithi Arrogator - Small Focused Pulse Laser II - Smashes"));
        for (var i = 0; i < incomingFromPithi; i++) lines.Add(new(T.AddSeconds(i), "combat", null, "30 from Pithi Arrogator - Hits"));
        return lines;
    }

    [Theory]
    [InlineData("Pithi Arrogator", "Guristas")]
    [InlineData("Corpii Herald", "Blood Raiders")]
    [InlineData("Centii Loyal Servant", "Sansha")]
    [InlineData("Gistii Hijacker", "Angel Cartel")]
    [InlineData("Coreli Guardian Agent", "Serpentis")]
    [InlineData("Some Pilot [CORP](Rifter)", null)]
    public void Npcs_AreRecognisedByName(string attacker, string? faction)
        => Assert.Equal(faction, FightCoach.FactionOf(attacker));

    [Fact]
    public void GlancingHits_And_ATankHint()
    {
        var review = FightCoach.Analyze(GamelogAnalyzer.Analyze(Fight(glancing: 8, good: 6, incomingFromPithi: 10)));

        Assert.Equal("Guristas", review.TankAgainst);
        Assert.Equal(100, review.IncomingByFaction.Single().Share);
        Assert.True(review.WeakHitShare > 50);
        Assert.Contains(review.Advice, a => a.Contains("enemy='Guristas'"));
        Assert.Contains(review.Advice, a => a.Contains("glanced"));
        Assert.Equal("Mostly Guristas: kinetic and thermal damage. 57 percent of your hits were glancing.", FightCoach.Spoken(review));
    }

    [Fact]
    public void CleanFight_SaysSo()
    {
        var review = FightCoach.Analyze(GamelogAnalyzer.Analyze(Fight(glancing: 0, good: 15, incomingFromPithi: 0)));

        Assert.Equal(["Clean fight: good application and no tank pressure worth changing the fit for."], review.Advice);
        Assert.Null(FightCoach.Spoken(review));
    }
}
