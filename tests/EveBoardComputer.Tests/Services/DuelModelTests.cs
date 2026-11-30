using System.Net;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Services;

/// <summary>The duel's win chance, range model, bait penalty and fit refinement (flight assistant phase D).</summary>
public sealed class DuelModelTests
{
    private static WeaponApplication Blaster => new(false, 1_500, 2_500, 300, 40_000, 0, 0, 0, 0);
    private static WeaponApplication Railgun => new(false, 18_000, 9_000, 60, 40_000, 0, 0, 0, 0);
    private static WeaponApplication LightMissile => new(true, 0, 0, 0, 0, 40_000, 40, 170, 0.604);

    private static DuelModel.Ship Ship(double dps, WeaponApplication gun, double ehp = 5_000, double speed = 1_000, double sig = 35,
        bool scram = false, bool web = false, bool mwd = false, double reps = 0)
        => new(ehp, reps, [new DuelModel.Gun(dps, gun)], 0, speed, mwd ? speed / 5 : speed, mwd ? sig * 6 : sig, sig, mwd, scram, web);

    // ---- application ----

    [Fact]
    public void Turret_AppliesFully_InOptimalWithoutTransversal_AndHalvesItsHitChanceAtOneFalloff()
    {
        Assert.InRange(DuelModel.Turret(Blaster, 1_000, 0, 35), 0.99, 1.02);
        // One falloff out: half the shots hit, and those hit softer on average
        Assert.InRange(DuelModel.Turret(Blaster, 4_000, 0, 35), 0.35, 0.40);
        Assert.True(DuelModel.Turret(Blaster, 20_000, 0, 35) < 0.01);
        // Orbiting fast and close: tracking fails against a small signature
        Assert.True(DuelModel.Turret(Blaster, 1_000, 1.0, 35) < DuelModel.Turret(Blaster, 1_000, 0.1, 35));
    }

    [Fact]
    public void Missile_ByExplosionAgainstSignatureAndSpeed_AndNothingPastFlightRange()
    {
        Assert.Equal(1, DuelModel.Missile(LightMissile, 10_000, 400, 100), 3);                 // a cruiser at cruise speed
        var frig = DuelModel.Missile(LightMissile, 10_000, 35, 3_000);                         // a burning frigate
        Assert.InRange(frig, 0.1, 0.9);
        Assert.Equal(0, DuelModel.Missile(LightMissile, 45_000, 400, 100));
    }

    [Fact]
    public void ScramAndWeb_LetTheBrawlerLand_ButNotPastItsRange()
    {
        var kiter = Ship(100, LightMissile, speed: 2_500, mwd: true);
        var brawler = Ship(200, Blaster, speed: 1_000, scram: true, web: true);
        var (_, close) = DuelModel.Applied(kiter, brawler, 3_500);
        var (_, far) = DuelModel.Applied(kiter, brawler, 25_000);
        Assert.True(close > 50, $"{close}");         // scrammed and webbed: the blasters land
        Assert.Equal(0, far, 3);                     // the blasters reach nothing at 25 km
    }

    // ---- range ----

    [Fact]
    public void TheFasterKiter_PicksItsRange_AndTheBrawlerCannotApplyThere()
    {
        var kiter = Ship(120, Railgun, speed: 2_000);
        var brawler = Ship(250, Blaster, speed: 1_200);
        var plan = DuelModel.PlanRange(kiter, brawler);
        Assert.True(plan.YouControl);
        Assert.True(plan.RangeKm >= 10, $"kiter chose {plan.RangeKm} km");
        Assert.True(plan.TheirBestKm <= 7.5, $"brawler wants {plan.TheirBestKm} km");
        Assert.Contains(plan.Notes, n => n.StartsWith("they cannot apply damage at your range"));
        Assert.Equal(0, plan.TheyApplyPct);

        var flipped = DuelModel.PlanRange(brawler, kiter);
        Assert.False(flipped.YouControl);
        Assert.Contains(flipped.Notes, n => n.StartsWith("you cannot apply damage at their range"));
    }

    [Fact]
    public void RangeControl_FollowsSpeed()
    {
        Assert.True(DuelModel.RangeControl(Ship(1, Blaster, speed: 2_000), Ship(1, Blaster, speed: 1_000)) > 0.9);
        Assert.Equal(0.5, DuelModel.RangeControl(Ship(1, Blaster), Ship(1, Blaster)), 3);
        Assert.True(DuelModel.RangeControl(Ship(1, Blaster, speed: 1_000), Ship(1, Blaster, speed: 1_300)) < 0.5);
    }

    // ---- Monte Carlo ----

    [Fact]
    public void WinChance_FavoursTheStrongerShip_WithASpread_AndIsReproducible()
    {
        // Faster, so the weaker ship cannot just hold range and refuse the fight (no one dying counts half)
        var me = Ship(300, Blaster, ehp: 8_000, speed: 1_400);
        var weak = Ship(120, Blaster, ehp: 5_000);
        var even = me;
        var a = DuelModel.Simulate([new DuelModel.Prior(weak, me, 1)], theirSkill: 1.0);
        Assert.True(a.PWin > 0.9, $"{a.PWin}");
        Assert.Equal("you win", DuelModel.VerdictOf(a.PWin));

        var b = DuelModel.Simulate([new DuelModel.Prior(even, me, 1)], theirSkill: 1.0);
        Assert.InRange(b.PWin, 0.35, 0.65);
        Assert.Equal("coin flip", DuelModel.VerdictOf(b.PWin));
        Assert.True(b.Low < b.PWin && b.PWin < b.High, $"{b.Low} {b.PWin} {b.High}");   // heat moves it both ways

        Assert.Equal(b, DuelModel.Simulate([new DuelModel.Prior(even, me, 1)], theirSkill: 1.0) with { PerCandidate = b.PerCandidate });
    }

    [Fact]
    public void WinChance_WeighsTheCandidates_AndYoungPilotsHitSofter()
    {
        var me = Ship(250, Blaster, ehp: 8_000);
        var strong = Ship(400, Blaster, ehp: 9_000);
        var weak = Ship(100, Blaster, ehp: 4_000);
        var mostlyStrong = DuelModel.Simulate([new DuelModel.Prior(strong, me, 7), new DuelModel.Prior(weak, me, 3)], 1.0);
        var mostlyWeak = DuelModel.Simulate([new DuelModel.Prior(strong, me, 3), new DuelModel.Prior(weak, me, 7)], 1.0);
        Assert.True(mostlyStrong.PWin < mostlyWeak.PWin);
        Assert.True(mostlyStrong.PerCandidate[0] < 0.35 && mostlyStrong.PerCandidate[1] > 0.65);
        Assert.True(mostlyStrong.Low < 0.35 && mostlyStrong.High > 0.65);   // the spread spans both fits

        var even = Ship(250, Blaster, ehp: 8_000);
        Assert.True(DuelModel.Simulate([new DuelModel.Prior(even, me, 1)], 0.85).PWin > DuelModel.Simulate([new DuelModel.Prior(even, me, 1)], 1.0).PWin);
    }

    [Theory]
    [InlineData(100, 0.85)]
    [InlineData(800, 0.95)]
    [InlineData(2000, 1.0)]
    public void SkillMultiplier_FromCharacterAge(int days, double expected) => Assert.Equal(expected, DuelModel.SkillFromAge(days));

    [Fact]
    public void Prior_OwnLossesAndNewerLossesWeighMore()
    {
        var now = new DateTime(2026, 11, 29);
        Assert.Equal(2, DuelModel.PriorWeight(true, now, now), 3);
        Assert.Equal(0.5, DuelModel.PriorWeight(false, now.AddDays(-90), now), 3);
    }

    // ---- bait ----

    [Fact]
    public void Bait_FromTheCorpsUsualGang_OthersOnYou_AndCorpMatesInLocal()
    {
        var solo = DuelModel.JudgeBait([1, 1, 2, 1, 1], 0, 0);
        Assert.False(solo.Likely);
        Assert.Equal(1, solo.Penalty);
        Assert.Null(solo.Why);

        var gang = DuelModel.JudgeBait([6, 8, 5, 12, 7], 0, 0);
        Assert.True(gang.Likely);
        Assert.Equal(7, gang.MedianGang);
        Assert.Equal(0.6, gang.Penalty);
        Assert.Contains("gangs of 7", gang.Why);

        var friends = DuelModel.JudgeBait([], 1, 3);
        Assert.True(friends.Likely);
        Assert.Equal(0.49, friends.Penalty, 2);
        Assert.Contains("3 corp mates in Local", friends.Why);

        Assert.Equal(0.3, DuelModel.JudgeBait([20, 20, 20], 3, 5).Penalty);   // floored
    }

    [Fact]
    public void GangSizes_CountPlayersOnly()
    {
        Killmail Km(params long?[] chars) => new() { Attackers = chars.Select(c => new KillmailAttacker { CharacterId = c }).ToList() };
        Assert.Equal([3, 1], DuelService.GangSizes([Km(1, 2, 3, null), Km(4), Km((long?)null), null]).ToList());
    }

    [Fact]
    public async Task ZkillKills_ReadTheCorporationKillsList()
    {
        var handler = new MockHttpMessageHandler();
        handler.QueueJsonResponse(new[] { new { killmail_id = 7, zkb = new { hash = "abc", npc = false } } });
        var zkill = new ZkillClient(new HttpClient(handler));
        var kills = await zkill.KillsAsync("corporationID/98000001", CancellationToken.None);
        Assert.Equal("https://zkillboard.com/api/kills/corporationID/98000001/", handler.LastRequest.RequestUri!.ToString());
        Assert.Equal("abc", Assert.Single(kills).Zkb!.Hash);
    }

    // ---- what they shot you with ----

    private static FitReport Report(params WeaponReport[] weapons) => new("x",
        new FittingReport("", "", "", true, true, new SlotsReport("", "", "", "", "", "")),
        new TankReport(1000, 1000, "", [], null, 0, null, null, 0),
        new CapacitorReport(0, 0, 0, 0, null, true, 0, null),
        new DamageReport(weapons.Sum(w => w.Dps), weapons.Sum(w => w.Dps), null, weapons.Sum(w => w.Volley), null, new DamageSplit(0, 0, 0, 0), [.. weapons], null),
        new NavigationReport(1000, null, null, 3, 4, null, 1e6, 35, null, 5),
        new TargetingReport(20, 500, 5));

    [Fact]
    public void ObservedFire_FavoursFitsThatExplainIt()
    {
        var blasters = Report(new WeaponReport("Light Neutron Blaster II", "Void S", 40, 50, "") { Application = Blaster });
        const string eft = "[Comet, x]\nLight Neutron Blaster II, Void S";
        Assert.Equal(1, DuelModel.Likelihood(blasters, eft, 0.7, null));
        Assert.Equal(3, DuelModel.Likelihood(blasters, eft, 0.7, new DuelModel.Observed("light neutron blaster ii", null)));
        Assert.Equal(0.3, DuelModel.Likelihood(blasters, eft, 0.7, new DuelModel.Observed("Light Missile Launcher II", null)), 3);
        // 50 volley through 70 % of your resists, a wrecking shot at most 105: a 300 hit is not this fit
        Assert.Equal(0.2, DuelModel.Likelihood(blasters, eft, 0.7, new DuelModel.Observed(null, 300)), 3);
        Assert.Equal(1, DuelModel.Likelihood(blasters, eft, 0.7, new DuelModel.Observed(null, 90)));
    }

    // ---- the verdict and eve_duel's answer ----

    private static DuelService.Candidate Candidate(double pWin, double weight = 1, bool scram = false)
    {
        var side = new DuelService.Side(100, 5000, 0, 1000, [0.25, 0.25, 0.25, 0.25]);
        var plan = DuelModel.PlanRange(Ship(120, Railgun, speed: 2_000), Ship(250, Blaster, speed: 1_200));
        return DuelService.WithOdds(DuelService.Judge("their own loss", new DateTime(2026, 11, 1), "[Comet, x]", side, side, scram, false, false, false)
            with { Range = plan, Weight = weight }, pWin);
    }

    [Fact]
    public void Verdict_IsDrivenByTheWinChance_InTheOldWording()
    {
        var odds = new DuelModel.Odds(0.8, 0.7, 0.9, [0.8]);
        var (verdict, spoken) = DuelService.Summarize([Candidate(0.8)], odds, DuelModel.JudgeBait([], 0, 0));
        Assert.Equal("You win against every fit seen. Win chance 80% (70-90%).", verdict[..56]);
        Assert.Contains("you are faster", verdict);
        Assert.Equal("You likely win.", spoken);

        // The same duel against a corp that roams in gangs: bait
        var (baitVerdict, baitSpoken) = DuelService.Summarize([Candidate(0.8)], odds, DuelModel.JudgeBait([8, 9, 10], 0, 0));
        Assert.Contains("Win chance 48% (42-54%)", baitVerdict);
        Assert.Contains("Bait likely: their corp usually kills in gangs of 9.", baitVerdict);
        Assert.StartsWith("Coin flip. Bait likely.", baitSpoken);

        var (_, lose) = DuelService.Summarize([Candidate(0.1, scram: true)], new DuelModel.Odds(0.1, 0.05, 0.2, [0.1]), DuelModel.JudgeBait([], 0, 0));
        Assert.Equal("You likely lose. He can hold you.", lose);

        // You are the slow brawler: they pick a range you cannot reach
        var kited = Candidate(0.1) with { Range = DuelModel.PlanRange(Ship(250, Blaster, speed: 1_200), Ship(120, Railgun, speed: 2_000)) };
        var (kitedVerdict, kitedSpoken) = DuelService.Summarize([kited], new DuelModel.Odds(0.1, 0.05, 0.2, [0.1]), DuelModel.JudgeBait([], 0, 0));
        Assert.Contains("you cannot apply damage at their range", kitedVerdict);
        Assert.StartsWith("You likely lose. He out-ranges you.", kitedSpoken);
    }

    [Theory]
    [InlineData(0.7, "you win")]
    [InlineData(0.5, "coin flip")]
    [InlineData(0.3, "you lose")]
    public void PerFitVerdict_FromItsWinChance(double p, string expected) => Assert.Equal(expected, Candidate(p).Verdict);

    [Fact]
    public void DuelAnswer_KeepsEveryOriginalField_AndAddsTheNewOnes()
    {
        var c = Candidate(0.6);
        var r = new DuelService.Result("Pilot", "Comet", [c], "Depends.", "Coin flip.", 0.6, 0.4, 0.7, 0.6, DuelModel.JudgeBait([], 0, 0), 0.95, 900);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(DuelTools.Shape(r)));
        var root = doc.RootElement;
        foreach (var key in new[] { "pilot", "ship", "verdict", "fits", "note", "p_win", "p_win_low", "p_win_high", "bait" })
            Assert.True(root.TryGetProperty(key, out _), key);
        var fit = root.GetProperty("fits")[0];
        foreach (var key in new[] { "source", "lost", "verdict", "they_kill_you_s", "you_kill_them_s", "their_dps", "their_ehp_vs_you", "their_speed",
                     "your_dps", "your_ehp_vs_them", "your_speed", "tackle", "fit", "p_win", "range" })
            Assert.True(fit.TryGetProperty(key, out _), key);
        Assert.Equal("coin flip", fit.GetProperty("verdict").GetString());
    }

    [Fact]
    public void DuelAnswer_ReportsMissingFitItems()
    {
        var c = Candidate(0.6) with { Unknown = ["type 123456789"] };
        var r = new DuelService.Result("Pilot", "Comet", [c], "Depends.", "Coin flip.");
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(DuelTools.Shape(r)));
        var root = doc.RootElement;
        Assert.Equal("1 not recognised; stats exclude them", root.GetProperty("warning").GetString());
        Assert.Equal("type 123456789", root.GetProperty("unknown")[0].GetString());
        Assert.Equal("type 123456789", root.GetProperty("fits")[0].GetProperty("unknown")[0].GetString());
    }

    // ---- the fit engine's weapon data ----

    private static readonly Lazy<(SdeLite Sde, DogmaData Dogma)?> Data = new(() =>
    {
        if (!File.Exists(TestData.SdeZip)) return null;
        var sde = SdeService.BuildFromZip(TestData.SdeZip, CancellationToken.None);
        sde.Index();
        return (sde, ClientEffects.Patch(DogmaData.Build(TestData.SdeZip, sde, CancellationToken.None)));
    });

    private static FitReport Stats(string eft)
    {
        var (sde, dogma) = Data.Value!.Value;
        var fit = FitParser.Parse(eft, sde, dogma);
        var e = new FitEngine(dogma, sde, fit.ShipTypeId);
        foreach (var m in fit.Modules) e.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
        foreach (var s in sde.Skills.Keys.Where(s => sde.Types[s].Published)) e.AddSkill(s, 5);
        e.Wire();
        return FitStats.Compute(e);
    }

    [SdeFact]
    public void FitReport_CarriesWeaponApplication_ForTheRangeModel()
    {
        var incursus = Stats("""
            [Incursus, blasters]
            Light Neutron Blaster II, Void S
            Light Neutron Blaster II, Void S
            Light Neutron Blaster II, Void S

            1MN Afterburner II
            Warp Scrambler II
            """);
        var kestrel = Stats("""
            [Kestrel, kite]
            Light Missile Launcher II, Scourge Light Missile
            Light Missile Launcher II, Scourge Light Missile
            Light Missile Launcher II, Scourge Light Missile
            Light Missile Launcher II, Scourge Light Missile

            5MN Microwarpdrive II
            """);
        var blaster = incursus.Damage.Weapons[0].Application!;
        Assert.False(blaster.Missile);
        Assert.InRange(blaster.OptimalM, 500, 3_000);
        Assert.True(blaster.FalloffM > 0 && blaster.Tracking > 0);
        Assert.Equal(40_000, blaster.OptimalSigRadiusM);
        var missile = kestrel.Damage.Weapons[0].Application!;
        Assert.True(missile.Missile);
        Assert.InRange(missile.FlightRangeM, 20_000, 80_000);
        Assert.True(missile.ExplosionRadiusM > 0 && missile.ExplosionVelocity > 0 && missile.Drf > 0);

        // eve_fit_stats' output does not change
        Assert.DoesNotContain("Application", JsonSerializer.Serialize(incursus));

        // The MWD Kestrel picks a long range where the blasters land nothing
        var plan = DuelModel.PlanRange(DuelModel.ShipOf(kestrel, false, false), DuelModel.ShipOf(incursus, true, false));
        Assert.True(plan.YouControl);
        Assert.True(plan.RangeKm >= 10, $"{plan.RangeKm} km");
        Assert.Contains(plan.Notes, n => n.StartsWith("they cannot apply damage at your range"));

        // On paper the blasters win (three times the DPS); kiting, the Kestrel does
        var paper = DuelService.Judge("their own loss", DateTime.UtcNow, "[Incursus, blasters]",
            new DuelService.Side(incursus.Damage.Dps, incursus.Tank.Ehp, 0, incursus.Navigation.Speed(), [0.25, 0.25, 0.25, 0.25]),
            new DuelService.Side(kestrel.Damage.Dps, kestrel.Tank.Ehp, 0, kestrel.Navigation.Speed(), [0.25, 0.25, 0.25, 0.25]),
            true, false, false, false);
        Assert.Equal("you lose", paper.Verdict);
        var odds = DuelModel.Simulate([new DuelModel.Prior(DuelModel.ShipOf(incursus, true, false), DuelModel.ShipOf(kestrel, false, false), 1)], 1.0);
        Assert.Equal("you win", DuelService.WithOdds(paper, odds.PerCandidate[0]).Verdict);
    }
}
