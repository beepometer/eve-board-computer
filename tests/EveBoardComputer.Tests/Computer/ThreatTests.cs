using EveBoardComputer.Computer;
using System.Text.Json;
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
        => new(T0.AddMinutes(minute), system, gate, victimGroup, pod ? "Capsule" : "ship", pod, attackers) { VictimId = 100 + minute };

    [Fact]
    public void SameAttackers_KillingOnOneGate_IsACamp()
    {
        var f = new ThreatField();
        var campers = new List<ThreatField.Attacker> { A(1), A(2), A(3, group: 27, ship: "Typhoon"), A(4) };
        f.Add(K(0, Osoggur, Gate, 28, campers));             // an industrial
        f.Add(K(1, Osoggur, Gate, ThreatField.CapsuleGroup, campers, pod: true) with { VictimId = 100 });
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

    [Fact]
    public void SameCamperSeenElsewhereAfterTheLastKill()
    {
        var field = new ThreatField();
        field.Add(K(0, Osoggur, Gate, 28, [A(1), A(2)]));
        field.Add(K(2, Osoggur, Gate, 25, [A(1), A(2)]));
        field.Add(K(3, Far, null, 25, [A(99)]));
        Assert.Null(Assert.Single(field.Camps(T0.AddMinutes(4))).Elsewhere);

        field.Add(K(5, Further, null, 25, [A(2)]));
        var camp = Assert.Single(field.Camps(T0.AddMinutes(7)));
        Assert.Equal(Further, camp.Elsewhere);
        Assert.Equal(T0.AddMinutes(5), camp.ElsewhereAt);

        field.Add(K(8, Osoggur, Gate, 25, [A(2)]));
        Assert.Null(Assert.Single(field.Camps(T0.AddMinutes(9))).Elsewhere);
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
        Assert.Equal(2, alert.Payload.Value.GetProperty("pilots").GetInt32());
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
        var ap = ThreatField.Approach(g, JumpsTo)!.Value;
        Assert.Equal((1, true), (ap.Jumps, ap.Closing));
        Assert.Equal(TimeSpan.FromSeconds(45), ap.Travel);
    }

    [Fact]
    public void HeydielesAlertUsesTravelTimeAndShipsFromTheLatestSighting()
    {
        var received = new DateTime(2026, 12, 5, 19, 30, 26, DateTimeKind.Utc);
        using var replay = new ReplayEngine(received, new ComputerConfig());
        var map = ReplayEngine.Sde();
        const long heydieles = 30004979, earlier = 30004980;
        map.Systems[heydieles] = new("Heydieles", 0.3, 1, 1);
        map.Systems[earlier] = new("Fliet", 0.3, 1, 1);
        map.Gates[ReplayEngine.Sujarento].Add(heydieles);
        map.Gates[heydieles] = [ReplayEngine.Sujarento, earlier];
        map.Gates[earlier] = [heydieles];
        map.Types[626] = map.Types[626] with { Name = "Osprey Navy Issue" };
        map.Types[16240] = map.Types[16240] with { Name = "Hecate" };
        map.Types[608] = map.Types[608] with { Name = "Wolf" };
        replay.Pilot.SetSde(map);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetOnline(true);

        // The capture records the alert and hulls. Reconstruct a delayed kill and a ship change.
        replay.Killfeed.ProcessKill(Kill(1, earlier, received.AddMinutes(-5), 608));
        replay.Killfeed.ProcessKill(Kill(2, heydieles, received.AddSeconds(-210), 626));

        var alert = Assert.Single(replay.Alerts.All, a => a.RuleId == "threat.gang");
        Assert.Equal("2-pilot gang (Osprey Navy Issue, Hecate) seen in Heydieles, 4 jumps out. About 4 minutes of travel.",
            alert.Text);
        Assert.Equal(4, alert.Payload!.Value.GetProperty("travel_min").GetDouble());

        static LiveKill Kill(long id, long system, DateTime at, long hull) => new()
        {
            KillmailId = id,
            Esi = new()
            {
                KillmailTime = at, SolarSystemId = system,
                Attackers =
                [
                    new() { CharacterId = 1, AllianceId = 99011952, ShipTypeId = hull },
                    new() { CharacterId = 2, AllianceId = 99011952, ShipTypeId = 16240 }
                ]
            }
        };
    }

    [Fact]
    public void GangHistoryFollowsCurrentPositionAndPilot()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig());
        var first = new EveBoardComputer.Auth.StoredCharacter(101, "Demo Pilot", "", [], T0);
        var second = new EveBoardComputer.Auth.StoredCharacter(102, "Demo Pilot 2", "", [], T0);
        replay.Pilot.SetRoster([first, second], first);
        replay.Pilot.MoveTo(ReplayEngine.Jita, 5);
        replay.Pilot.MoveTo(ReplayEngine.Tama, () => 5, characterId: second.CharacterId);
        replay.Killfeed.ProcessKill(Sighting(replay, 1, ReplayEngine.Sujarento, 1, 2));
        replay.Time.Advance(TimeSpan.FromMinutes(1));
        replay.Killfeed.ProcessKill(Sighting(replay, 2, ReplayEngine.Okkamon, 1, 2));

        Assert.Empty(Gangs());
        replay.Pilot.SetRoster([first, second], second);
        var gang = Assert.Single(Gangs());
        Assert.Equal(2, gang.GetProperty("jumps").GetInt32());
        Assert.True(gang.GetProperty("closing").GetBoolean());
        Assert.Equal(["Sujarento", "Okkamon"], gang.GetProperty("trail").EnumerateArray().Select(x => x.GetString()));
        replay.Pilot.MoveTo(ReplayEngine.Jita, 5);
        Assert.Empty(Gangs());
        replay.Pilot.MoveTo(ReplayEngine.Kedama, 5);
        Assert.Equal(1, Assert.Single(Gangs()).GetProperty("jumps").GetInt32());

        JsonElement.ArrayEnumerator Gangs() => JsonSerializer.SerializeToElement(replay.Killfeed.ThreatSnapshot())
            .GetProperty("gangs").EnumerateArray();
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
        var approach = ThreatField.Approach(gang, replay.Pilot.JumpsTo)!.Value;
        Assert.Equal((4, closing), (approach.Jumps, approach.Closing));
        Assert.Equal(closing, replay.Alerts.All.Any(a => a is { RuleId: "threat.gang", SystemId: lastSystem }));
    }

    [Fact]
    public void Local_OnlyComparesCopiesFromTheSamePilotAndSystem()
    {
        var memory = new ScanMemory();
        var alice = new ScanMemory.Scope(1, 30002187);
        var bob = alice with { PilotId = 2 };
        var elsewhere = alice with { SystemId = 30000142 };
        Assert.Null(memory.Local(alice, ["Alpha", "Bravo"], T0));
        Assert.Null(memory.Local(bob, ["Bravo"], T0.AddSeconds(10)));
        Assert.Null(memory.Local(elsewhere, ["Alpha"], T0.AddSeconds(15)));
        var d = memory.Local(alice, ["Alpha", "Charlie", "Delta"], T0.AddMinutes(2))!;
        Assert.Equal(["Charlie", "Delta"], d.Arrived);
        Assert.Equal(["Bravo"], d.Left);
        Assert.Equal(["Bravo"], memory.RecentLocal(bob, T0.AddMinutes(2)));
    }

    [Fact]
    public void ScanResults_KeepTheNewestCopyForEachPilotAndSystem()
    {
        var memory = new ScanMemory();
        var scope = new ScanMemory.Scope(1, 30002187);
        ScanMemory.ScanResult older = new("Probe", T0, "A", "1 copied", false, []);
        var latest = older with { At = T0.AddMinutes(1), Summary = "3 copied" };
        memory.RecordResult(scope, latest);
        memory.RecordResult(scope, older);
        Assert.Equal(latest, Assert.Single(memory.Results(scope)));
        Assert.Empty(memory.Results(scope with { PilotId = 2 }));
        Assert.Empty(memory.Results(scope with { SystemId = 30000142 }));
        Assert.Empty(memory.Results(null));
    }
}
