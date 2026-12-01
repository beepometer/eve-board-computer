using EveBoardComputer.Computer;
using EveBoardComputer.Models;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests
{
    // Synthetic recording. Seconds are relative to departure; receipt order can differ from loss order.
    private sealed record Mail(int Lost, int Received, long Pilot, long Hull, long[] Attackers,
        long AttackerHull = 587, long? Weapon = null);
    private sealed record Encounter(string Name, bool Brake, int? NextTravellerLoss, Mail[] Mails);

    [Fact]
    public async Task ReceiptTimeCampReplay()
    {
        long[] ambushers = [101, 102, 103];
        Encounter[] encounters =
        [
            new("smartbomb shuttles", false, 60, [new(0, 12, 1, 11129, [101], 627, 3993), new(60, 78, 2, 11129, [101], 627, 3993)]),
            new("destroyers on haulers", true, 65, [new(0, 18, 1, 648, ambushers, 16240), new(65, 76, 2, 648, ambushers, 16240)]),
            new("late first report", false, 15, [new(0, 45, 1, 648, ambushers, 16240), new(15, 25, 2, 648, ambushers, 16240)]),
            new("single combat pilot and pod", true, null, [new(0, 9, 1, 587, ambushers), new(12, 22, 1, 670, ambushers)]),
            new("opposing fleets", false, null, [new(0, 10, 201, 587, ambushers), new(18, 25, 101, 627, [201, 202, 203]), new(30, 40, 202, 627, [102, 103])]),
            new("isolated duel", false, null, [new(0, 10, 1, 587, [101])])
        ];
        int early = 0, falseReroutes = 0, falseBrakes = 0, campReroutes = 0, campBrakes = 0;
        foreach (var encounter in encounters)
        {
            var map = Map();
            foreach (var (type, group) in new (long, long)[] { (11129, 31), (648, 28), (587, 25), (670, 29), (627, 26), (16240, 420), (3993, 72) })
                map.Types[type] = new(type.ToString(), group, true, 1);
            using var flight = new Flight(map: map);
            await flight.Cover();
            if (!encounter.Brake) await flight.Dock();
            await flight.Set(Station, End);
            if (encounter.Brake) await flight.Log("Autopilot engaged");
            flight.Accept(6);
            var engine = flight.Engine;
            var start = engine.Time.GetUtcNow().UtcDateTime;
            bool warned = false;
            foreach (var row in encounter.Mails.OrderBy(m => m.Received))
            {
                engine.Time.SetUtcNow(start.AddSeconds(row.Received));
                flight.RefreshPosition();
                await engine.Killfeed.StepAsync(default);
                engine.Killfeed.ProcessKill(new LiveKill
                {
                    KillmailId = 131000000 + row.Lost,
                    Zkb = new() { LocationId = encounter.Brake ? ReverseCommittedGate : ArrivalGate },
                    Esi = new()
                    {
                        SolarSystemId = encounter.Brake ? Next : Camp,
                        KillmailTime = start.AddSeconds(row.Lost),
                        Victim = new() { CharacterId = row.Pilot, ShipTypeId = row.Hull },
                        Attackers = row.Attackers.Select(id => new ZkillAttacker
                            { CharacterId = id, ShipTypeId = row.AttackerHull, WeaponTypeId = row.Weapon }).ToList()
                    }
                });
                flight.Route.Step();
                await flight.Check();
                if (row.Received < encounter.NextTravellerLoss && engine.Alerts.All.Any(a =>
                    a.RuleId is "threat.camp" or "threat.possible_camp" or "route.camp_ahead")) warned = true;
            }
            if (warned) early++;
            var reroutes = engine.Get<WriteReceipts>().For(PilotId, "destination").Count(r => r.Outcome == "Rerouted");
            var brakes = engine.Alerts.All.Count(a => a.RuleId == RouteFeature.CampBrakeStopped);
            output.WriteLine($"{encounter.Name}: early warning {warned}, reroutes {reroutes}, brakes {brakes}");
            if (encounter.NextTravellerLoss is null)
            {
                falseReroutes += reroutes;
                falseBrakes += brakes;
            }
            else
            {
                campReroutes += reroutes;
                campBrakes += brakes;
            }
        }
        // Recorded on the parent revision with the same production consumers: (1, 1, 1).
        output.WriteLine($"Early warnings {early}/3, false reroutes {falseReroutes}, false brakes {falseBrakes} across 3 controls.");
        Assert.True(campReroutes > 0 && campBrakes > 0);
        Assert.Equal((2, 0, 0), (early, falseReroutes, falseBrakes));
    }
}
