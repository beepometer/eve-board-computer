using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class FightCoachTests
{
    [Fact]
    public void ReviewSummarizesNpcDamageAndDoesNotClassifyPlayersByName()
    {
        var at = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        FightState.Attacker[] attackers =
        [
            new("Pithum Nullifier", null, false, 600, at, 3, 0),
            new("Demo Guristas Pilot", "Comet", true, 400, at, 1, 0)
        ];
        Assert.Equal("60% from Guristas (kinetic and thermal)", FightCoach.IncomingFaction(attackers, null));
        Assert.Null(FightCoach.IncomingFaction([attackers[1]], null));
    }
}
