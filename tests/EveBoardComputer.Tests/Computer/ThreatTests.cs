using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

public sealed class ThreatTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 18, 0, 0, DateTimeKind.Utc);
    private const long Osoggur = 1, Next = 2, Further = 3, Far = 4, Gate = 50_000_123;

    private static ThreatField.Attacker A(long id, long corp = 900, long? alliance = 99, long group = 420, string ship = "Thrasher", bool smart = false)
        => new(id, corp, alliance, group, ship, smart);

    private static ThreatField.Kill K(int minute, long system, long? gate, long victimGroup, List<ThreatField.Attacker> attackers, bool pod = false)
        => new(T0.AddMinutes(minute), system, gate, victimGroup, pod ? "Capsule" : "ship", pod, attackers);

    [Fact]
    public void SameAttackers_KillingOnOneGate_IsACamp()
    {
        var f = new ThreatField();
        var campers = new List<ThreatField.Attacker> { A(1), A(2), A(3, group: 27, ship: "Typhoon"), A(4) };
        f.Add(K(0, Osoggur, Gate, 28, campers));             // an industrial
        f.Add(K(1, Osoggur, Gate, ThreatField.CapsuleGroup, campers, pod: true));
        f.Add(K(9, Osoggur, Gate, 25, campers));             // a frigate
        var camp = Assert.Single(f.Camps(T0.AddMinutes(10)));
        Assert.True(camp.Probability >= 0.7, $"p = {camp.Probability}");
        Assert.Equal((2, 1, 4), (camp.Kills, camp.Pods, camp.Pilots));
        Assert.Contains("same attackers", camp.Reasons);
    }

    [Fact]
    public void OneKillOnAGate_OrAnOldCamp_IsNot()
    {
        var f = new ThreatField();
        f.Add(K(0, Osoggur, Gate, 28, [A(1), A(2)]));
        Assert.True(f.Camps(T0.AddMinutes(1))[0].Probability < 0.4);
        f.Add(K(2, Osoggur, Gate, 25, [A(1), A(2)]));
        Assert.True(f.Camps(T0.AddMinutes(44))[0].Probability < 0.7); // quiet for 40+ minutes
    }

    [Fact]
    public void Smartbombs_RaiseTheCampScore()
    {
        var f = new ThreatField();
        f.Add(K(0, Osoggur, Gate, 28, [A(1, smart: true)]));
        f.Add(K(5, Osoggur, Gate, 28, [A(2)]));
        Assert.Contains("smartbombs", f.Camps(T0.AddMinutes(6))[0].Reasons);
    }

    private static LiveKill Sighting(ReplayEngine replay, long id, long system, params long[] attackers) => new()
    {
        KillmailId = id,
        Esi = new()
        {
            KillmailTime = replay.Time.GetUtcNow().UtcDateTime, SolarSystemId = system,
            Attackers = attackers.Select(pilot => new ZkillAttacker { CharacterId = pilot, AllianceId = 99, ShipTypeId = 608 }).ToList()
        }
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GangTracksRequireSharedAttackersEvenWithinAnAlliance(bool overlaps)
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetOnline(true);

        replay.Killfeed.ProcessKill(Sighting(replay, 1, ReplayEngine.Sujarento, 1, 2));
        replay.Time.Advance(TimeSpan.FromMinutes(1));
        replay.Killfeed.ProcessKill(Sighting(replay, 2, ReplayEngine.Okkamon, overlaps ? 2 : 3, 4));

        var tracks = replay.Killfeed.Threats.Gangs(replay.Time.GetUtcNow().UtcDateTime);
        Assert.Equal(overlaps ? 1 : 2, tracks.Count);
        Assert.Equal(overlaps ? 2 : 1, tracks[0].Trail.Count);
        var alert = Assert.Single(replay.Alerts.All, a => a.RuleId == "threat.gang");
        Assert.Equal(2, alert.Priority);
        Assert.Equal(overlaps, alert.Payload!.Value.GetProperty("closing").GetBoolean());
        Assert.Equal(overlaps ? 3 : 2, alert.Payload.Value.GetProperty("pilots").GetInt32());
    }

    [Fact]
    public void AGang_KillingCloserAndCloser_IsClosing_WithAnArrivalTime()
    {
        var f = new ThreatField();
        var gang = new List<ThreatField.Attacker> { A(1), A(2), A(3, group: 25, ship: "Atron") };
        f.Add(K(0, Far, null, 28, gang));
        f.Add(K(3, Further, null, 28, gang));
        f.Add(K(5, Next, null, 28, gang));
        var g = Assert.Single(f.Gangs(T0.AddMinutes(5)));
        Assert.Equal(3, g.Pilots);
        Assert.Equal(45, g.SecondsPerJump);                    // destroyers and frigates
        int? JumpsTo(long s) => s switch { Next => 1, Further => 2, Far => 3, _ => 0 };
        var ap = ThreatField.Approach(g, JumpsTo, T0.AddMinutes(5))!.Value;
        Assert.Equal((1, true), (ap.Jumps, ap.Closing));
        Assert.Equal(TimeSpan.FromSeconds(45), ap.Earliest);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(5, true)]
    public void LatestLegDeterminesWhetherTheGangIsApproaching(int middleDistance, bool closing)
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        var map = new SdeLite();
        for (long system = 1; system <= 7; system++)
        {
            map.Systems[system] = new($"System {system}", 0.3, 1, 1);
            map.Gates[system] = [system + 1];
        }
        replay.Pilot.SetSde(map);
        replay.Pilot.MoveTo(1, 7);
        replay.Pilot.SetOnline(true);
        const long lastSystem = 5; // four jumps; only a closing gang warrants a warning at this distance

        replay.Killfeed.ProcessKill(Sighting(replay, 1, 7, 1, 2));
        replay.Time.Advance(TimeSpan.FromMinutes(1));
        replay.Killfeed.ProcessKill(Sighting(replay, 2, 1 + middleDistance, 1, 2));
        replay.Time.Advance(TimeSpan.FromMinutes(1));
        replay.Killfeed.ProcessKill(Sighting(replay, 3, lastSystem, 1, 2));

        var now = replay.Time.GetUtcNow().UtcDateTime;
        var gang = Assert.Single(replay.Killfeed.Threats.Gangs(now));
        var approach = ThreatField.Approach(gang, replay.Pilot.JumpsTo, now)!.Value;
        Assert.Equal((4, closing), (approach.Jumps, approach.Closing));
        Assert.Equal(closing, replay.Alerts.All.Any(a => a is { RuleId: "threat.gang", SystemId: lastSystem }));
    }

    [Fact]
    public void Local_RepeatPaste_ReportsWhoArrived()
    {
        var m = new ScanMemory();
        Assert.Null(m.Local(["Alpha", "Bravo"], 30002187, T0));
        var d = m.Local(["Alpha", "Charlie", "Delta"], 30002187, T0.AddMinutes(2))!;
        Assert.Equal(["Charlie", "Delta"], d.Arrived);
        Assert.Equal(["Bravo"], d.Left);
        Assert.Null(m.Local(["Alpha"], 30000142, T0.AddMinutes(3))); // new system: new baseline
    }

    [Fact]
    public void DScan_TwoPastes_ShowWhatIsClosingInWarp()
    {
        var m = new ScanMemory();
        var first = m.Scan("Hunter's Ship\tHecate\t14.2 AU\nSome Wreck\tThrasher Wreck\t2.1 AU", T0);
        Assert.Empty(first.Closing);
        var second = m.Scan("Hunter's Ship\tHecate\t0.5 AU\nSome Wreck\tThrasher Wreck\t2.1 AU\nNew Guy\tSabre\t5 AU\nProbe\tCombat Scanner Probe\t3 AU", T0.AddSeconds(5));
        var c = Assert.Single(second.Closing);
        Assert.Equal(("Hecate", 14.2, 0.5), (c.Type, c.FromAu, c.ToAu));
        Assert.True(c.AuPerSecond > 2);
        Assert.Contains("Sabre", second.NewTypes);
        Assert.True(second.CombatProbes);
    }
}
