using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

public sealed class GateCampTests
{
    private static readonly DateTime Start = new(2026, 11, 29, 19, 0, 0, DateTimeKind.Utc);
    private const long Gate = 50000001;

    private static ThreatField.Attacker Pilot(long id, long hull = 25, bool smartbomb = false) =>
        new(id, null, null, hull, "ship", smartbomb);

    private static ThreatField.Kill Loss(long victim, long hull, List<ThreatField.Attacker> attackers, bool high = false, int minute = 0) =>
        new(Start.AddMinutes(minute), 30000001, Gate, hull, "ship", hull == 29, attackers)
        { VictimId = victim, HighSec = high };

    private static ThreatField.Camp Score(params ThreatField.Kill[] kills)
    {
        var field = new ThreatField();
        foreach (var kill in kills) field.Add(kill);
        return Assert.Single(field.Camps(kills.Max(k => k.Time)));
    }

    [Theory]
    [InlineData(31)]
    [InlineData(29)]
    public void SingleSmartbombLossOfShuttleOrPodWarns(int hull)
    {
        var kill = Loss(1, hull, [Pilot(91, smartbomb: true)]);
        var camp = Score(kill);
        Assert.InRange(camp.Probability, 0.5, 0.69);
        Assert.Contains("smartbombs on shuttle or pod", camp.Reasons);
        Assert.True(Score(kill with { Attackers = [Pilot(91)] }).Probability < 0.5);
        Assert.Equal(3, RouteCamp.ConfidenceRank(Score(kill with { Attackers = [Pilot(91, 27, true)] })));
    }

    [Theory]
    [InlineData(28, true, 3, false, true)]
    [InlineData(513, true, 3, false, true)]
    [InlineData(902, true, 1, true, true)]
    [InlineData(1202, true, 2, false, false)]
    [InlineData(25, true, 3, true, false)]
    [InlineData(28, false, 3, true, false)]
    public void HaulerGanksNeedHighSecAndCoordinationOrLabel(int hull, bool high, int destroyers, bool label, bool advisory)
    {
        var camp = Score(Loss(1, hull, Enumerable.Range(1, destroyers).Select(id => Pilot(id + 90, 420)).ToList(), high)
            with { Ganked = label });
        Assert.Equal(advisory ? 2 : 1, RouteCamp.ConfidenceRank(camp));
        if (advisory) Assert.Contains(label ? "labelled ganked" : "coordinated gank hulls", camp.Reasons);
    }

    [Theory]
    [InlineData(541, 380, 0, false, true)]
    [InlineData(894, 29, 0, false, true)]
    [InlineData(541, 25, 605, false, true)]
    [InlineData(894, 830, 0, false, true)]
    [InlineData(894, 25, 587, false, false)]
    [InlineData(541, 830, 0, true, false)]
    public void InterdictionHullScoresAndOnlyItsTravellerAmbushGetsTheExtraShift(int tackle, int hull, long type, bool high, bool advisory)
    {
        var kill = Loss(1, hull, [Pilot(90, tackle), Pilot(91)], high) with { VictimType = type };
        var camp = Score(kill);
        Assert.Equal(advisory ? 2 : 1, RouteCamp.ConfidenceRank(camp));
        Assert.Contains("interdictor or HIC", camp.Reasons);
        Assert.True(camp.Probability > Score(kill with { Attackers = [Pilot(90), Pilot(91)] }).Probability);
        Assert.True(Score(kill with { Attackers = [Pilot(90, tackle)] }).Probability < 0.5);
    }

    [Fact]
    public void QuietPriorStillAllowsAnAdvisoryAndBusyPriorAloneCannotRerouteAnOrdinaryKill()
    {
        var quiet = new ThreatField((_, _) => -1);
        quiet.Add(Loss(1, 513, [Pilot(91, 1201), Pilot(92, 420), Pilot(93, 420)], high: true));
        var camp = Assert.Single(quiet.Camps(Start));
        Assert.Equal(2, RouteCamp.ConfidenceRank(camp));
        Assert.Contains("coordinated gank hulls", camp.Reasons);
        var busy = new ThreatField((_, _) => 1);
        busy.Add(Loss(1, 25, [Pilot(91, 27)]));
        Assert.True(Assert.Single(busy.Camps(Start)).Probability < 0.7);
    }

    [Fact]
    public void ShipAndPodAreOnePilotAndRepeatHuntersNeedAnIndependentVictim()
    {
        var ship = Loss(1, 28, [Pilot(91), Pilot(92)]) with { VictimCorp = 98000123 };
        var pod = ship with { Time = Start.AddSeconds(15), Pod = true, VictimGroupId = 29 };
        var camp = Score(pod, ship);
        Assert.Equal((2, 1, 1, 1), (camp.ObservedKills, camp.Kills, camp.Pods, camp.Interceptions));
        Assert.Equal(Score(ship).Probability, camp.Probability);
        var second = ship with { VictimId = 2, Time = Start.AddMinutes(3), VictimCorp = 98000456 };
        camp = Score(ship, pod, second);
        Assert.Equal(2, camp.Interceptions);
        Assert.Equal(3, RouteCamp.ConfidenceRank(camp));
        Assert.Contains("repeat traveller interceptions", camp.Reasons);
        Assert.DoesNotContain("same attackers", Score(ship, second with { VictimCorp = ship.VictimCorp }).Reasons);
        Assert.DoesNotContain("same attackers", Score(ship, second with { VictimId = null }).Reasons);
        var field = new ThreatField();
        field.Add(ship);
        field.Add(second with { GateId = Gate + 1 });
        Assert.All(field.Camps(second.Time), c => Assert.Equal(1, RouteCamp.ConfidenceRank(c)));
    }

    [Fact]
    public void ReciprocalFleetLossesAndCamperLossesReduceConfidence()
    {
        var first = Loss(1, 28, [Pilot(91), Pilot(92), Pilot(93)]);
        var second = first with { Time = Start.AddMinutes(2), VictimId = 2 };
        var counter = Loss(91, 26, [Pilot(51)], minute: 3);
        var breaking = Score(first, second, counter);
        Assert.Contains("camp breaking", breaking.Reasons);
        Assert.Equal(second.Time, breaking.LastKill);
        Assert.Equal(2, breaking.Interceptions);
        Assert.True(breaking.Probability < Score(first, second).Probability);
        Assert.DoesNotContain("fleet fight", breaking.Reasons);

        // Fleet members need not have landed a shot themselves. Both losing corps are on the opposing mails.
        var red = first with { VictimCorp = 98000001, Attackers = first.Attackers.Select(a => a with { CorporationId = 98000002 }).ToList() };
        var blue = counter with { VictimId = 99, VictimCorp = 98000002, Attackers = new[] { 11, 12, 13 }
            .Select(id => Pilot(id) with { CorporationId = 98000001 }).ToList() };
        var fight = Score(red, blue);
        Assert.Contains("two-sided fleet fight", fight.Reasons);
        Assert.Equal(1, RouteCamp.ConfidenceRank(fight));
    }

    [Fact]
    public void HourlyPriorNeedsTwoPreviousWeeksAtThisGateAndDoesNotCountPairedPods()
    {
        var field = new ThreatField((_, _) => -1);
        var kill = Loss(1, 28, [Pilot(91)]);
        void ObserveWeek(int weeks)
        {
            var time = Start.AddDays(-7 * weeks);
            field.Add(kill with { Time = time });
            field.Add(kill with { Time = time.AddSeconds(15), Pod = true, VictimGroupId = 29 });
        }
        ObserveWeek(2);
        ObserveWeek(1);
        Assert.Contains("system usually quiet", Assert.Single(field.Camps(Start.AddDays(-7).AddMinutes(1))).Reasons);
        field.Add(kill);
        field.Add(kill with { GateId = Gate + 1 });
        var camps = field.Camps(Start).ToDictionary(c => c.GateId);
        Assert.Contains("gate usually busy", camps[Gate].Reasons);
        Assert.Contains("system usually quiet", camps[Gate + 1].Reasons);
        Assert.True(camps[Gate].Probability > camps[Gate + 1].Probability);
        Assert.All(field.Checkpoint(Start).History.Hours, h => Assert.Equal(1, h.Pilots));
        field.Add(kill with { Time = Start.AddHours(1) });
        Assert.Contains("system usually quiet", Assert.Single(field.Camps(Start.AddHours(1))).Reasons);
    }

    [Fact]
    public void LocalLedgerIsBoundedAndExpires()
    {
        var history = new GateCampHistory();
        for (var i = 1; i <= GateCampHistory.HoursPerDay + 1; i++)
        {
            var at = Start.AddSeconds(i);
            history.Count(i, at);
            if (i <= GateCampHistory.GroupLimit + 1) history.Remember(i, at, [91, 92]);
        }
        var saved = history.Save(Start.AddHours(3));
        Assert.Equal(GateCampHistory.GroupLimit, saved.Groups.Count);
        Assert.Equal(GateCampHistory.HoursPerDay, saved.Hours.Count);
        Assert.DoesNotContain(saved.Groups, g => g.Gate == 1);
        Assert.DoesNotContain(saved.Hours, h => h.Gate == 1);
        Assert.Empty(history.Save(Start.AddDays(8)).Groups);
        Assert.Empty(history.Save(Start.AddDays(29)).Hours);
    }

    [Fact]
    public void MixedMailKeepsOnlyPlayerEvidenceAndLaterLabelEnrichesTheSameKill()
    {
        using var replay = new ReplayEngine(Start, new ComputerConfig());
        var sde = ReplayEngine.Sde();
        sde.Types[648] = new("Badger", 28, true, 1);
        replay.Pilot.SetSde(sde);
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        replay.Pilot.SetOnline(true);
        var mail = new LiveKill
        {
            KillmailId = 1, Zkb = new() { LocationId = Gate, Npc = false },
            Esi = new() { KillmailTime = Start, SolarSystemId = ReplayEngine.Nourvukaiken,
                Victim = new() { CharacterId = 5, ShipTypeId = 648 }, Attackers = [new() { CorporationId = 1000127, ShipTypeId = 22456 }] }
        };
        sde.GateDestinations[Gate] = ReplayEngine.Tama;
        replay.Killfeed.ProcessKill(mail);
        Assert.Empty(replay.Killfeed.Threats.Camps(Start));
        mail.KillmailId++;
        mail.Zkb.Npc = true;
        mail.Esi.Attackers.Add(new() { CharacterId = 91, ShipTypeId = 587 });
        replay.Killfeed.ProcessKill(mail);
        Assert.Single(Assert.Single(replay.Killfeed.Threats.Recent(Start)).Attackers);
        var meta = JsonSerializer.Deserialize<ZkillMeta>($$"""{"labels":["ganked"],"locationID":{{Gate}}}""");
        mail.Zkb = meta;
        replay.Time.Advance(TimeSpan.FromSeconds(20));
        replay.Killfeed.ProcessKill(mail);
        replay.Killfeed.ProcessKill(mail);
        var camp = Assert.Single(replay.Killfeed.Threats.Camps(Start.AddSeconds(20)));
        Assert.Equal((1, 1), (camp.Interceptions, camp.ObservedKills));
        Assert.Contains("labelled ganked", camp.Reasons);
        Assert.DoesNotContain("interdictor", camp.Reasons);
        Assert.Single(replay.Alerts.All, a => a.RuleId == "threat.possible_camp");
    }
}
