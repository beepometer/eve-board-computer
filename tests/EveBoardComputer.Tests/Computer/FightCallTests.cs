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
        for (var i = 1; i <= 12; i++)
            calls.AddRange(Feed(f, i, $"30 to Corpum Arch Engraver - Small Focused Pulse Laser II - {(i % 2 == 0 ? "Grazes" : "Hits")}"));
        Assert.Single(calls, c => c.Speech == "Hits are grazing. Check range.");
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
