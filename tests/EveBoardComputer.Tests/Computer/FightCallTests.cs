using EveBoardComputer.Computer;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Computer;

/// <summary>What FightState calls out during a fight: contacts and waves, kills, kill order, grazing hits, capacitor.</summary>
public sealed class FightCallTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private static readonly double[][] Flat = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];

    private static readonly Dictionary<string, NpcInfo> Npcs = new()
    {
        ["Corpii Herald"] = new(1, "Corpii Herald", "Frigate", [8, 8, 0, 0], 10_000, 2500, 400, 40, [300, 300, 300], Flat, Scram: true, Web: false, Neut: false, Jam: false, 10_000),
        ["Corpum Arch Engraver"] = new(2, "Corpum Arch Engraver", "Cruiser", [30, 30, 0, 0], 20_000, 6000, 300, 120, [1500, 1500, 1500], Flat, false, false, false, false, 40_000),
        ["Corpii Collector"] = new(3, "Corpii Collector", "Frigate", [3, 3, 0, 0], 8000, 2000, 450, 35, [200, 200, 200], Flat, false, false, Neut: true, Jam: false, 8000),
    };

    private static FightState New() => new()
    {
        Ship = new FightState.ShipProfile("Confessor", 500, 1000, 900, 30, 0, 5, CapCapacity: 500, CapRechargeSeconds: 200, CapUsagePerSecond: 8, /* more than peak recharge (6.25/s): not cap stable */ DamageMix: [0.5, 0.5, 0, 0]),
        Npcs = n => Npcs.GetValueOrDefault(n)
    };

    private static List<FightState.Call> Feed(FightState f, double second, string text)
        => f.Feed($"[ {T0.AddSeconds(second):yyyy.MM.dd HH:mm:ss} ] (combat) {text}", T0.AddSeconds(second));

    [Fact]
    public void FirstNames_AreAnnouncedAsContact_WithTheirEwar()
    {
        var f = New();
        Feed(f, 0, "20 from Corpii Herald - Hits");
        Feed(f, 1, "40 from Corpum Arch Engraver - Hits");
        var calls = Feed(f, 4, "20 from Corpii Herald - Hits");
        var c = Assert.Single(calls, x => x.Text.StartsWith("Contact"));
        Assert.Contains("Corpii Herald scrams", c.Text);
        Assert.Contains("Corpum Arch Engraver", c.Text);
        // A later group of new names is a new wave
        Feed(f, 20, "10 from Corpii Collector - Hits");
        Assert.Contains(Feed(f, 24, "10 from Corpii Collector - Hits"), x => x.Text.StartsWith("New wave") && x.Text.Contains("neuts"));
    }

    [Fact]
    public void WavePaperDamage_CountsEachNpc_FromThePlanWhereItKnows()
    {
        // No plan: one of each name (Herald 16/s, Engraver 60/s)
        var f = New();
        Feed(f, 0, "20 from Corpii Herald - Hits");
        Feed(f, 1, "40 from Corpum Arch Engraver - Hits");
        var plain = Assert.Single(Feed(f, 4, "20 from Corpii Herald - Hits"), x => x.Rule == "fight.wave");
        Assert.Contains("Paper damage about 76 per second from about 2 ships (each name counted once)", plain.Text);

        // The plan says 2–3 Heralds (2.5 expected) in this wave; the Engraver is not in it
        var g = New();
        g.SetMission("The Blockade", [new("Initial Group", null, "2–3 Corpii Herald") { Counts = new() { ["Corpii Herald"] = 2.5 } }]);
        Feed(g, 0, "20 from Corpii Herald - Hits");
        Feed(g, 1, "40 from Corpum Arch Engraver - Hits");
        var planned = Assert.Single(Feed(g, 4, "20 from Corpii Herald - Hits"), x => x.Rule == "fight.wave");
        Assert.Contains("Paper damage about 100 per second from about 3.5 ships (counts from the mission plan, the rest counted once)", planned.Text);
    }

    [Fact]
    public void Kills_AreCounted_WhenYourDamageReachesTheirHitPoints()
    {
        var f = New();
        Feed(f, 0, "20 from Corpii Herald - Hits");
        for (var i = 1; i <= 8; i++) Feed(f, i, "100 to Corpii Herald - Small Focused Pulse Laser II - Hits");
        var snap = System.Text.Json.JsonSerializer.SerializeToElement(f.Snapshot(T0.AddSeconds(8)));
        Assert.Equal(1, snap.GetProperty("kills")[0].GetProperty("count").GetInt32()); // 900 HP: the 8th hit (800 ≥ 765) kills
    }

    [Fact]
    public void KillOrder_PutsTheScramblerFirst_AndCallsItWhenYouShootSomethingElse()
    {
        var f = New();
        Feed(f, 0, "60 from Corpum Arch Engraver - Hits");
        Feed(f, 0, "15 from Corpii Herald - Hits");
        Feed(f, 1, "Warp scramble attempt from Corpii Herald to you!");
        Assert.Equal("Corpii Herald", f.KillOrder(T0.AddSeconds(1))[0].Name);
        var calls = Feed(f, 5, "120 to Corpum Arch Engraver - Small Focused Pulse Laser II - Hits");
        Assert.Contains(calls, c => c.Speech.StartsWith("Primary Corpii Herald"));
        // Not repeated while the situation is the same
        Assert.DoesNotContain(Feed(f, 8, "120 to Corpum Arch Engraver - Small Focused Pulse Laser II - Hits"), c => c.Speech.StartsWith("Primary"));
    }

    [Fact]
    public void GrazingHits_AreCalledOnce()
    {
        var f = New();
        Feed(f, 0, "20 from Corpum Arch Engraver - Hits");
        List<FightState.Call> calls = [];
        // Far out: two shots in three miss and the hits are grazes and glances
        for (var i = 1; i <= 40; i++)
            calls.AddRange(Feed(f, i, i % 3 != 0 ? "Your Small Focused Pulse Laser II misses Corpum Arch Engraver completely"
                : $"30 to Corpum Arch Engraver - Small Focused Pulse Laser II - {(i % 2 == 0 ? "Grazes" : "Glances Off")}"));
        Assert.Single(calls, c => c.Speech == "Hits are grazing. Check range.");
        // The misses are the range's, not a tracking problem
        Assert.DoesNotContain(calls, c => c.Rule == "fight.tracking");
    }

    /// <summary>
    /// Your shots under the documented hit roll (design doc section 7): a shot hits with chance c, the hit
    /// rolls X uniformly below c and the log word is X's band.
    /// </summary>
    private static List<FightState.Call> Shoot(FightState f, Random rng, double chance, int shots)
    {
        var calls = Feed(f, 0, "20 from Corpum Arch Engraver - Hits");
        for (var i = 1; i <= shots; i++)
        {
            var x = rng.NextDouble();
            var word = x < 0.01 ? "Wrecks" : x < 0.135 ? "Grazes" : x < 0.26 ? "Glances Off" : x < 0.51 ? "Hits" : x < 0.76 ? "Penetrates" : "Smashes";
            calls.AddRange(Feed(f, i, x >= chance ? "Your Small Focused Pulse Laser II misses Corpum Arch Engraver completely"
                : $"{(int)(40 * (x + 0.49))} to Corpum Arch Engraver - Small Focused Pulse Laser II - {word}"));
        }
        return calls;
    }

    [Fact]
    public void Grazing_IsCalled_AtOneAndAHalfFalloffs_AndNotAtOptimal()
    {
        // Same seeds for both: 50 one-minute fights of 60 shots each
        int Fights(double falloffs) => Enumerable.Range(0, 50).Count(seed =>
            Shoot(New(), new Random(seed), Math.Pow(0.5, falloffs * falloffs), 60).Any(c => c.Rule == "fight.range"));
        var far = Fights(1.5);
        var optimal = Fights(0);
        Assert.True(far >= 40, $"called in {far} of 50 fights at 1.5 falloffs");
        Assert.True(optimal <= 1, $"called in {optimal} of 50 fights at optimal");
        // The old trigger (35% of all shots weak) cannot be reached: at most a quarter of shots are weak
        var f = New();
        Shoot(f, new Random(7), Math.Pow(0.5, 1.5 * 1.5), 60);
        Assert.True(f.HitQuality()!.Value.Weak < 0.35);
        Assert.True(f.ShotMix()!.WeakOfHits >= FightState.GrazingShare);
    }

    [Fact]
    public void Capacitor_DrainsWithUseAndNeuts_AndWarnsBeforeEmpty()
    {
        var f = New();
        Feed(f, 0, "10 from Corpii Collector - Hits");
        var early = f.Cap(T0.AddSeconds(1))!.Value;
        Assert.True(early.Pct > 95);
        List<FightState.Call> calls = Feed(f, 10, "200 GJ energy neutralized Corpii Collector - Small Energy Neutralizer");
        var later = f.Cap(T0.AddSeconds(10))!.Value;
        Assert.True(later.Pct < early.Pct - 40, $"{later.Pct}%");
        Assert.NotNull(later.SecondsLeft);
        for (var s = 11; s <= 120; s += 3) calls.AddRange(Feed(f, s, "10 from Corpii Collector - Hits"));
        Assert.Single(calls, c => c.Speech.StartsWith("Cap") && c.Speech.EndsWith("Pulse the rep.") && c.Priority == 2); // 20 s mark (45 passed at the same time)
    }
}
