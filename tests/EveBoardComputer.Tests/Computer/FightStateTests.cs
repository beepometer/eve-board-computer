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
    public void RemoteRepairsRestoreTheirOwnLayerInLogOrder()
    {
        var f = New();
        Feed(f, 0, "0 from Raider - Hits");
        f.Anchor(T0, 1, 0.9, 0.5, "pilot");
        Feed(f, 1, "150 remote shield boosted by Logi");
        Feed(f, 2, "300 from Raider - Hits");
        Feed(f, 3, "100 remote hull repaired by Logi");
        Feed(f, 4, "200 remote armor repaired by Logi");

        var hp = f.Estimate(T0.AddSeconds(4));
        Assert.Equal((200d, 1000d, 550d), (hp.ShieldLow, hp.ArmorLow, hp.HullLow));
        Assert.Equal((200d, 1000d, 550d), (hp.ShieldHigh, hp.ArmorHigh, hp.HullHigh));
        Feed(f, 5, "225 from Raider - Hits");
        Assert.Equal(975d, f.Estimate(T0.AddSeconds(5)).ArmorLow);
    }

    [Fact]
    public void LateFitReplaysEarlierRemoteRepairsAndDamageInOrder()
    {
        var f = new FightState();
        Feed(f, 0, "300 remote shield boosted by Logi");
        Feed(f, 1, "550 from Raider - Hits");
        Feed(f, 2, "25 remote armor repaired by Logi");
        f.Ship = New().Ship;

        var hp = f.Estimate(T0.AddSeconds(2));
        Assert.Equal((0d, 975d, 900d), (hp.ShieldLow, hp.ArmorLow, hp.HullLow));
    }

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
        Assert.Equal("Under fire.", call.Speech);
        Assert.Empty(Feed(f, 1, "30 from Hostile Pilot[ABC](Comet) - Light Ion Blaster II - Hits"));
        Assert.Equal(("Hostile Pilot", "Comet", true), FightState.Who("Hostile Pilot [ABC] (Comet)"));
    }

    [Fact]
    public void OnlyPlayerTackleIsCalledAndRepeatedAttemptsStayQuiet()
    {
        var f = New();
        Assert.Empty(Feed(f, 0, "Warp scramble attempt from Corpii Herald to you!"));
        Assert.Equal(FightState.Verdict.Tackled, f.Current);

        var pointed = Assert.Single(Feed(f, 1, "Warp disruption attempt from Hostile Pilot[ABC](Comet) to you!"));
        Assert.Equal("Tackled.", pointed.Speech);
        var scrambled = Assert.Single(Feed(f, 2, "Warp scramble attempt from Hostile Pilot[ABC](Comet) to you!"));
        Assert.Equal("Tackled.", scrambled.Speech);
        Assert.NotNull(scrambled.Cue);
        Assert.Equal(("Hostile Pilot · Comet", T0.AddSeconds(2), T0.AddSeconds(22)),
            (scrambled.Cue.Source, scrambled.Cue.At, scrambled.Cue.Expires));
        Assert.Empty(Feed(f, 5, "Warp scramble attempt from Hostile Pilot[ABC](Comet) to you!"));
    }

    [Fact]
    public void ArmedTriggerRemainsSeparateFromCombatEvidence()
    {
        var f = New();
        f.SetMission("The Blockade", [new("Wave 1", "Pith Destructor", "")]);
        Feed(f, 0, "Warp disruption attempt from Hostile Pilot[ABC](Comet) to you!");
        var tracked = Assert.IsType<FightState.MissionProgress>(f.TrackedMission());
        Assert.Equal("The Blockade", tracked.Title);
        Assert.Equal(new FightState.MissionTrigger("Pith Destructor", null, null, "Wave 1"), tracked.Next);
    }

    [Fact]
    public void TankRemainsUnknownUntilFitArrives_AndKeepsEarlierDamage()
    {
        var f = new FightState();
        Assert.Empty(Feed(f, 0, "30 from Corpii Herald - Hits"));
        Assert.Equal(FightState.Verdict.Unknown, f.Current);
        Assert.Null(f.TimeToHull(T0));
        f.Ship = New().Ship! with { Shield = 0, Armor = 0, Hull = 0 };
        Assert.Null(f.TimeToHull(T0));
        Assert.Null(f.TimeToHull(T0.AddSeconds(1)));
        Assert.Empty(Feed(f, 2, "Warp scramble attempt from Corpii Herald to you!"));
        Assert.Equal(FightState.Verdict.Tackled, f.Current);

        f.Ship = New().Ship;

        var hp = f.Estimate(T0.AddSeconds(2));
        Assert.Equal(470, hp.ShieldLow);
        Assert.Equal(1000, hp.ArmorHigh);
        Assert.Equal("Assumed full at start", hp.Source);
        Assert.Empty(Feed(f, 3, "30 from Corpii Herald - Hits"));
        Assert.Equal(440, f.Estimate(T0.AddSeconds(3)).ShieldLow);
    }

    [Fact]
    public void LateFitKeepsRepairUncertainty()
    {
        var f = new FightState();
        Feed(f, 0, "650 from Raider - Hits");
        f.Ship = New().Ship;

        var hp = f.Estimate(T0.AddSeconds(5));
        Assert.Equal((850d, 925d, 1000d), (hp.ArmorLow, hp.ArmorMid, hp.ArmorHigh));
    }

    [Fact]
    public void CombatEvidenceKeepsSimultaneousEffectsFromOneAttacker()
    {
        var f = New();
        Feed(f, 0, "100 from Other Raider - Hits");
        Feed(f, 1, "Stasis webifier from Corpii Herald to you!");
        Feed(f, 1, "Warp scramble attempt from Corpii Herald to you!");
        Feed(f, 2, "40 from Corpii Herald - Hits");

        var now = T0.AddSeconds(2);
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(f.Snapshot(now));
        Assert.Equal(2, snapshot.GetProperty("tackle").GetArrayLength());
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
    public void Pilot_PinsArmor_BeforeTheNextHit()
    {
        var f = New();
        Feed(f, 0, "600 from Centum Loyalist - Hits");
        f.Anchor(T0.AddSeconds(5), null, 0.6, null, "pilot said armor 60");
        Feed(f, 6, "100 from Centum Loyalist - Hits");
        var e = f.Estimate(T0.AddSeconds(6));
        Assert.Equal((500d, 530d), (e.ArmorLow, e.ArmorHigh));
    }

    [Fact]
    public void HeavyIncoming_WithoutTackle_ReportsTimeToHull()
    {
        var f = New();
        List<FightState.Call> calls = [];
        // 300/s against 1,500 HP of shield+armor: about 5 s of tank, exit takes ~10 s
        for (var s = 0; s <= 4; s++)
            calls.AddRange(Feed(f, s, "300 from Centum Loyalist - Wrecks"));
        var urgent = Assert.Single(calls, c => c.Rule == "fight.hull_soon");
        Assert.Matches(@"^Hull gone in \d+ seconds\.$", urgent.Speech);
        Assert.Matches(@"^Hull gone in \d+ s$", urgent.Text);
        Assert.Equal(FightState.Verdict.Leave, f.Current);
        Assert.NotNull(f.LastWhy);
    }

    [Fact]
    public void LightIncoming_UnderRepairs_IsHolding()
    {
        var f = New();
        for (var s = 0; s <= 6; s++)
            Assert.Empty(Feed(f, s, "20 from Pithi Arrogator - Hits"));
        Assert.Equal(FightState.Verdict.Holding, f.Current);
        Assert.Null(f.TimeToHull(T0.AddSeconds(6)));
    }

    [Fact]
    public void HullThresholdDoesNotDependOnTackleOrAlign()
    {
        var f = New();
        f.Ship = f.Ship! with { AlignSeconds = 30, ArmorRepPerSecond = 0 };
        Assert.Empty(Feed(f, 0, "100 from Corpii Herald - Hits"));
        Assert.Empty(Feed(f, 1, "Warp scramble attempt from Corpii Herald to you!"));
        Assert.Empty(Feed(f, 2, "44 from Corpii Herald - Hits"));
        Assert.InRange(f.TimeToHull(T0.AddSeconds(2))!.Value, 28, 29);
        var hull = Assert.Single(Feed(f, 3, "300 from Corpii Herald - Hits"));
        Assert.Equal("Hull gone in 14 s", hull.Text);
        Assert.Equal(FightState.Verdict.Tackled, f.Current);
        Assert.Empty(Feed(f, 4, "300 from Corpii Herald - Hits"));
    }

    [Fact]
    public void AProfileArrivingBetweenLogLinesCanTriggerTheHullCall()
    {
        var f = new FightState();
        Assert.Empty(Feed(f, 0, "500 from Corpii Herald - Hits"));
        f.Ship = New().Ship;
        Assert.Equal("fight.hull_soon", Assert.Single(f.Tick(T0.AddSeconds(1))).Rule);
        Assert.Empty(f.Tick(T0.AddSeconds(2)));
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
