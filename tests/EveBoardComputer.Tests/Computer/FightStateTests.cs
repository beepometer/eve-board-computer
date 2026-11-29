using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class FightStateTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    // Confessor-like: small buffer, an armor repairer, ~5 s align
    private static FightState New() => new()
    {
        Ship = new FightState.ShipProfile("Confessor", Shield: 500, Armor: 1000, Hull: 900, ArmorRepPerSecond: 30, ShieldRepPerSecond: 0, AlignSeconds: 5)
    };

    private static string Line(DateTime t, string text) => $"[ {t:yyyy.MM.dd HH:mm:ss} ] (combat) {text}";

    private static List<FightState.Call> Feed(FightState f, int second, string text)
        => f.Feed(Line(T0.AddSeconds(second), text), T0.AddSeconds(second));

    [Fact]
    public void Hits_InAndOut_AreCounted()
    {
        var f = New();
        Feed(f, 0, "52 from Pithum Nullifier - Scourge Heavy Missile - Hits");
        Feed(f, 1, "120 to Pithum Nullifier - Small Focused Pulse Laser II - Penetrates");
        Feed(f, 2, "Pithum Nullifier misses you completely - Scourge Heavy Missile");
        var now = T0.AddSeconds(2);
        Assert.True(f.Active(now));
        Assert.Equal(52 / 3.0, f.IncomingDps(now), 1);
        var a = Assert.Single(f.Attackers(now));
        Assert.Equal(("Pithum Nullifier", 52L, 1, 1, false), (a.Name, a.Damage, a.Hits, a.Misses, a.Player));
    }

    [Fact]
    public void Players_AreRecognisedByTickerAndShip_AndAnnouncedOnce()
    {
        var f = New();
        var calls = Feed(f, 0, "34 from Hostile Pilot[ABC](Comet) - Light Ion Blaster II - Smashes");
        var call = Assert.Single(calls);
        Assert.Equal(2, call.Priority);
        Assert.Equal("Player. Comet.", call.Speech);
        Assert.Empty(Feed(f, 1, "30 from Hostile Pilot[ABC](Comet) - Light Ion Blaster II - Hits"));
        Assert.Equal(("Hostile Pilot", "Comet", true), FightState.Who("Hostile Pilot [ABC] (Comet)"));
    }

    [Fact]
    public void Scram_IsUrgentAndMakesYouTackled()
    {
        var f = New();
        var calls = Feed(f, 0, "Warp scramble attempt from Corpii Herald to you!");
        Assert.Contains(calls, c => c.Priority == 2 && c.Speech == "Scrambled. Corpii Herald.");
        Feed(f, 1, "40 from Corpii Herald - Hits");
        Assert.Equal(FightState.Verdict.Tackled, f.Current);
        // Repeated scram lines within the hold time are not announced again
        Assert.DoesNotContain(Feed(f, 5, "Warp scramble attempt from Corpii Herald to you!"), c => c.Speech.StartsWith("Scrambled"));
    }

    [Fact]
    public void LiveCue_PrefersFreshTackleAndExpiresByLogTimestamp()
    {
        var f = New();
        Feed(f, 0, "Warp scramble attempt from Corpii Herald to you!");
        Feed(f, 10, "34 from Hostile Pilot[ABC](Comet) - Light Ion Blaster II - Smashes");
        var scram = Assert.IsType<FightState.CombatCue>(f.Live(T0.AddSeconds(19)).Cue);
        Assert.Equal(("scram", "Corpii Herald", T0, T0.AddSeconds(20)), (scram.Kind, scram.Source, scram.At, scram.Expires));

        var contact = Assert.IsType<FightState.CombatCue>(f.Live(T0.AddSeconds(20)).Cue);
        Assert.Equal(("contact", "Hostile Pilot", "Comet"), (contact.Kind, contact.Source, contact.Ship));
        Feed(f, 39, "20 from Corpii Herald - Hits");
        Assert.Null(f.Live(T0.AddSeconds(40)).Cue);
        Assert.True(f.Active(T0.AddSeconds(40)));
    }

    [Fact]
    public void LiveCue_HidesPreviousLocationAndKeepsArmedTrigger()
    {
        var f = New();
        f.SetMission("The Blockade", [new("Wave 1", "Pith Destructor", "")]);
        Feed(f, 0, "Warp disruption attempt from Hostile Pilot[ABC](Comet) to you!");
        f.ClearLiveCue(T0.AddSeconds(2));
        Feed(f, 1, "Warp scramble attempt from Hostile Pilot[ABC](Comet) to you!");
        var (cue, mission) = f.Live(T0.AddSeconds(3));
        Assert.Null(cue);
        Assert.Equal(new FightState.MissionTrigger("The Blockade", "Pith Destructor"), mission);
        Feed(f, 4, "Warp disruption attempt from Hostile Pilot[ABC](Comet) to you!");
        Assert.Equal("point", f.Live(T0.AddSeconds(4)).Cue?.Kind);
        Assert.Null(f.Live(T0.AddSeconds(24)).Cue);
    }

    [Fact]
    public void TankRemainsUnknownUntilFitArrives_AndKeepsEarlierDamage()
    {
        var f = new FightState();
        Assert.DoesNotContain(Feed(f, 0, "30 from Corpii Herald - Hits"), c => c.Rule is "fight.leave" or "fight.losing");
        Assert.Equal(FightState.Verdict.Unknown, f.Current);
        Assert.Null(f.TimeToHull(T0));
        Assert.Contains("Tank unknown", f.Spoken(T0));
        f.Ship = New().Ship! with { Shield = 0, Armor = 0, Hull = 0 };
        Assert.Null(f.TimeToHull(T0));
        f.Repairer(T0.AddSeconds(1), true);
        Assert.Null(f.TimeToHull(T0.AddSeconds(1)));
        Assert.Contains(Feed(f, 2, "Warp scramble attempt from Corpii Herald to you!"), c => c.Rule == "fight.tackle");
        Assert.Equal(FightState.Verdict.Tackled, f.Current);

        f.Ship = New().Ship;

        var hp = f.Estimate(T0.AddSeconds(2));
        Assert.Equal(470, hp.ShieldLow);
        Assert.Equal(1000, hp.ArmorHigh);
        Assert.Equal("Assumed full at start", hp.Source);
        Assert.DoesNotContain(Feed(f, 3, "30 from Corpii Herald - Hits"), c => c.Rule == "fight.tackled_fading");
        Assert.Equal(440, f.Estimate(T0.AddSeconds(3)).ShieldLow);
    }

    [Fact]
    public void LateFitKeepsRepairUncertaintyBeforePilotTurnedRepOff()
    {
        var f = new FightState();
        Feed(f, 0, "650 from Raider - Hits");
        f.Repairer(T0.AddSeconds(4), false);
        f.Ship = New().Ship;

        var hp = f.Estimate(T0.AddSeconds(5));
        Assert.Equal((850d, 910d, 970d), (hp.ArmorLow, hp.ArmorMid, hp.ArmorHigh));
    }

    [Fact]
    public void KillOrderGroupsSimultaneousEffectsFromOneAttacker()
    {
        var f = New();
        Feed(f, 0, "100 from Other Raider - Hits");
        Feed(f, 1, "Stasis webifier from Corpii Herald to you!");
        Feed(f, 1, "Warp scramble attempt from Corpii Herald to you!");
        Feed(f, 2, "40 from Corpii Herald - Hits");

        var now = T0.AddSeconds(2);
        var top = f.KillOrder(now)[0];
        Assert.Equal("Corpii Herald", top.Name);
        Assert.Equal("it scrams you and webs", top.Reason);
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(f.Snapshot(now));
        Assert.Equal(2, snapshot.GetProperty("tackle").GetArrayLength());
        Assert.Equal(top.Reason, snapshot.GetProperty("kill_order")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public void Damage_DrainsShieldThenArmor_BandWidensWithPossibleReps()
    {
        var f = New();
        Feed(f, 0, "300 from Centum Loyalist - Hits");
        Feed(f, 10, "400 from Centum Loyalist - Hits");
        var e = f.Estimate(T0.AddSeconds(10));
        Assert.Equal(0, e.ShieldLow);
        Assert.Equal(800, e.ArmorLow);          // 700 damage: 500 shield, 200 armor
        Assert.Equal(1000, e.ArmorHigh);        // a running repairer (30/s × 10 s) could have covered it
        Assert.Equal("Assumed full at start", e.Source);
    }

    [Fact]
    public void Pilot_PinsArmor_AndTheBandCollapses()
    {
        var f = New();
        Feed(f, 0, "600 from Centum Loyalist - Hits");
        f.Anchor(T0.AddSeconds(5), null, 0.6, null, "pilot said armor 60");
        Feed(f, 6, "100 from Centum Loyalist - Hits");
        f.Repairer(T0.AddSeconds(6), false);
        var e = f.Estimate(T0.AddSeconds(6));
        Assert.InRange(e.ArmorLow, 500, 530);   // 600 pinned, 100 since, up to 1 s of possible repairs
        Assert.Equal(e.ArmorLow, e.ArmorHigh);  // repairer off: nothing unknown left
    }

    [Fact]
    public void HeavyIncoming_WithoutTackle_CallsWarpOut()
    {
        var f = New();
        f.Repairer(T0, false);
        List<FightState.Call> calls = [];
        // 300/s against 1,500 HP of shield+armor: about 5 s of tank, exit takes ~10 s
        for (var s = 0; s <= 4; s++)
            calls.AddRange(Feed(f, s, "300 from Centum Loyalist - Wrecks"));
        Assert.Contains(calls, c => c.Speech == "Warp out now.");
        Assert.Equal(FightState.Verdict.Leave, f.Current);
        Assert.NotNull(f.LastWhy);
    }

    [Fact]
    public void LightIncoming_UnderRepairs_IsHolding()
    {
        var f = New();
        for (var s = 0; s <= 6; s++)
            Assert.DoesNotContain(Feed(f, s, "20 from Pithi Arrogator - Hits"), c => c.Priority >= 1 && !c.Text.StartsWith("Contact"));
        Assert.Equal(FightState.Verdict.Holding, f.Current);
        Assert.Null(f.TimeToHull(T0.AddSeconds(6)));
        Assert.StartsWith("Holding.", f.Spoken(T0.AddSeconds(6)));
    }

    [Fact]
    public void Tackled_WithTheTankRunningOut_SaysWhatToDo_Once()
    {
        var f = New();
        f.Repairer(T0, false);
        Feed(f, 0, "Warp scramble attempt from Corpii Herald to you!");
        List<FightState.Call> calls = [];
        for (var s = 1; s <= 6; s++)
            calls.AddRange(Feed(f, s, "250 from Corpii Herald - Wrecks"));
        var call = Assert.Single(calls, c => c.Speech.StartsWith("Tank fading"));
        Assert.Contains("Kill Corpii Herald", call.Speech);
    }

    [Fact]
    public void ExpiredTackle_AnnouncesWarpOnce_WhenTankIsStillRunningOut()
    {
        var f = New();
        Feed(f, 0, "Warp scramble attempt from Corpii Herald to you!");
        for (var s = 1; s < 20; s++)
            Assert.DoesNotContain(Feed(f, s, "300 from Corpii Herald - Hits"), c => c.Rule == "fight.leave");

        Assert.Equal(FightState.Verdict.Tackled, f.Current);
        Assert.Single(f.Tick(T0.AddSeconds(20)), c => c.Rule == "fight.leave");
        Assert.Equal(FightState.Verdict.Leave, f.Current);
        Assert.DoesNotContain(Feed(f, 21, "300 from Corpii Herald - Hits"), c => c.Rule == "fight.leave");
    }

    [Fact]
    public void ANewFight_StartsAfterAQuietGap()
    {
        var f = New();
        Feed(f, 0, "300 from Centum Loyalist - Hits");
        Feed(f, 100, "10 from Pithi Arrogator - Hits");
        Assert.Equal(T0.AddSeconds(100), f.Started);
        Assert.Equal(490, f.Estimate(T0.AddSeconds(100)).ShieldLow);
    }

    [Fact]
    public void NonCombatLines_AreIgnored()
    {
        var f = New();
        Assert.Empty(f.Feed("[ 2026.11.29 12:00:00 ] (notify) Undocking from Amarr VIII (Oris)", T0));
        Assert.Null(f.Started);
    }
}
