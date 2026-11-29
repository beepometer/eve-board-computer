using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class DuelToolsTests
{
    private static DuelService.Side S(double dps, double ehp, double reps = 0, double speed = 1000) => new(dps, ehp, reps, speed, [0.25, 0.25, 0.25, 0.25]);

    [Fact]
    public async Task DuelSample_DeduplicatesAndFillsWithUsablePublicLosses()
    {
        ZkillKill Loss(long id) => new() { KillmailId = id, Zkb = new ZkillMeta { Hash = $"hash-{id}" } };
        var requested = new List<long>();
        var sample = await DuelService.SampleLossesAsync([Loss(1)], () => Task.FromResult(new List<ZkillKill>
            { Loss(1), Loss(2), Loss(3), Loss(3), Loss(4) }),
            (id, _) =>
            {
                requested.Add(id);
                return Task.FromResult<Killmail?>(id == 2 ? null : new Killmail
                    { KillmailId = id, Victim = new KillmailVictim { ShipTypeId = 587 } });
            }, 587, 3);

        Assert.Equal(new long[] { 1, 3, 4 }, sample.Select(x => x.Mail.KillmailId));
        Assert.Equal("their own loss", sample[0].Source);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, requested);
    }

    [Fact]
    public void TimeToKill_CountsRepairs_AndNeverWhenTheyOutRepair()
    {
        Assert.Equal(100, DuelService.Ttk(10_000, 120, 20));
        Assert.True(double.IsPositiveInfinity(DuelService.Ttk(10_000, 50, 60)));
    }

    [Theory]
    [InlineData(300, 200, "you win")]      // you kill them in 30 s, they need 50 s
    [InlineData(100, 300, "you lose")]
    [InlineData(200, 220, "coin flip")]
    public void Verdict_ComparesBothClocks(double myDps, double theirDps, string expected)
    {
        var c = DuelService.Judge("test", DateTime.UtcNow, "", them: S(theirDps, 9000), me: S(myDps, 10_000), false, false, false, false);
        Assert.Equal(expected, c.Verdict);
    }

    [Fact]
    public void Neuts_AreCalledOut_WhenItIsNotAClearWin()
        => Assert.Contains("neuts", DuelService.Judge("t", DateTime.UtcNow, "", S(220, 9000), S(200, 10_000), true, false, false, neut: true).Verdict);

    [Fact]
    public void Fit_IsRebuiltFromKillmailSlotFlags()
    {
        var sde = new SdeLite();
        sde.Groups[1] = new SdeGroup("Frigate", 6);
        sde.Groups[2] = new SdeGroup("Energy Weapon", 7);
        sde.Groups[3] = new SdeGroup("Frequency Crystal", 8);
        sde.Groups[4] = new SdeGroup("Damage Control", 7);
        sde.Groups[5] = new SdeGroup("Combat Drone", 18);
        sde.Types[1] = new SdeType("Punisher", 1, true, 1);
        sde.Types[2] = new SdeType("Small Focused Pulse Laser II", 2, true, 1);
        sde.Types[3] = new SdeType("Scorch S", 3, true, 1);
        sde.Types[4] = new SdeType("Damage Control II", 4, true, 1);
        sde.Types[5] = new SdeType("Warrior II", 5, true, 1);
        sde.Index();
        var victim = new KillmailVictim
        {
            ShipTypeId = 1,
            Items =
            [
                new KillmailItem { ItemTypeId = 4, Flag = 11, QuantityDestroyed = 1 },
                new KillmailItem { ItemTypeId = 2, Flag = 27, QuantityDropped = 1 },
                new KillmailItem { ItemTypeId = 3, Flag = 27, QuantityDestroyed = 1 },
                new KillmailItem { ItemTypeId = 2, Flag = 28, QuantityDestroyed = 1 },
                new KillmailItem { ItemTypeId = 5, Flag = 87, QuantityDestroyed = 1 },
                new KillmailItem { ItemTypeId = 5, Flag = 87, QuantityDropped = 1 },
                new KillmailItem { ItemTypeId = 3, Flag = 5, QuantityDropped = 100 }, // cargo: not part of the fit
            ]
        };
        var eft = DuelService.EftFromKillmail(victim, sde);
        Assert.StartsWith("[Punisher, Lost]", eft);
        Assert.Contains("Damage Control II", eft);
        Assert.Contains("Small Focused Pulse Laser II, Scorch S", eft);
        Assert.Contains("\nSmall Focused Pulse Laser II\n", eft);
        Assert.EndsWith("Warrior II x2", eft);
        Assert.DoesNotContain("x100", eft);
    }
}
