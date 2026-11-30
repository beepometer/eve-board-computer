using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;

namespace EveBoardComputer.Tests.Computer.Replay;

public sealed class AbyssLossTests
{
    [Fact]
    public void KillmailJoinsAbyssCombatToTheDebriefFiledUnderAStaleSystem()
    {
        var start = new DateTime(2026, 11, 30, 22, 32, 49, DateTimeKind.Utc);
        var lostAt = start.AddSeconds(154);
        const long pilot = 90000001, pocket = 32000025, knight = 56148, hull = 34317, kill = 140272151;
        using var replay = new ReplayEngine(lostAt.AddSeconds(20), new ComputerConfig { SystemReports = false });
        var sde = ReplayEngine.Sde();
        sde.Systems[pocket] = new("AD025", -.99, 12000001, 22000004);
        sde.Types[hull] = new("Confessor", 1305, true, null);
        sde.Types[knight] = new("Devoted Knight", 1982, false, null);
        replay.Pilot.SetSde(sde);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.SetWho(new StoredCharacter(pilot, "Demo Pilot", "", [], DateTimeOffset.UtcNow));

        var file = Path.Combine(replay.GameLogs, $"20261130_165728_{pilot}.txt");
        File.Copy(ReplayEngine.Fixture("abyss-devoted-knight.txt"), file);
        File.SetLastWriteTimeUtc(file, lostAt.AddSeconds(15));
        var old = DebriefBuilder.Build("stale-fight", start, start.AddSeconds(14), "Old hull", "Tama",
            234, 0, [], [], false, "exit unconfirmed", null) with
        { Pilot = "Demo Pilot", Encounter = new(pilot, ReplayEngine.Tama, start) };
        replay.Trust.Debriefs.Put(old);
        replay.Trust.Autopsies.Put(new(kill.ToString(), lostAt, "Confessor", "AD025", "Devoted Knight", [], null, null, [],
            "No fight was recorded") { PilotId = pilot, SystemId = pocket });

        replay.Killfeed.ProcessKill(new LiveKill
        {
            KillmailId = kill,
            Esi = new()
            {
                KillmailTime = lostAt, SolarSystemId = pocket, Victim = new() { CharacterId = pilot, ShipTypeId = hull },
                Attackers = [new() { ShipTypeId = knight }]
            }
        }, notify: false);

        var autopsy = Assert.Single(replay.Trust.Autopsies.All());
        Assert.Equal(old.Id, autopsy.DebriefId);
        Assert.Equal(start, autopsy.RecordedAt);
        Assert.Contains(autopsy.Timeline, e => e.At == start && e.Text == "Combat logged");
        Assert.Contains(autopsy.Timeline, e => e.Text.Contains("35.1 units"));
        var review = Assert.IsType<FightReview>(replay.Trust.Review("loss-" + kill));
        Assert.Equal(("Confessor", "AD025", 7665L, 5041L), (review.Ship, review.System, review.DamageTaken, review.DamageDealt));
        Assert.Equal(lostAt.AddSeconds(15), review.Evidence!.End);
        Assert.Contains(review.Evidence.Markers, m => m.At == lostAt && m.Kind == FightMarker.Loss);
    }
}
