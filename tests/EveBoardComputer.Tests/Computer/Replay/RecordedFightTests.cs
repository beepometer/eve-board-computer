using EveBoardComputer.Auth;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer.Replay;

public sealed class RecordedFightTests
{
    private const long PilotId = 90000001;
    private const string Fixture = "gamelog-real-combat.txt";
    private const string FileName = "20261129_164904_90000001.txt";
    private const long Amarr = 30002187, Simbeloud = 30003429;

    private static DateTime At(int h, int m, int s) => new(2026, 11, 29, h, m, s, DateTimeKind.Utc);

    private static ReplayEngine Create(bool signedIn)
    {
        var start = At(16, 49, 4);
        var replay = new ReplayEngine(start, new ComputerConfig { SystemReports = false, Watchers = false, Killfeed = false })
            { ReadLag = TimeSpan.Zero };
        var sde = ReplayEngine.Sde();
        sde.Systems[Amarr] = new("Amarr", 1, 1, 1);
        sde.Systems[30003426] = new("Hedion", 1, 1, 1);
        sde.Systems[30003428] = new("Mabnen", 1, 1, 1);
        sde.Systems[Simbeloud] = new("Simbeloud", 1, 1, 1);
        sde.Index();
        replay.Pilot.SetSde(sde);
        replay.Pilot.MoveTo(Amarr, 0);
        if (signedIn) replay.Pilot.SetWho(new StoredCharacter(PilotId, "Demo Pilot", "", [], start));
        replay.Pilot.SetOnline(true);
        replay.GameLog.Fight.Ship = new("Replay Ship", 720, 1740, 1172, 23.8, 0, 6.83);
        return replay;
    }

    [Fact]
    public async Task BystanderTackleIsQuietAndNpcEncountersAgreeWithTheLog()
    {
        using var replay = Create(signedIn: true);
        replay.GameLogFile(Fixture, FileName);
        replay.At(At(18, 18, 51), () =>
        {
            Assert.Equal(DateTime.MinValue, replay.GameLog.Session!.LastCombat);
            Assert.Null(replay.GameLog.Fight.Started);
        });

        // No combat line arrives at any of these deadlines.
        foreach (var due in new[] { At(19, 36, 13), At(19, 40, 4), At(20, 34, 29) })
            replay.At(due, () => replay.GameLog.StepAsync(clientRunning: true, default));
        // Let the quiet timeout run before the later jump.
        replay.At(At(19, 40, 58), () => { });
        await replay.RunAsync(At(20, 36, 0));

        Assert.Collection(replay.Alerts.All.Where(a => a.Kind == "combat"),
            a => CheckCall(a, At(19, 36, 13), Simbeloud, "Centii Servant"),
            a => CheckCall(a, At(19, 40, 4), Simbeloud, "Centii Servant"),
            a => CheckCall(a, At(20, 34, 29), Amarr, "Rogue Drone"));
        Assert.Collection(replay.Trust.Debriefs.All(),
            d => CheckDebrief(d, At(19, 36, 10), At(19, 37, 45), "Simbeloud", 5, 220),
            d => CheckDebrief(d, At(19, 39, 47), At(19, 40, 13), "Simbeloud", 0, 275),
            d => CheckDebrief(d, At(20, 34, 20), At(20, 34, 33), "Amarr", 0, 38));
        Assert.Equal(3, replay.Alerts.All.Count(a => a.RuleId == "debrief.fight"));
    }

    [Theory]
    [InlineData("Warp scramble attempt", "scram", "Cyclone", "18:09:17", false)]
    [InlineData("Warp disruption attempt", "point", "Exequror Navy Issue", "17:31:58", true)]
    public async Task RecordedTackleFormatMatchesTheGameLogListener(string effect, string kind, string hull, string stamp, bool signedIn)
    {
        using var replay = Create(signedIn);
        var lines = File.ReadAllLines(ReplayEngine.Fixture(Fixture));
        var path = Path.Combine(replay.GameLogs, FileName);
        File.WriteAllLines(path, lines.Take(5));
        _ = replay.Trust;
        await replay.GameLog.StepAsync(true, default);

        // Redirect the captured effect to the listener to exercise the same format for incoming tackle.
        var line = lines.First(l => l.Contains(stamp) && l.Contains(effect));
        File.AppendAllLines(path, [line.Replace("[Hostile Pilot 2]", "[Demo Pilot]")]);
        var at = kind == "scram" ? At(18, 9, 17) : At(17, 31, 58);
        replay.Time.SetUtcNow(at);
        await replay.GameLog.StepAsync(true, default);
        await replay.Trust.StepAsync(default);

        Assert.Equal(at, replay.GameLog.Session!.LastCombat);
        Assert.Equal(new FightState.Tackle(kind, "Hostile Pilot", at), Assert.Single(replay.GameLog.Fight.TacklesOn(at)));
        var attacker = Assert.Single(replay.GameLog.Fight.Attackers(at));
        Assert.Equal(("Hostile Pilot", hull, true), (attacker.Name, attacker.Ship, attacker.Player));
        if (signedIn) Assert.Equal(kind, replay.GameLog.Fight.ReadPlayerPressure(replay.Pilot.Now, at)?.Kind);
        Assert.Collection(replay.Alerts.All.Where(a => a.Kind == "combat"),
            a => Assert.Equal("fight.player", a.RuleId),
            a =>
            {
                Assert.Equal(("fight.tackle", at), (a.RuleId, a.Time));
                var label = kind == "scram" ? "Scram attempt" : "Warp disruption attempt";
                Assert.Equal($"{label} from Hostile Pilot ({hull}).", a.Text);
                if (signedIn) Assert.Equal("Warp disruption attempt", a.Delivery?.Title);
            });

        if (signedIn)
        {
            File.AppendAllLines(path, [lines.First(l => l.Contains("17:32:34") && l.Contains(effect))]);
            replay.Time.SetUtcNow(At(17, 32, 34));
            await replay.GameLog.StepAsync(true, default);
            Assert.Equal(at, replay.GameLog.Session!.LastCombat);
            Assert.Equal(at, replay.GameLog.Fight.LastEvent);
            Assert.Empty(replay.GameLog.Fight.TacklesOn(At(17, 32, 34)));
        }

        replay.Time.SetUtcNow(at.AddSeconds(45));
        await replay.GameLog.StepAsync(true, default);
        await replay.Trust.StepAsync(default);
        var debrief = Assert.Single(replay.Trust.Debriefs.All());
        Assert.Equal(new[] { "fight.player", "fight.tackle" }, debrief.Calls.Select(c => c.Rule));
    }

    private static void CheckCall(Alert alert, DateTime at, long system, string npc)
    {
        Assert.Equal(("fight.wave", at, system), (alert.RuleId, alert.Time, alert.SystemId!.Value));
        Assert.StartsWith($"Contact: {npc}.", alert.Text);
    }

    private static void CheckDebrief(Debrief debrief, DateTime start, DateTime end, string system, long taken, long dealt)
    {
        Assert.Equal((start, end, system, taken, dealt), (debrief.Start, debrief.End, debrief.System, debrief.DamageIn!.Value, debrief.DamageOut!.Value));
        Assert.Equal("combat ended", debrief.Ending);
        Assert.Equal("fight.wave", Assert.Single(debrief.Calls).Rule);
        Assert.DoesNotContain(debrief.Evidence!.Markers, m => m.Kind == FightMarker.Tackle);
    }
}
