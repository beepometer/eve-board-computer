using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

/// <summary>The board computer's duel call: what the fight tells the duel model, and what it says (#37).</summary>
public sealed class DuelCallTests
{
    private static readonly DateTime T0 = new(2026, 11, 28, 21, 6, 30, DateTimeKind.Utc);

    [Fact]
    public void Context_TakesOtherPlayers_Local_AndTheirWeaponAndBiggestHit()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        string L(int s, string text) => $"[ {T0.AddSeconds(s):yyyy.MM.dd HH:mm:ss} ] (combat) {text}";
        replay.Time.SetUtcNow(T0.AddSeconds(6));
        replay.GameLog.HandleCombat(L(1, "187 from Hostile Pilot[RDLN](Sabre) - 200mm AutoCannon II - Hits"));
        replay.GameLog.HandleCombat(L(2, "Hostile Pilot[RDLN](Sabre) misses you completely - 200mm AutoCannon II"));
        replay.GameLog.HandleCombat(L(3, "211 from Hostile Pilot[RDLN](Sabre) - 200mm AutoCannon II - Wrecks"));
        replay.GameLog.HandleCombat(L(4, "64 from Hostile Pilot[RDLN](Sabre) - Warrior II - Hits"));
        replay.GameLog.HandleCombat(L(5, "95 from Wingman Two[RDLN](Hound) - Bane Torpedo - Hits"));
        replay.Get<ScanMemory>().Local(["Hostile Pilot", "Wingman Two", "Demo Pilot"], ReplayEngine.Nourvukaiken, T0);

        var context = replay.GameLog.DuelContext("Hostile Pilot");

        Assert.Equal(1, context.OthersInFight); // the Hound
        Assert.Equal(["Demo Pilot", "Hostile Pilot", "Wingman Two"], context.Local);
        Assert.Equal(new DuelModel.Observed("200mm AutoCannon II", 211), context.Seen);
        var fire = replay.GameLog.Fight.FireOf("Hostile Pilot")!;
        Assert.Equal((3, 1), (fire.Hits, fire.Misses));

        // Someone who has not shot yet; Local from another system is not this one's
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var quiet = replay.GameLog.DuelContext("Nobody");
        Assert.Null(quiet.Seen);
        Assert.Null(quiet.Local);
    }
}
