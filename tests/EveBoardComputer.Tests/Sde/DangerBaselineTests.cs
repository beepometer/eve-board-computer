using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Sde;

public sealed class DangerBaselineTests
{
    private const string Header = "kill_datetime,kill_solarsystem_id,victim_ship_type_id,victim_corporation_id,victim_alliance_id,victim_faction_id,killer_ship_type_id,killer_corporation_id,killer_alliance_id,killer_faction_id,ccp_isk_lost,ccp_isk_destroyed,zkb_isk_destroyed,zkb_isk_lost";

    private static DangerBaseline Build(params string[] rows)
        => DangerBaseline.FromCsv(new StringReader(Header + "\n" + string.Join("\n", rows)), "202610");

    [Fact]
    public void CountsShipLossesPerHour_SkippingCapsules()
    {
        var b = Build(
            "2026-10-01 18:05:00,30002813,587,1,-1,-1,1,1,-1,-1,0,0,0,0",
            "2026-10-01 18:06:00,30002813,670,1,-1,-1,1,1,-1,-1,0,0,0,0",
            "2026-10-01 18:07:00,30002813,33328,1,-1,-1,1,1,-1,-1,0,0,0,0",
            "2026-10-02 18:30:00,30002813,587,1,-1,-1,1,1,-1,-1,0,0,0,0",
            "2026-10-02 03:00:00,30000142,587,1,-1,-1,1,1,-1,-1,0,0,0,0");

        Assert.Equal(2, b.Days);
        Assert.Equal(2, b.Systems[30002813][18]);
        Assert.Equal(1.0, b.Expected(30002813, 18));
        Assert.Equal(3, b.MonthTotal(30002813) + b.MonthTotal(30000142));
    }

    [Fact]
    public void Compare_FlagsOnlyRealSpikes()
    {
        var b = Build(Enumerable.Range(1, 30).Select(d => $"2026-10-{d:00} 18:00:00,30002813,587,1,-1,-1,1,1,-1,-1,0,0,0,0").ToArray());

        Assert.Null(b.Compare(30002813, 2, 18));      // under three kills: never an alarm
        Assert.Null(b.Compare(30002813, 1, 3));
        Assert.Equal("3 times its usual for this hour", b.Compare(30002813, 3, 18)); // usual 1/hour at 18:00
        Assert.Equal("12 times its usual for this hour", b.Compare(30002813, 4, 3)); // nothing usually at 03:00
        Assert.Contains(b.Hours(30002813)!.Value.Busiest, new[] { 17, 18 }); // the two-hour window around 18:00
    }
}
