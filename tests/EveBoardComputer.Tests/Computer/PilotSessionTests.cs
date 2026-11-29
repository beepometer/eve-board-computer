using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

/// <summary>Lines as the 2026 client writes them (travel lines verified on a live install).</summary>
public sealed class PilotSessionTests
{
    [Fact]
    public void Undock_Jump_Autopilot_AreTracked()
    {
        var s = new PilotSession();
        var e1 = s.Feed("[ 2026.11.28 23:05:10 ] (None) Undocking from Amarr VIII (Oris) - Emperor Family Academy to Amarr solar system.");
        Assert.Equal("undocked", Assert.Single(e1).Kind);
        Assert.Equal(PilotSession.Where.InSpace, s.State);
        Assert.Equal("Amarr", s.System);

        s.Feed("[ 2026.11.28 23:05:20 ] (notify) Autopilot engaged");
        Assert.True(s.Autopilot);
        var jump = s.Feed("[ 2026.11.28 23:06:40 ] (None) Jumping from Amarr to Ashab");
        Assert.Equal("jumped", Assert.Single(jump).Kind);
        Assert.Equal("Ashab", s.System);

        var arrived = s.Feed("[ 2026.11.28 23:09:02 ] (notify) Autopilot disabled - Waypoint reached");
        Assert.Equal("arrived", Assert.Single(arrived).Kind);
        Assert.False(s.Autopilot);
    }

    [Fact]
    public void Ratting_ProducesASessionReport_WhenTheLogGoesQuiet()
    {
        var s = new PilotSession();
        s.Feed("[ 2026.11.29 12:00:00 ] (None) Undocking from Hek VIII - Moon 12 - Boundless Creation Factory to Hek solar system.");
        s.Feed("[ 2026.11.29 12:05:00 ] (combat) <color=0xffcc0000><b>120</b> <color=0x77ffffff><font size=10>from</font> <b><color=0xffffffff>Guristas Despoiler</b><font size=10><color=0x77ffffff> - Smashes");
        s.Feed("[ 2026.11.29 12:05:01 ] (combat) <color=0xff00ffff><b>310</b> <color=0x77ffffff><font size=10>to</font> <b><color=0xffffffff>Guristas Despoiler</b><font size=10><color=0x77ffffff> - Small Focused Pulse Laser II - Penetrates");
        s.Feed("[ 2026.11.29 12:20:00 ] (bounty) <font size=12><b><color=0xff00aa00>1,250,000 ISK</b> added to next bounty payout");
        s.Feed("[ 2026.11.29 12:30:00 ] (bounty) 750,000 ISK added to next bounty payout");

        Assert.True(s.InCombat(new DateTime(2026, 11, 29, 12, 5, 20, DateTimeKind.Utc)));
        var running = s.Current(new DateTime(2026, 11, 29, 12, 30, 0, DateTimeKind.Utc))!;
        Assert.Equal(2_000_000, running.BountyIsk);
        Assert.Equal(120, running.DamageTaken);
        Assert.Equal(310, running.DamageDealt);
        Assert.Equal("Guristas Despoiler", running.TopAttacker);

        var ended = s.Tick(new DateTime(2026, 11, 29, 12, 55, 0, DateTimeKind.Utc));
        var report = Assert.Single(ended).Session!;
        Assert.Equal(4_000_000, report.IskPerHour!.Value, 0); // 2M in 30 min
        Assert.Null(s.Current(new DateTime(2026, 11, 29, 12, 55, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void TravelOnly_EndsWithoutAReport()
    {
        var s = new PilotSession();
        s.Feed("[ 2026.11.29 12:00:00 ] (None) Jumping from Amarr to Ashab");
        Assert.Empty(s.Tick(new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void SpokenReport_ComparesWithUsual()
    {
        var r = new PilotSession.Report(new DateTime(2026, 11, 29, 12, 0, 0), new DateTime(2026, 11, 29, 13, 0, 0), "Hek",
            30_000_000, 3, 4200, 90000, "Guristas Despoiler [NPC]", 4, 0, 500);

        var text = PilotSession.Speak(r, usualIskPerHour: 20_000_000);

        Assert.Contains("60 minutes", text);
        Assert.Contains("30 million ISK in bounties", text);
        Assert.Contains("above your usual", text);
        Assert.Contains("mostly from Guristas Despoiler", text);
    }

    [Theory]
    [InlineData("20261128_230352_90000001.txt", 90000001L)]
    [InlineData("20261128_230322.txt", null)]
    public void GamelogFileName_GivesTheCharacter(string file, long? id)
        => Assert.Equal(id, EveBoardComputer.Logs.EveLogService.GameLogCharacterId(file));
}
