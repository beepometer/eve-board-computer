using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Logs;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Tests.Services;
using EveBoardComputer.Tools;
using Xunit.Abstractions;

namespace EveBoardComputer.Tests.Computer.Replay;

public sealed class AbyssLossTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ArbitratorReplayRecordsThreeObservedRoomsAndPublishesTheCollapseBeforeTheLossAlert()
    {
        const long pilot = 90000001, pocket = 32000168, hull = 628, kill = 140284014;
        static DateTime At(int hour, int minute, int second) => new(2026, 12, 1, hour, minute, second, DateTimeKind.Utc);
        var start = At(15, 58, 55).AddMilliseconds(670);
        var lostAt = At(16, 18, 53);
        using var replay = new ReplayEngine(start, new ComputerConfig { SystemReports = false }, abyssEnabled: true);
        var sde = ReplayEngine.Sde();
        sde.Systems[pocket] = new("AD168", -.99, 12000005, 22000021);
        sde.Types[hull] = new("Arbitrator", 26, true, null);
        sde.Types[48234] = new("Ephialtes Lancer", 1982, false, null);
        sde.Types[48248] = new("Lucid Watchman", 1982, false, null);
        sde.Types[56138] = new("Devoted Hunter", 1982, false, null);
        sde.Types[47465] = new("Unstable Abyssal Depths", 1971, false, null);
        sde.TypeLists[57] = new("Cruisers", [], [26]);
        replay.Pilot.SetSde(sde);
        var who = new StoredCharacter(pilot, "", "fixture", [], start);
        replay.Get<SsoOptions>().ClientId = "fixture";
        replay.Get<TokenStore>().Upsert(who);
        replay.Pilot.SetWho(who);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(pocket, 5);
        replay.GameLogFile("abyss-arbitrator-three-rooms.txt", $"20261201_152631_{pilot}.txt");
        await replay.RunAsync(lostAt.AddSeconds(2));

        var reader = new AbyssHistory(replay.Get<ComputerOptions>());
        var history = replay.Get<AbyssHistory>();
        history.SaveFit(pilot, start, new("fixture", hull, 3754864, "cruiser", null, [], [], new() { [32006] = 21 },
            new DateTimeOffset(2026, 12, 1, 15, 27, 3, TimeSpan.Zero)));
        using (var pending = JsonDocument.Parse(await ReadLastRun()))
        {
            var run = pending.RootElement.GetProperty("run");
            Assert.Equal("end_unobserved", run.GetProperty("Outcome").GetString());
            Assert.Equal(3, run.GetProperty("Rooms").GetArrayLength());
        }

        AbyssRunReview? atNotification = null;
        replay.Killfeed.KillSeen += _ => atNotification = reader.LastRun(pilot);
        replay.Pilot.SetWho(new StoredCharacter(pilot + 1, "", "other-fixture", [], start));
        replay.Killfeed.ProcessKill(new LiveKill
        {
            KillmailId = kill,
            Esi = new()
            {
                KillmailTime = lostAt, SolarSystemId = pocket, Victim = new() { CharacterId = pilot, ShipTypeId = hull, Items = [] },
                Attackers = [new() { ShipTypeId = 47465, FinalBlow = true }]
            }
        }, notify: false);
        Assert.Equal("timer_expired", atNotification?.LossCause);

        var saved = Assert.Single(reader.Runs(pilot));
        Assert.Equal(("lost", "timer_expired", "killmail_unstable_abyssal_depths", kill),
            (saved.Outcome, saved.LossCause, saved.LossCauseEvidence, saved.LossKillmailId));
        Assert.False(saved.EntryMarked);
        Assert.Null(saved.Tier);
        Assert.Null(saved.Weather);
        Assert.Null(saved.FilamentSource);
        Assert.Equal(new long[] { 3525, 7188, 8631 }, saved.Rooms.Select(r => r.DamageTaken));
        Assert.Equal(new[] { start, At(16, 6, 4), At(16, 15, 19) },
            saved.Rooms.Select(r => r.Start));
        Assert.Equal(new DateTime?[] { At(16, 3, 13), At(16, 14, 26), lostAt },
            saved.Rooms.Select(r => r.End));
        Assert.Equal(new[] { "pocket_position", "combat_gap", "combat_gap" }, saved.Rooms.Select(r => r.StartSource));
        Assert.Collection(saved.Rooms,
            r => Assert.Equal(new[] { "Ephialtes Lancer", "Karybdis Tyrannos" }, r.MinimumCounts.Keys.Order()),
            r => Assert.Equal(new[] { "Ephialtes Lancer", "Lucid Watchman" }, r.MinimumCounts.Keys.Order()),
            r => Assert.Equal("Devoted Hunter", Assert.Single(r.MinimumCounts).Key));

        using var result = JsonDocument.Parse(await ReadLastRun());
        var review = result.RootElement.GetProperty("run");
        Assert.Equal("timer_expired", review.GetProperty("LossCause").GetString());
        Assert.False(review.GetProperty("EntryMarked").GetBoolean());
        Assert.InRange(review.GetProperty("ObservedElapsedS").GetDouble(), 1197, 1198);
        Assert.False(review.TryGetProperty("ElapsedS", out _));
        Assert.Equal(8631, review.GetProperty("Rooms")[2].GetProperty("DamageTaken").GetInt32());

        Task<string> ReadLastRun() => AbyssTools.LastRun(reader, replay.Get<CharacterDataService>());
    }

    [SdeFact]
    public async Task CombatReplayCallsCapBeforeTheFirstChargeFailure()
    {
        const string fixture = "abyss-devoted-knight.txt";
        const long pilot = 90000001;
        var start = new DateTime(2026, 11, 30, 22, 32, 49, DateTimeKind.Utc);
        const string failureText = "requires 40.0 units of charge";
        var firstFailure = File.ReadLines(ReplayEngine.Fixture(fixture)).Select(EveLogService.ParseGameLine)
            .First(line => line?.Category == "notify" && line.Text.Contains(failureText, StringComparison.Ordinal))!.Time;
        using var replay = new ReplayEngine(start, new ComputerConfig { SystemReports = false, Voice = true });
        replay.Pilot.SetWho(new StoredCharacter(pilot, "Demo Pilot", "", [], start));
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var (engine, fit) = AbyssTests.ConfessorLossFit();
        var profile = GameLogFeature.BuildShipProfile(engine, fit);
        Assert.Equal(2, Assert.Single(profile.Capacitor!.Boosters).LoadedCount);
        Assert.Equal(200, Assert.Single(profile.Capacitor.Boosters).Loaded?.Gj);
        replay.GameLog.Fight.Ship = profile;
        replay.GameLogFile(fixture, $"20261130_165728_{pilot}.txt");

        await replay.RunAsync(start.AddSeconds(170));

        var call = Assert.Single(replay.Alerts.All, a => a.RuleId == "fight.capacitor");
        output.WriteLine($"{call.Text} at {call.Time:HH:mm:ss} UTC, first insufficient-charge notice at {firstFailure:HH:mm:ss} UTC, lead {(firstFailure - call.Time).TotalSeconds:0} s.");
        Assert.InRange((firstFailure - call.Time).TotalSeconds, 1, (firstFailure - start).TotalSeconds);
        Assert.NotEqual("Cap 0 s", call.Text);
        Assert.True(call.Spoken);
        Assert.Single(replay.Speech.All, s => s.Text.StartsWith("Cap ", StringComparison.Ordinal));
    }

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
