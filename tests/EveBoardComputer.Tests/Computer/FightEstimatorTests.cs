using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Computer;

/// <summary>
/// The phase C estimators: enemy counts from fire cadence, the "shield gone" anchor, range from hit
/// quality and the crystal choice. Synthetic log streams with a known answer; the real catalog where it matters.
/// </summary>
public sealed class FightEstimatorTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private static readonly double[][] Flat = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];

    // Turret frigates every 2.5 s; a missile cruiser every 7.5 s; a laser-resistant cruiser with a thermal hole
    private static readonly NpcInfo Herald = new(1, "Corpii Herald", "Frigate", [8, 8, 0, 0], 10_000, 2500, 400, 40, [300, 300, 300], Flat,
        false, false, false, false, 10_000, TurretCycle: 2.5);
    private static readonly NpcInfo Engraver = new(2, "Corpum Arch Engraver", "Cruiser", [20, 20, 0, 0], 20_000, 6000, 300, 120, [500, 500, 500], Flat,
        false, false, false, false, 40_000, TurretCycle: 5);
    private static readonly NpcInfo Breaker = new(3, "Gistum Breaker", "Cruiser", [0, 0, 4, 14], 10_000, 3500, 450, 175, [1400, 1050, 1150], Flat,
        false, false, false, false, 50_000, MissileCycle: 7.5, MissileName: "Scourge Heavy Missile", MissileDamage: [0, 0, 4, 14]);
    private static readonly NpcInfo Sentinel = new(4, "Thermal Hole", "Cruiser", [10, 0, 0, 0], 20_000, 15_000, 300, 35, [1000, 1000, 1000],
        [[0.4, 0.9, 1, 1], [0.4, 0.9, 1, 1], [0.4, 0.9, 1, 1]], false, false, false, false, 0, TurretCycle: 4, CruiseSpeed: 300);

    private static readonly Dictionary<string, NpcInfo> Npcs = new[] { Herald, Engraver, Breaker, Sentinel }.ToDictionary(n => n.Name);

    private static FightState New(FightState.ShipProfile? ship = null) => new()
    {
        Ship = ship ?? new FightState.ShipProfile("Confessor", 5000, 1000, 900, 0, 0, 5),
        Npcs = n => Npcs.GetValueOrDefault(n)
    };

    private static List<FightState.Call> Feed(FightState f, double second, string text)
        => f.Feed($"[ {T0.AddSeconds(second):yyyy.MM.dd HH:mm:ss} ] (combat) {text}", T0.AddSeconds(second));

    /// <summary>Shot times of n shooters with this period and phases, as the log writes them (whole seconds).</summary>
    private static List<DateTime> Train(double period, double seconds, params double[] phases)
        => phases.SelectMany(p => Enumerable.Range(0, 100).Select(k => p + k * period).Where(t => t <= seconds))
            .Select(t => T0.AddSeconds(Math.Floor(t))).Order().ToList();

    // ---- enemy counts ----

    [Theory]
    [InlineData(2.5, new[] { 0.0 }, 1)]
    [InlineData(2.5, new[] { 0.0, 0.8, 1.7 }, 3)]
    [InlineData(5.0, new[] { 0.3, 2.6 }, 2)]
    [InlineData(7.5, new[] { 0.0, 2.0, 4.5, 6.1 }, 4)]
    public void Cadence_SeparatesTheShooters(double period, double[] phases, int expected)
    {
        var horizon = Math.Max(20, 5 * period);
        var c = EnemyCounter.Count("x", Train(period, horizon, phases), period, T0.AddSeconds(horizon));
        Assert.NotNull(c);
        Assert.Equal(expected, c.Count);
        Assert.True(c.Confident, $"confidence {c.Confidence} (rate {c.RateEstimate}, lower bound {c.LowerBound})");
    }

    [Fact]
    public void Cadence_WithTooFewShots_IsNotConfident_AndAStoppedStreamCountsNothing()
    {
        var c = EnemyCounter.Count("x", Train(2.5, 3, 0, 1.2), 2.5, T0.AddSeconds(3));
        Assert.NotNull(c);
        Assert.False(c.Confident);
        Assert.Equal("x", c.Label); // no number when unsure
        Assert.Null(EnemyCounter.Count("x", Train(2.5, 10, 0), 2.5, T0.AddSeconds(30)));
    }

    [Fact]
    public void Cadence_ShootersThatComeAndGo_LowerTheConfidence()
    {
        // Three frigates, one of them shooting only every other cycle (switching to your drones)
        var times = Train(2.5, 20, 0, 0.8).Concat(Train(5, 20, 1.7)).Order().ToList();
        var c = EnemyCounter.Count("x", times, 2.5, T0.AddSeconds(20))!;
        Assert.InRange(c.Count, 2, 3);
        Assert.True(c.Confidence < 0.9);
    }

    [Fact]
    public void ThreeHeralds_ShowAsAboutThree_AndKillOrderRanksEachOne()
    {
        var f = New();
        // Three Heralds (15 a hit, period 2.5 s) and one Engraver (100 every 5 s): together the Heralds out-damage it,
        // one by one they do not
        foreach (var t in Train(2.5, 20, 0, 0.8, 1.7)) Feed(f, (t - T0).TotalSeconds, "15 from Corpii Herald - Hits");
        foreach (var t in Train(5, 20, 0.5)) Feed(f, (t - T0).TotalSeconds, "100 from Corpum Arch Engraver - Hits");
        Feed(f, 20, "120 to Corpii Herald - Small Focused Pulse Laser II - Hits");
        var now = T0.AddSeconds(20);
        var herald = f.EnemyCountOf("Corpii Herald", now)!;
        Assert.Equal((3, true), (herald.Count, herald.Confident));
        Assert.Equal("~3 Corpii Herald", herald.Label);
        Assert.Equal(1, f.EnemyCountOf("Corpum Arch Engraver", now)!.Count);

        var order = f.KillOrder(now);
        Assert.Equal("Corpum Arch Engraver", order[0].Name);
        Assert.Contains("~3", order.Single(o => o.Name == "Corpii Herald").Reason);

        var snap = JsonSerializer.SerializeToElement(f.Snapshot(now));
        var row = snap.GetProperty("attackers").EnumerateArray().Single(a => a.GetProperty("Name").GetString() == "Corpii Herald");
        Assert.Equal("~3 Corpii Herald", row.GetProperty("Label").GetString());
        Assert.Equal(3, row.GetProperty("Count").GetInt32());
        Assert.EndsWith("About 4 on you.", f.Spoken(now));
    }

    [Fact]
    public void MissilesAndMisses_CountOnTheMissileCycle()
    {
        var f = New();
        var times = Train(7.5, 30, 0, 3.2);
        for (var i = 0; i < times.Count; i++)
            Feed(f, (times[i] - T0).TotalSeconds, i % 3 == 0 ? "Gistum Breaker misses you completely - Scourge Heavy Missile" : "52 from Gistum Breaker - Scourge Heavy Missile - Hits");
        var c = f.EnemyCountOf("Gistum Breaker", T0.AddSeconds(30))!;
        Assert.Equal(2, c.Count);
        Assert.Equal(7.5, c.Cycle);
    }

    // ---- shield gone ----

    // Shield resists against EM/thermal better than armor's: armor hits are about 1.56× the shield-time size
    private static readonly double[][] Resists = [[0.4, 0.5, 0.6, 0.5], [0.9, 0.5, 0.75, 0.9], [1, 1, 1, 1]];

    [Fact]
    public void Fingerprint_SeesTheRatioChange_OnlyWhenClear()
    {
        double[] mix = [8, 8, 0, 0];
        var r = LayerFingerprint.ShieldGone([45, 45, 45, 45, 45], [60, 70, 70, 72], mix, Resists[0], Resists[1]);
        Assert.NotNull(r);
        Assert.Equal(1.56, r.Expected, 2); // (0.9+0.5)/2 ÷ (0.4+0.5)/2
        Assert.Equal(1.56, r.Observed, 2);
        Assert.Null(LayerFingerprint.ShieldGone([45, 45, 45, 45], [45, 46, 44, 55], mix, Resists[0], Resists[1]));   // no change
        Assert.Null(LayerFingerprint.ShieldGone([45, 45, 45, 45], [45, 70, 70, 44], mix, Resists[0], Resists[1]));   // only half the hits moved
        Assert.Null(LayerFingerprint.ShieldGone([45, 45, 45, 45], [30, 30, 30, 30], mix, Flat[0], Flat[1]));         // same resists: tells nothing
        Assert.Null(LayerFingerprint.ShieldGone([45, 45], [30, 30, 30, 30], mix, Resists[0], Resists[1]));           // too few reference hits
    }

    [Fact]
    public void ShieldGone_PinsTheEstimate_WhenHitSizesChangeLayer()
    {
        // Resonance against EM/thermal: shield 0.45, armor 0.8, so armor hits are 1.78× the size
        double[][] reso = [[0.4, 0.5, 0.6, 0.5], [0.8, 0.8, 0.75, 0.9], [1, 1, 1, 1]];
        var f = New(new FightState.ShipProfile("Confessor", 5000, 1000, 900, 0, 0, 5, Resonance: reso));
        List<FightState.Call> calls = [];
        // The estimate assumes a full 5,000 shield; the pilot came in with it nearly gone
        for (var i = 0; i < 6; i++) calls.AddRange(Feed(f, i * 2.5, "45 from Corpii Herald - Hits"));
        for (var i = 6; i < 10; i++) calls.AddRange(Feed(f, i * 2.5, "80 from Corpii Herald - Hits"));
        var call = Assert.Single(calls, c => c.Rule == "fight.shield_gone");
        Assert.Equal(0, call.Priority);   // a display line, not a spoken alarm
        Assert.Equal("Shield likely depleted.", call.Text);
        var e = f.Estimate(T0.AddSeconds(22.5));
        Assert.Equal(0, e.ShieldMid);
        Assert.InRange(e.ArmorLow, 1000 - 4 * 80 - 1, 1000 - 4 * 80 + 1); // the four armor-sized hits
        Assert.Equal("Shield loss estimated from hits", e.Source);
        Assert.NotNull(f.ShieldGoneAt);
    }

    [Fact]
    public void ShieldGone_StaysQuiet_WithoutResists_OrAChange()
    {
        var f = New(new FightState.ShipProfile("Confessor", 5000, 1000, 900, 0, 0, 5, Resonance: Resists));
        List<FightState.Call> calls = [];
        // Turret hits vary from hit to hit, but stay the same size on the same layer
        int[] sizes = [40, 52, 45, 38, 61, 47, 44, 50, 39, 55, 46, 43];
        for (var i = 0; i < sizes.Length; i++) calls.AddRange(Feed(f, i * 2.5, $"{sizes[i]} from Corpii Herald - Hits"));
        Assert.DoesNotContain(calls, c => c.Rule == "fight.shield_gone");
        Assert.Null(f.ShieldGoneAt);
        var g = New(); // no resists in the profile: never
        for (var i = 0; i < 12; i++) calls.AddRange(Feed(g, i * 2.5, $"{(i < 6 ? 45 : 80)} from Corpii Herald - Hits"));
        Assert.DoesNotContain(calls, c => c.Rule == "fight.shield_gone");
    }

    // ---- range from hit quality ----

    private static readonly TurretGeometry Lasers = new("Small Focused Pulse Laser II", 5000, 5000, 0.3, 40);

    /// <summary>Shots as the formula expects them at a hit chance: hits spread over the roll, interleaved with the misses.</summary>
    private static List<string?> Shots(int n, double chance)
    {
        var hits = (int)Math.Round(n * chance);
        var list = new List<(double Order, string? Quality)>();
        for (var i = 0; i < n - hits; i++) list.Add(((i + 0.5) / (n - hits), null));
        for (var i = 0; i < hits; i++)
        {
            var x = (i + 0.5) / hits * chance;
            list.Add(((i * 7 % hits + 0.25) / hits, x < 0.01 ? "Wrecks" : x < 0.135 ? "Grazes" : x < 0.26 ? "Glances Off" : x < 0.51 ? "Hits" : x < 0.76 ? "Penetrates" : "Smashes"));
        }
        return list.OrderBy(s => s.Order).Select(s => s.Quality).ToList();
    }

    private static double Chance(double d, TurretGeometry t, NpcInfo n)
    {
        var track = n.CruiseSpeed / d * t.SignatureResolution / (t.Tracking * n.Signature);
        var range = Math.Max(0, d - t.Optimal) / t.Falloff;
        return Math.Pow(0.5, track * track + range * range);
    }

    [Theory]
    [InlineData(9000)]
    [InlineData(12000)]
    [InlineData(14000)]
    public void Range_IsTheTurretFormulaRunBackwards(double metres)
    {
        var c = Chance(metres, Lasers, Sentinel);
        var r = RangeInverter.Estimate(Shots(24, c), Lasers, Sentinel)!;
        Assert.Equal("falloff", r.Regime);
        Assert.InRange(r.Km!.Value, metres / 1000 - 1.5, metres / 1000 + 1.5);
        Assert.True(r.LowKm <= metres / 1000 && r.HighKm >= metres / 1000, $"{r.LowKm}–{r.HighKm}");
        Assert.True(r.Confident, r.Why);
        Assert.Contains("estimate", r.Why);
    }

    [Fact]
    public void Range_NeedsShots_AndAllGoodHitsMeanInsideOptimal()
    {
        Assert.Null(RangeInverter.Estimate(Shots(6, 0.3), Lasers, Sentinel));
        var r = RangeInverter.Estimate(Enumerable.Repeat<string?>("Penetrates", 8).Concat(Enumerable.Repeat<string?>("Smashes", 4)).Concat(Enumerable.Repeat<string?>("Hits", 4)).ToList(), Lasers, Sentinel)!;
        Assert.Equal("optimal", r.Regime);
        Assert.Null(r.Km);
    }

    [Fact]
    public void HitChance_FromMissesAndHitWords()
    {
        var c = RangeInverter.HitChance(Shots(40, 0.5))!.Value;
        Assert.InRange(c.Best, 0.45, 0.55);
        Assert.True(c.Low < c.Best && c.High > c.Best);
    }

    [Fact]
    public void CheckRange_SaysTheEstimatedDistance_WhenConfident()
    {
        var f = New(new FightState.ShipProfile("Confessor", 5000, 1000, 900, 0, 0, 5, Turret: Lasers));
        Feed(f, 0, "10 from Thermal Hole - Hits");
        var shots = Shots(20, Chance(12000, Lasers, Sentinel));
        List<FightState.Call> calls = [];
        for (var i = 0; i < shots.Count; i++)
            calls.AddRange(Feed(f, 1 + i, shots[i] is { } q ? $"20 to Thermal Hole - Small Focused Pulse Laser II - {q}" : "Your Small Focused Pulse Laser II misses Thermal Hole completely"));
        var call = Assert.Single(calls, c => c.Speech.StartsWith("Hits are grazing. Check range."));
        Assert.Contains("kilometres, estimated", call.Speech);
        Assert.Contains("km", call.Text);
        var snap = JsonSerializer.SerializeToElement(f.Snapshot(T0.AddSeconds(21)));
        Assert.Equal("falloff", snap.GetProperty("range_estimate").GetProperty("regime").GetString());
    }

    [Fact]
    public void TurretGeometry_ComesFromTheEnginesWeaponLine()
    {
        var t = TurretGeometry.From([new WeaponReport("Small Focused Pulse Laser II", "Scorch S", 60, 120, "12.4 km + 2.5 km falloff, tracking 0.325")])!;
        Assert.Equal((12400.0, 2500.0, 0.325, 40.0), (t.Optimal, t.Falloff, t.Tracking, t.SignatureResolution));
        Assert.Null(TurretGeometry.From([new WeaponReport("Light Missile Launcher II", "Scourge Light Missile", 50, 100, "40.5 km")]));
        Assert.Equal(125, TurretGeometry.SignatureResolutionOf("Heavy Pulse Laser II"));
        Assert.Equal(400, TurretGeometry.SignatureResolutionOf("Dual Heavy Pulse Laser II"));
        Assert.Equal(400, TurretGeometry.SignatureResolutionOf("Mega Pulse Laser II"));
        Assert.Equal(125, TurretGeometry.SignatureResolutionOf("Heavy Neutron Blaster II"));
        Assert.Equal(40, TurretGeometry.SignatureResolutionOf("200mm AutoCannon II"));
        Assert.Equal(125, TurretGeometry.SignatureResolutionOf("200mm Railgun II"));
        // Today's tracking numbers (hundreds) go with the static data's 40 km signature resolution
        Assert.Equal(40_000, TurretGeometry.From([new WeaponReport("Heavy Pulse Laser II", "Scorch M", 60, 120, "20 km + 5 km falloff, tracking 98.5")])!.SignatureResolution);
    }

    [Fact]
    public void TurretGeometry_UsesTheEnginesApplicationNumbers_WhenTheReportHasThem()
    {
        // The weapon line rounds; the application numbers are the static data's own, signature resolution included
        var w = new WeaponReport("Heavy Pulse Laser II", "Scorch M", 60, 120, "20 km + 5 km falloff, tracking 98.5")
        {
            Application = new WeaponApplication(false, 20_350, 5_020, 98.46, 40_000, 0, 0, 0, 0)
        };
        var missile = new WeaponReport("Light Missile Launcher II", "Scourge Light Missile", 50, 100, "40.5 km")
        {
            Application = new WeaponApplication(true, 0, 0, 0, 0, 40_500, 40, 170, 0.6)
        };
        var t = TurretGeometry.From([missile, w])!;
        Assert.Equal(("Heavy Pulse Laser II", 20_350.0, 5_020.0, 98.46, 40_000.0), (t.Weapon, t.Optimal, t.Falloff, t.Tracking, t.SignatureResolution));
        Assert.Null(TurretGeometry.From([missile]));
    }

    [SdeFact]
    public void RealTurret_FromTheEngine_PutsATrackingProblemCloseIn()
    {
        // With the engine's real tracking (rated at 40 km signature resolution) a fast frigate orbiting
        // close is a tracking problem; the old name guess (125 m with the same tracking) saw none at all
        if (!File.Exists(TestData.SdeZip)) throw TestData.NoData();
        var sde = SdeService.BuildFromZip(TestData.SdeZip, CancellationToken.None);
        sde.Index();
        var dogma = ClientEffects.Patch(DogmaData.Build(TestData.SdeZip, sde, CancellationToken.None));
        var fit = EveBoardComputer.Services.FitParser.Parse("""
            [Omen, lasers]
            Heavy Pulse Laser II, Scorch M
            Heavy Pulse Laser II, Scorch M
            Heavy Pulse Laser II, Scorch M
            Heavy Pulse Laser II, Scorch M
            """, sde, dogma);
        var e = new FitEngine(dogma, sde, fit.ShipTypeId);
        foreach (var m in fit.Modules) e.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
        foreach (var s in sde.Skills.Keys.Where(s => sde.Types[s].Published)) e.AddSkill(s, 5);
        e.Wire();
        var turret = TurretGeometry.From(FitStats.Compute(e).Damage.Weapons)!;
        Assert.Equal(40_000, turret.SignatureResolution);
        Assert.True(turret.Tracking > 10, $"tracking {turret.Tracking}");
        // A frigate orbiting at 5 km as fast as makes these guns hit about a third of the time
        const double orbit = 5_000, sig = 35;
        var speed = Math.Sqrt(Math.Log2(1 / 0.35)) * turret.Tracking * sig / turret.SignatureResolution * orbit;
        var frigate = new NpcInfo(9, "Frigate", "Frigate", [10, 0, 0, 0], 10_000, orbit, 2 * speed, sig, [500, 500, 500], Flat,
            false, false, false, false, 0, TurretCycle: 3, CruiseSpeed: speed);
        Assert.InRange(speed, 30, 400); // a plausible frigate orbit speed
        var chance = Chance(orbit, turret, frigate);
        Assert.InRange(chance, 0.34, 0.36);
        var r = RangeInverter.Estimate(Shots(24, chance), turret, frigate)!;
        Assert.Equal("tracking", r.Regime);
        // The old guess from the name (a medium turret: 125 m) with the same tracking number: no tracking term at all
        Assert.True(Chance(orbit, turret with { SignatureResolution = TurretGeometry.SignatureResolutionOf(turret.Weapon) }, frigate) > 0.99);
    }

    // ---- crystals ----

    [Fact]
    public void Crystal_FollowsTheResistHole_OnlyWhenItMatters()
    {
        var advice = CrystalAdvisor.Advise([0.82, 0.18, 0, 0], [(Sentinel, 2)]);
        Assert.NotNull(advice);
        Assert.Equal("balanced", advice.Family);
        Assert.True(advice.Gain > 0.2, $"{advice.Gain}");  // resonance 0.49 → 0.625: about 28% faster
        Assert.Equal("Thermal hole. Multifrequency or Conflagration.", advice.Speech);
        Assert.Contains("estimate", advice.Why);
        Assert.Null(CrystalAdvisor.Advise([0.55, 0.45, 0, 0], [(Sentinel, 1)]));   // already thermal-heavy enough
        Assert.Null(CrystalAdvisor.Advise([0.82, 0.18, 0, 0], [(Herald, 3)]));     // flat resists: no difference
        Assert.Null(CrystalAdvisor.Advise([0.5, 0, 0.5, 0], [(Sentinel, 1)]));     // not lasers
    }

    [Fact]
    public void Crystal_IsCalledOnceInTheFight()
    {
        var f = New(new FightState.ShipProfile("Confessor", 5000, 1000, 900, 0, 0, 5, DamageMix: [0.82, 0.18, 0, 0]));
        List<FightState.Call> calls = [];
        calls.AddRange(Feed(f, 0, "10 from Thermal Hole - Hits"));
        for (var i = 1; i <= 12; i++)
            calls.AddRange(Feed(f, i, "30 to Thermal Hole - Small Focused Pulse Laser II - Hits"));
        Assert.Single(calls, c => c.Speech.StartsWith("Thermal hole."));
    }

    // ---- ammunition (projectiles, hybrids, missiles) ----

    private static NpcInfo Holed(string name, double em, double th, double ki, double ex)
        => new(10, name, "Cruiser", [10, 0, 0, 0], 20_000, 5_000, 300, 120, [1000, 1000, 1000],
            [[em, th, ki, ex], [em, th, ki, ex], [em, th, ki, ex]], false, false, false, false, 0, TurretCycle: 4);

    [Theory]
    [InlineData("Republic Fleet EMP S", "EMP")]
    [InlineData("Depleted Uranium L", "Depleted Uranium")]
    [InlineData("Arch Angel Carbonized Lead S", "Carbonized Lead")]
    [InlineData("Caldari Navy Antimatter Charge M", "Antimatter")]
    [InlineData("Uranium Charge S", "Uranium")]
    [InlineData("Lead Charge L", "Lead")]
    [InlineData("Hail M", "Hail")]
    [InlineData("Scourge Fury Heavy Missile", "Scourge Fury Heavy Missile")]
    [InlineData("Inferno Javelin Rocket", "Inferno Javelin Rocket")]
    public void Ammo_IsRecognisedByName(string loaded, string expected)
        => Assert.Equal(expected, AmmoAdvisor.Identify(loaded)!.Name);

    [Fact]
    public void Ammo_Unknown_OrLaserCrystals_GiveNothing()
    {
        Assert.Null(AmmoAdvisor.Identify("Scorch S"));
        Assert.Null(AmmoAdvisor.Identify("Mystic S"));
        Assert.Null(AmmoAdvisor.Advise("Scorch S", "Small Focused Pulse Laser II", [(Holed("EM Hole", 1, 0.5, 0.5, 0.5), 1)]));
        Assert.Equal("thermal", new[] { "EM", "thermal", "kinetic", "explosive" }[AmmoAdvisor.Identify("Inferno Javelin Rocket")!.Main]);
    }

    [Fact]
    public void Projectiles_FollowTheResistHole_InTheSameRangeClass()
    {
        var emHole = Holed("EM Hole", 1, 0.5, 0.5, 0.5);
        var a = AmmoAdvisor.Advise("Republic Fleet Fusion S", "200mm AutoCannon II", [(emHole, 2)])!;
        Assert.Equal(("EMP", "projectile:EM"), (a.Suggested, a.Family));
        Assert.InRange(a.Gain, 0.7, 0.8);       // resonance 0.5 → 0.875
        Assert.Equal("EM hole. EMP.", a.Speech);
        Assert.Contains("same range", a.Text);
        Assert.Contains("same range and raw damage", a.Why);
        // Long range: Nuclear (long, explosive) over Fusion (short, a hair better per point)
        var b = AmmoAdvisor.Advise("Proton M", "220mm Vulcan AutoCannon II", [(Holed("Explosive Hole", 0.5, 0.5, 0.5, 1), 1)])!;
        Assert.Equal("Nuclear", b.Suggested);
        // Flat resists, or already the right damage: nothing
        Assert.Null(AmmoAdvisor.Advise("EMP S", "200mm AutoCannon II", [(Herald, 3)]));
        Assert.Null(AmmoAdvisor.Advise("EMP S", "200mm AutoCannon II", [(emHole, 1)]));
        // Tech II charges only for Tech II guns of their kind, and only against each other
        Assert.Null(AmmoAdvisor.Advise("Hail S", "200mm AutoCannon II", [(emHole, 1)]));
        Assert.DoesNotContain(AmmoAdvisor.Charges.Where(c => c.Needs is not null), c => c.Name == AmmoAdvisor.Advise("Fusion S", "200mm AutoCannon I", [(Holed("Kinetic Hole", 0.5, 0.5, 1, 0.5), 1)])?.Suggested);
    }

    [Fact]
    public void Hybrids_RarelyClearTheBar_AndSayWhatTheyIgnore()
    {
        // All hybrid charges are thermal and kinetic: an ordinary kinetic hole changes little
        Assert.Null(AmmoAdvisor.Advise("Antimatter Charge S", "Light Neutron Blaster II", [(Holed("Kinetic Hole", 0.6, 0.6, 1, 0.6), 2)]));
        Assert.Null(AmmoAdvisor.Advise("Antimatter Charge S", "Light Neutron Blaster II", [(Holed("Thermal Hole", 0.6, 1, 0.6, 0.6), 2)]));
        // A target that takes almost nothing but kinetic: Tungsten, at a longer range, named as such
        var a = AmmoAdvisor.Advise("Antimatter Charge S", "Light Neutron Blaster II", [(Holed("Kinetic Only", 0.05, 0.05, 1, 0.05), 1)])!;
        Assert.Equal("Tungsten", a.Suggested);
        Assert.Contains("longer range", a.Text);
        Assert.Contains("ignores the charges' different range", a.Why);
    }

    [Fact]
    public void Missiles_SwapTheirDamageType_KeepingTheRest()
    {
        var a = AmmoAdvisor.Advise("Caldari Navy Scourge Heavy Missile", "Heavy Missile Launcher II", [(Holed("EM Hole", 1, 0.5, 0.5, 0.5), 1)])!;
        Assert.Equal(("Caldari Navy Mjolnir Heavy Missile", "missile:EM"), (a.Suggested, a.Family));
        Assert.InRange(a.Gain, 0.99, 1.01); // resonance 0.5 → 1
        Assert.Null(AmmoAdvisor.Advise("Mjolnir Light Missile", "Light Missile Launcher II", [(Holed("EM Hole", 1, 0.5, 0.5, 0.5), 1)]));
    }

    [Fact]
    public void Ammo_IsCalledOnceInTheFight()
    {
        var f = New(new FightState.ShipProfile("Rifter", 5000, 1000, 900, 0, 0, 5, DamageMix: [0, 0, 0.17, 0.83], Weapon: "200mm AutoCannon II", Charge: "Fusion S"));
        var hole = Holed("EM Hole", 1, 0.5, 0.5, 0.5);
        f.Npcs = n => n == hole.Name ? hole : null;
        List<FightState.Call> calls = [];
        calls.AddRange(Feed(f, 0, "10 from EM Hole - Hits"));
        for (var i = 1; i <= 12; i++)
            calls.AddRange(Feed(f, i, "30 to EM Hole - 200mm AutoCannon II - Hits"));
        var call = Assert.Single(calls, c => c.Rule == "fight.ammo");
        Assert.Equal("EM hole. EMP.", call.Speech);
        Assert.DoesNotContain(calls, c => c.Rule == "fight.crystal");
        var snap = JsonSerializer.SerializeToElement(f.Snapshot(T0.AddSeconds(12)));
        Assert.Equal("EMP", snap.GetProperty("ammo").GetProperty("suggested").GetString());
    }

    [SdeFact]
    public void AmmoTable_MatchesTheStaticData()
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(TestData.SdeZip);
        IEnumerable<JsonElement> Rows(string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open());
            while (reader.ReadLine() is { } line)
                if (line.Length > 0) yield return JsonDocument.Parse(line).RootElement.Clone();
        }
        var wanted = AmmoAdvisor.Charges.ToDictionary(c => c.Kind == "hybrid" && c.Needs is null ? $"{c.Name} Charge S" : $"{c.Name} S");
        var ids = Rows("types.jsonl").Where(t => t.TryGetProperty("name", out var n) && n.TryGetProperty("en", out var en) && wanted.ContainsKey(en.GetString() ?? ""))
            .ToDictionary(t => t.GetProperty("_key").GetInt64(), t => t.GetProperty("name").GetProperty("en").GetString()!);
        Assert.Equal(wanted.Count, ids.Count);
        foreach (var r in Rows("typeDogma.jsonl").Where(r => ids.ContainsKey(r.GetProperty("_key").GetInt64())))
        {
            var a = r.GetProperty("dogmaAttributes").EnumerateArray().ToDictionary(x => x.GetProperty("attributeID").GetInt32(), x => x.GetProperty("value").GetDouble());
            var c = wanted[ids[r.GetProperty("_key").GetInt64()]];
            Assert.Equal(c.Damage, new[] { 114, 118, 117, 116 }.Select(k => a.GetValueOrDefault(k)).ToArray());
            Assert.Equal(c.Range, a.GetValueOrDefault(120), 3);
        }
    }

    [Theory]
    [InlineData("Starbase Stasis Tower", "Sansha Stasis Tower", true)]
    [InlineData("Stasis Tower", "Blood Stasis Tower", true)]
    [InlineData("Heavy Missile Launcher Battery", "Angel Heavy Missile Battery", true)]
    [InlineData("Corpior Visionary", "corpior visionary", true)]
    [InlineData("Tower", "Sansha Stasis Tower", false)]
    [InlineData("Corpii Herald", "Elder Corpii Herald", false)]
    public void Triggers_MatchTheWikisShortStructureNames(string trigger, string name, bool expected)
        => Assert.Equal(expected, FightState.TriggerIs(trigger, name));

    // ---- with CCP's static data ----

    private static readonly Lazy<NpcCatalog?> Catalog = new(() => File.Exists(TestData.SdeZip) ? NpcCatalog.Build(TestData.SdeZip) : null);

    [SdeFact]
    public void RealBreakers_AreCountedFromTheirMissileCycle()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        var breaker = c.Find("Gistum Breaker")!;
        var f = new FightState { Ship = new FightState.ShipProfile("Confessor", 5000, 1000, 900, 0, 0, 5), Npcs = c.Find };
        // Two Breakers: missiles on their cycle, turrets on theirs
        foreach (var t in Train(breaker.MissileCycle, 30, 0, 3.1)) Feed(f, (t - T0).TotalSeconds, $"60 from Gistum Breaker - {breaker.MissileName} - Hits");
        foreach (var t in Train(breaker.TurretCycle, 30, 0.4, 2.2)) Feed(f, (t - T0).TotalSeconds, "20 from Gistum Breaker - Hits");
        var count = f.EnemyCountOf("Gistum Breaker", T0.AddSeconds(30))!;
        Assert.Equal((2, true), (count.Count, count.Confident));
    }
}
