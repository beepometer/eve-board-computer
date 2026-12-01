using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

/// <summary>The typed fit report the engine, duels and mission plans read (real SDE, all skills V).</summary>
public sealed class FitAnalysisServiceTests
{
    private static readonly Lazy<FitAnalysisService> Service = new(() =>
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) }, NullLogger<SdeService>.Instance);
        return new FitAnalysisService(new DogmaService(sde, NullLogger<DogmaService>.Instance), sde, null!);
    });

    private const string Drake = "[Drake, T]\nDamage Control II\n\n50MN Microwarpdrive II\nLarge Shield Extender II\nMedium Shield Booster II\n\nHeavy Missile Launcher II, Scourge Heavy Missile\nHeavy Missile Launcher II, Scourge Heavy Missile\n\nHobgoblin II x5";

    [Theory]
    [InlineData("-1,0,2,0")]
    [InlineData("0,0,0,0")]
    [InlineData("NaN,0,1,0")]
    [InlineData("0,Infinity,1,0")]
    [InlineData("1e308,1e308,0,0")]
    [InlineData("1,1,1")]
    public async Task InvalidDamageWeightsReturnAnEnemyParameterError(string enemy)
    {
        var (result, failed) = await ToolRunner.WithErrorTrackingAsync<string>(async () =>
            await FitTools.FitStatsTool(null!, null!, null!, Drake, "all5", enemy));
        Assert.True(failed);
        Assert.Contains("enemy", result);
    }

    [Fact]
    public void DamageProfileNormalizesValidRatios()
        => Assert.Equal([0d, 0.4, 0.6, 0d], FitTools.ParseProfile("0,4,6,0")!);

    [Fact]
    public async Task FitSkillFallbackRequiresAnOmittedBaselineAndNoLogin()
    {
        Assert.Equal("all5", FitAnalysisService.ResolveSkillMode(new(Drake), false, () => true));
        Assert.Equal("mine", FitAnalysisService.ResolveSkillMode(new(Drake), false, () => false));
        Assert.Equal("mine", FitAnalysisService.ResolveSkillMode(new(Drake, "mine"), false, () => true));
        Assert.Equal("trained", FitAnalysisService.ResolveSkillMode(new(Drake, " TRAINED "), false, () => true));
        Assert.Equal("mine", FitAnalysisService.ResolveSkillMode(new(Drake, Character: "Demo Pilot"), false, () => true));
        Assert.Equal("mine", FitAnalysisService.ResolveSkillMode(new("current"), false, () => true));
        var (result, failed) = await ToolRunner.WithErrorTrackingAsync<string>(async () =>
            await FitTools.FitStatsTool(null!, null!, null!, Drake, "bogus"));
        Assert.True(failed);
        Assert.Contains("skills", result);
    }

    [SdeFact]
    public async Task Report_GivesTankRepsDamageAndNavigation()
    {
        var r = await Service.Value.AnalyzeAsync(new FitAnalysisRequest(Drake, "all5"), CancellationToken.None);
        var s = r.Fit.Stats;
        Assert.Equal("all skills V", r.SkillNote);
        Assert.Null(r.CompareWith);
        Assert.Equal("Drake", s.Ship);
        Assert.Equal(s.Tank.Layers.Sum(l => l.Hp), s.Tank.Hp, 0);
        Assert.True(s.Tank.Layer("shield").Hp > s.Tank.Layer("armor").Hp);
        Assert.True(s.Tank.ShieldBoostHpPerSecond > 0);
        Assert.Null(s.Tank.ArmorRepHpPerSecond);
        Assert.Equal("50MN Microwarpdrive II", s.Navigation.PropModule);
        Assert.Equal(s.Navigation.VelocityWithProp, s.Navigation.Speed());
        Assert.Equal(s.Navigation.AlignWithPropSeconds, s.Navigation.Align());
        Assert.True(s.Damage.DroneDps > 0);
        Assert.Equal(1, s.Damage.ByTypeDps.Shares()!.Sum(), 6);
        Assert.Equal(s.Damage.Dps, s.Damage.ByTypeDps.ToArray().Sum(), 0);
    }

    [SdeFact]
    public async Task TacticalDestroyer_HasEveryModeInBrief_AndAProfileChangesTheEhp()
    {
        const string confessor = "[Confessor, T]\nDamage Control II\n\n1MN Afterburner II\n\nSmall Focused Pulse Laser II, Scorch S";
        var omni = await Service.Value.AnalyzeAsync(new FitAnalysisRequest(confessor, "all5", TacticalMode: "propulsion"), CancellationToken.None);
        Assert.Equal("propulsion", omni.Fit.Mode);
        Assert.Equal(["defense", "propulsion", "sharpshooter"], omni.Fit.Modes!.Keys.ToArray());
        Assert.Equal(omni.Fit.Stats.Navigation.Speed(), omni.Fit.Modes["propulsion"].SpeedWithProp);

        var em = await Service.Value.AnalyzeAsync(new FitAnalysisRequest(confessor, "all5", [1, 0, 0, 0], TacticalMode: "propulsion"), CancellationToken.None);
        Assert.NotEqual(omni.Fit.Stats.Tank.Ehp, em.Fit.Stats.Tank.Ehp);
    }

    [SdeFact]
    public async Task BadInput_IsTheCallersMistake()
        => await Assert.ThrowsAnyAsync<ArgumentException>(() => Service.Value.AnalyzeAsync(new FitAnalysisRequest("no header", "all5"), CancellationToken.None));
}
