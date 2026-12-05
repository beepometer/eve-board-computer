using EveBoardComputer.Computer;
#if WINDOWS
using EveBoardComputer.Setup;
#endif

namespace EveBoardComputer.Tests.Computer;

public sealed class FightCallTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    private static FightState New(FightCapacitorFit fit) => new()
    {
        Ship = new FightState.ShipProfile("Confessor", 5000, 1000, 900, 30, 0, 5) { Capacitor = fit }
    };

    [Fact]
    public void PropulsionAndOnlyTheObservedWeaponGroupDrawCapacitor()
    {
        var f = New(new(100, 250, 3, 1, [new("Pulse Laser", 17, 2), new("Beam Laser", 5, 8)], [],
            new Dictionary<long, long>()));
        Assert.Empty(Feed(f, 0, "Raider misses you completely"));
        Assert.Equal(1, f.Cap(T0)!.Usage);
        Assert.Empty(Feed(f, 1, "Your Drone misses Raider completely"));
        Assert.Equal(1, f.Cap(T0.AddSeconds(1))!.Usage);
        Assert.Equal("fight.capacitor", Assert.Single(Feed(f, 2, "Your group of Pulse Laser misses Raider completely")).Rule);
        Assert.Equal(18, f.Cap(T0.AddSeconds(2))!.Usage);
        Assert.Empty(Feed(f, 3, "20 from Raider - Hits"));
        Assert.Equal(21, f.Cap(T0.AddSeconds(3))!.Usage);
        Assert.Equal(1, f.Cap(T0.AddSeconds(13))!.Usage);
        Assert.Equal(18, f.Cap(T0.AddSeconds(2))!.Usage);
    }

    [Fact]
    public void LoggedNeutsAndNosChangeTheEstimatedCharge()
    {
        var f = New(new(100, 250, 0.5, 0, [], [], new Dictionary<long, long>()));
        Assert.Empty(Feed(f, 0, "20 from Raider - Hits"));
        Assert.Null(f.Cap(T0)!.SecondsLeft);
        Feed(f, 9, "20 from Raider - Hits");

        var cap = Assert.Single(Feed(f, 10, "80.5 GJ energy neutralized Raider - Small Energy Neutralizer"));
        Assert.Equal("fight.capacitor", cap.Rule);
        Assert.Equal(80.5, f.Cap(T0.AddSeconds(10))!.Neutralized);
        Assert.Empty(Feed(f, 10, "25 GJ energy neutralized to Raider - Small Energy Neutralizer"));
        Assert.Equal(80.5, f.Cap(T0.AddSeconds(10))!.Neutralized);
        var beforeNos = f.Cap(T0.AddSeconds(11))!.Pct;
        Assert.Empty(Feed(f, 11, "+20 GJ energy drained from Raider - Small Energy Nosferatu"));
        Assert.Equal(beforeNos + 20, f.Cap(T0.AddSeconds(11))!.Pct);
        Assert.Empty(Feed(f, 11, "-5 GJ energy drained from Raider - Small Energy Nosferatu"));
        Assert.Equal(beforeNos + 15, f.Cap(T0.AddSeconds(11))!.Pct);
        Assert.Equal(85.5, f.Cap(T0.AddSeconds(11))!.Neutralized);
    }

    [Fact]
    public void LoadedAndCargoBoosterChargesAreFinite()
    {
        var round = new FightCapacitorFit.Round(100, 30, 1);
        var booster = new FightCapacitorFit.Booster(2, 3, round, 1, [round]);
        var baseline = new FightCapacitorFit(100, 500, 0, 10, [], [], new Dictionary<long, long>());
        var plain = New(baseline);
        var loaded = New(baseline with { Boosters = [booster] });
        var supplied = New(baseline with { Boosters = [booster], Cargo = new Dictionary<long, long> { [100] = 1 } });
        foreach (var f in new[] { plain, loaded, supplied })
            Assert.Single(Feed(f, 0, "Raider misses you completely"));
        var empty = plain.Cap(T0)!.SecondsLeft!.Value;
        var loadedEmpty = loaded.Cap(T0)!.SecondsLeft!.Value;
        var suppliedEmpty = supplied.Cap(T0)!.SecondsLeft!.Value;
        Assert.InRange(loadedEmpty - empty, 2, 5);
        Assert.InRange(suppliedEmpty - loadedEmpty, 2, 5);
        Assert.Equal(0, supplied.Cap(T0.AddSeconds(suppliedEmpty + 1))!.Pct);
    }

    [Fact]
    public void ChargeFailureSpeaksImmediatelyOnceEvenWithoutAFit()
    {
        var f = new FightState();
        var at = T0.AddSeconds(2);
        const string line = "Small Armor Repairer II requires 40.0 units of charge. The capacitor has only 35.1 units.";
        var alert = Assert.Single(f.Feed($"[ {at:yyyy.MM.dd HH:mm:ss} ] (notify) {line}", at));
        Assert.Equal(("Capacitor empty", "Capacitor empty.", "Insufficient capacitor logged."), (alert.Text, alert.Speech, alert.Why));
        Assert.Empty(f.Feed($"[ {at:yyyy.MM.dd HH:mm:ss} ] (notify) {line}", at));
    }

#if WINDOWS
    [Theory]
    [Trait("Platform", "Windows")]
    [InlineData("rep on")]
    [InlineData("rep off")]
    [InlineData("repairer on")]
    [InlineData("repairer off")]
    [InlineData("cap modules on")]
    [InlineData("cap modules off")]
    public void CapacitorCommandsAreGone(string words) => Assert.Null(VoiceCommands.Command(words));

#endif

    private static List<FightState.Call> Feed(FightState fight, int seconds, string text)
    {
        var at = T0.AddSeconds(seconds);
        return fight.FeedCombat(at, text, at);
    }
}
