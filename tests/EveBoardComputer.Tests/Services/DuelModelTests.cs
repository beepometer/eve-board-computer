using System.Net;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Services;

/// <summary>The duel's range model and sampled fit evidence.</summary>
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
        Assert.True(plan.TheirDpsAtYourBest < plan.TheirDpsAtTheirBest);
        Assert.Equal(0, plan.TheyApplyPct);

        var flipped = DuelModel.PlanRange(brawler, kiter);
        Assert.False(flipped.YouControl);
        Assert.Equal(plan.TheirDpsAtYourBest, flipped.YourDpsAtTheirBest);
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

    private static DuelService.Candidate Candidate()
    {
        var side = new DuelService.Side(100, 5000, 5, 1000, [0.25, 0.25, 0.25, 0.25]);
        var plan = DuelModel.PlanRange(Ship(120, Railgun, speed: 2_000), Ship(250, Blaster, speed: 1_200));
        return DuelService.CompareTank("their own loss", new DateTime(2026, 11, 1), "[Comet, Sample]",
            side, side, true, false, false, true) with { Range = plan };
    }

    [Fact]
    public void DuelAnswer_ReportsSampledFitsAndTankEvidenceWithoutOutcomePredictions()
    {
        var result = new DuelService.Result("Demo Pilot", "Comet", [Candidate()], new(4, 8, 1, 2));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(DuelTools.Shape(result)));
        var root = doc.RootElement;
        var fit = root.GetProperty("fits")[0];
        foreach (var key in new[] { "verdict", "p_win", "p_win_low", "p_win_high", "spoken", "bait" })
        {
            Assert.False(root.TryGetProperty(key, out _), key);
            Assert.False(fit.TryGetProperty(key, out _), key);
        }
        Assert.Equal(1, root.GetProperty("sampled_fits").GetInt32());
        Assert.Contains("constant repairs", root.GetProperty("assumptions").GetString());
        Assert.True(fit.GetProperty("neutralizer").GetBoolean());
        Assert.Equal("scram", fit.GetProperty("tackle")[0].GetString());
        Assert.True(fit.GetProperty("range").GetProperty("their_preferred").GetProperty("their_dps").GetInt32() > 0);
        Assert.True(fit.GetProperty("they_kill_you_s").GetDouble() > 0);
    }

    [Fact]
    public void DuelFitDetail_UsesThePathAdvertisedOnPageTwo()
    {
        var first = Candidate();
        var second = first with { Fit = "[Comet, Second fit]" };
        var result = new DuelService.Result("Demo Pilot", "Comet", [first, second]);
        using var pageOne = Read();
        var cursor = pageOne.RootElement.GetProperty("next_cursor").GetString();
        using var pageTwo = Read(cursor: cursor);
        var row = Assert.Single(pageTwo.RootElement.GetProperty("fits").EnumerateArray());
        var path = Assert.Single(row.GetProperty("detail_fields").EnumerateObject()).Name;
        Assert.Equal("/fits/1/fit", path);
        using var detail = Read(detail: path);
        Assert.Equal(second.Fit, detail.RootElement.GetProperty("data").GetString());

        JsonDocument Read(string? detail = null, string? cursor = null) => JsonDocument.Parse(ToolOutput.Serialize(
            DuelTools.Project(result, new ReferencePage(new { detail }, 1, cursor, default), detail)));
    }

    [Fact]
    public void DuelAnswer_ReportsMissingFitItems()
    {
        var c = Candidate() with { Unknown = ["type 123456789"] };
        var r = new DuelService.Result("Demo Pilot", "Comet", [c]);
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
        Assert.True(plan.TheirDpsAtYourBest < plan.TheirDpsAtTheirBest);

        // On paper the blasters win (three times the DPS); kiting, the Kestrel does
        var paper = DuelService.CompareTank("their own loss", DateTime.UtcNow, "[Incursus, blasters]",
            new DuelService.Side(incursus.Damage.Dps, incursus.Tank.Ehp, 0, incursus.Navigation.Speed(), [0.25, 0.25, 0.25, 0.25]),
            new DuelService.Side(kestrel.Damage.Dps, kestrel.Tank.Ehp, 0, kestrel.Navigation.Speed(), [0.25, 0.25, 0.25, 0.25]),
            true, false, false, false);
        Assert.True(paper.TheyKillMeS < paper.IKillThemS);
        Assert.True(plan.TheirDpsApplied < plan.YourDpsApplied);
    }
}
