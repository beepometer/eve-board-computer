using EveBoardComputer.Computer;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Computer;

/// <summary>The fight path's cost: advice throttled, capacitor advanced incrementally, one shared snapshot (issue #23).</summary>
public sealed class FightThrottleTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private static readonly double[][] Flat = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];

    private static readonly Dictionary<string, NpcInfo> Npcs = new()
    {
        ["Corpii Herald"] = new(1, "Corpii Herald", "Frigate", [8, 8, 0, 0], 10_000, 2500, 400, 40, [300, 300, 300], Flat, Scram: true, Web: false, Neut: false, Jam: false, 10_000),
        ["Corpum Arch Engraver"] = new(2, "Corpum Arch Engraver", "Cruiser", [30, 30, 0, 0], 20_000, 6000, 300, 120, [1500, 1500, 1500], Flat, false, false, false, false, 40_000),
    };

    private static FightState New() => new()
    {
        Ship = new FightState.ShipProfile("Confessor", 500, 1000, 900, 30, 0, 5, CapCapacity: 500, CapRechargeSeconds: 200, CapUsagePerSecond: 8, DamageMix: [0.5, 0.5, 0, 0]),
        Npcs = n => Npcs.GetValueOrDefault(n)
    };

    private static List<FightState.Call> Feed(FightState f, int second, string text, double nowOffset = 0)
        => f.Feed($"[ {T0.AddSeconds(second):yyyy.MM.dd HH:mm:ss} ] (combat) {text}", T0.AddSeconds(second + nowOffset));

    [Fact]
    public void Advice_RunsAtMostFourTimesASecond_HoweverManyLinesArrive()
    {
        var f = New();
        for (var i = 0; i < 40; i++)
            Feed(f, 0, "20 from Corpii Herald - Hits");
        Assert.Equal(1, f.AdviceRuns);
        Assert.True(FightState.AdviceInterval >= TimeSpan.FromMilliseconds(250) && FightState.AdviceInterval <= TimeSpan.FromMilliseconds(500));
        // The lines held back are owed one run, no more
        f.Tick(T0 + FightState.AdviceInterval);
        f.Tick(T0 + FightState.AdviceInterval * 2);
        Assert.Equal(2, f.AdviceRuns);
    }

    [Fact]
    public void AHeldBackCall_ComesOnTheNextTick_WithinOneInterval()
    {
        var f = New();
        Feed(f, 0, "60 from Corpum Arch Engraver - Hits");
        Feed(f, 0, "15 from Corpii Herald - Hits");
        Feed(f, 1, "Warp scramble attempt from Corpii Herald to you!");
        Feed(f, 5, "40 from Corpii Herald - Hits");
        // In the same read as the line above: the advice is throttled, the kill order call is owed
        var calls = Feed(f, 5, "120 to Corpum Arch Engraver - Small Focused Pulse Laser II - Hits");
        Assert.DoesNotContain(calls, c => c.Speech.StartsWith("Primary"));
        Assert.Empty(f.Tick(T0.AddSeconds(5) + FightState.AdviceInterval / 2)); // not yet due
        var later = f.Tick(T0.AddSeconds(5) + FightState.AdviceInterval);
        Assert.Contains(later, c => c.Speech.StartsWith("Primary Corpii Herald"));
        Assert.Empty(f.Tick(T0.AddSeconds(6))); // said once
    }

    [Fact]
    public void Tick_OutsideAFight_DoesNothing()
    {
        var f = New();
        Assert.Empty(f.Tick(T0));
        Feed(f, 0, "20 from Corpii Herald - Hits");
        Feed(f, 0, "20 from Corpii Herald - Hits");
        Assert.Empty(f.Tick(T0.AddMinutes(5))); // the fight ended: nothing owed is said late
        Assert.Equal(1, f.AdviceRuns);
    }

    /// <summary>The capacitor replay as it was: from fight start, every time.</summary>
    private static (double Pct, double? Left) Reference(FightState.ShipProfile s, int elapsed, double neuted)
    {
        double Regen(double c) => 10 * s.CapCapacity / s.CapRechargeSeconds * (Math.Sqrt(Math.Clamp(c, 0, 1)) - Math.Clamp(c, 0, 1));
        var cap = s.CapCapacity;
        for (var t = 0; t < elapsed; t++)
            cap = Math.Clamp(cap + Regen(cap / s.CapCapacity) - s.CapUsagePerSecond, 0, s.CapCapacity);
        cap = Math.Max(0, cap - neuted);
        double? left = null;
        var c2 = cap;
        for (var t = 0; t < 600; t++)
        {
            c2 += Regen(c2 / s.CapCapacity) - s.CapUsagePerSecond - (neuted > 0 ? neuted / Math.Max(10, elapsed) : 0);
            if (c2 <= 0) { left = t; break; }
        }
        return (Math.Round(cap / s.CapCapacity * 100), left);
    }

    [Fact]
    public void Capacitor_AdvancesIncrementally_WithTheSameNumbersAsAFullReplay()
    {
        var f = New();
        var ship = f.Ship!;
        Feed(f, 0, "20 from Corpii Herald - Hits");
        var steps0 = f.CapSteps;
        for (var s = 1; s <= 300; s++)
        {
            if (s == 40) Feed(f, s, "150 GJ energy neutralized Corpii Herald - Small Energy Neutralizer");
            var cap = f.Cap(T0.AddSeconds(s))!.Value;
            var neuted = s >= 40 ? 150 : 0;
            Assert.Equal(Reference(ship, s, neuted), (cap.Pct, cap.SecondsLeft));
        }
        // 300 seconds of fight cost 300 simulated seconds, not 1 + 2 + … + 300
        Assert.InRange(f.CapSteps - steps0, 300, 301);
    }

    [Fact]
    public void Capacitor_ReplaysFromTheStart_ForANewFit_OrAnEarlierMoment()
    {
        var f = New();
        Feed(f, 0, "20 from Corpii Herald - Hits");
        f.Cap(T0.AddSeconds(30));
        Assert.Equal(Reference(f.Ship!, 10, 0), f.Cap(T0.AddSeconds(10))!.Value);
        f.Ship = f.Ship! with { CapUsagePerSecond = 2 };
        Assert.Equal(Reference(f.Ship, 30, 0), f.Cap(T0.AddSeconds(30))!.Value);
    }

    [Fact]
    public void SharedSnapshot_IsRebuiltAboutOnceASecond()
    {
        Assert.False(BoardComputer.FightSnapshotStale(T0, T0.AddMilliseconds(500)));
        Assert.True(BoardComputer.FightSnapshotStale(T0, T0.AddMilliseconds(900)));
        Assert.True(BoardComputer.FightSnapshotStale(T0, T0.AddSeconds(-1))); // clock went back
    }
}
