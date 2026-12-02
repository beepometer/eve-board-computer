using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Computer.Replay;

public sealed class AbyssReportTests
{
    private const long Pilot = 90000001, Pocket = 32000168;

    [Fact]
    public async Task ArbitratorReplayPersistsThreeRoomsAndTimerLossWithPerNpcEvidence()
    {
        var entry = At(15, 58, 55).AddMilliseconds(670);
        var loss = At(16, 18, 53);
        using var replay = new ReplayEngine(entry, new() { SystemReports = false }, abyssEnabled: true);
        var map = Configure(replay);
        var history = replay.Get<AbyssHistory>();
        replay.Pilot.MoveTo(Pocket, 5, entry);
        replay.GameLogFile("abyss-report-arbitrator.txt", $"20261201_152631_{Pilot}.txt");
        await replay.RunAsync(loss.AddSeconds(1));

        var mail = new Killmail
        {
            KillmailId = 1, KillmailTime = loss, SolarSystemId = Pocket,
            Victim = new() { CharacterId = Pilot, ShipTypeId = 628 },
            Attackers = [new() { ShipTypeId = 47465, FinalBlow = true }]
        };
        history.ObserveKill(mail, map, Pilot);
        history.ObserveKill(mail, map, Pilot);

        var saved = Assert.Single(new AbyssHistory(replay.Get<ComputerOptions>()).Runs(Pilot));
        var report = Assert.IsType<AbyssRunReport>(saved.Report);
        Assert.Equal(("timer_expired", "https://zkillboard.com/kill/1/"), (report.Loss!.Cause, report.Loss.KillmailUrl));
        Assert.Equal("unavailable_ship_lost", report.Cargo.Status);
        Assert.Null(report.Clock.UsedS);
        Assert.Equal(1197.33, report.Clock.UsedLowerBoundS);
        Assert.Empty(report.Samples);

        Assert.Collection(report.Rooms,
            first =>
            {
                AssertRoom(first, entry, At(16, 3, 13), 252, "Ephialtes Lancer", "Karybdis Tyrannos");
                var boss = Assert.Single(first.Combat.Incoming, d => d.Actor == "Karybdis Tyrannos");
                Assert.Equal((2577, 10, 37, 563, 10.23), (boss.Damage, boss.Hits, boss.Misses, boss.MaxDamage10S, boss.Dps));
                Assert.Equal(5, boss.Quality["Hits"]);
                var boundary = Assert.Single(first.Combat.Incoming, d => d.Actor == "Unstable Abyssal Depths");
                Assert.Equal(890, boundary.Damage);
                Assert.Null(boundary.Dps);
                var drones = Assert.Single(first.Combat.Outgoing, d => d.Actor == boss.Actor);
                Assert.Equal(("Hammerhead I", 14495, 133, 6), (drones.Weapon, drones.Damage, drones.Hits, drones.Misses));
                Assert.Equal(10.46, first.Combat.IncomingHpS);
            },
            second =>
            {
                AssertRoom(second, At(16, 6, 4), At(16, 14, 26), 338, "Ephialtes Lancer", "Lucid Watchman");
                Assert.Equal(33, second.LootWindow!.ObservedSpanS);
                var watchman = Assert.Single(second.Combat.Incoming, d => d.Actor == "Lucid Watchman");
                Assert.Equal((6908, 80, 12, 364), (watchman.Damage, watchman.Hits, watchman.Misses, watchman.MaxDamage10S));
                Assert.Equal(new[] { "Hammerhead I", "Hobgoblin I" },
                    second.Combat.Outgoing.Where(d => d.Actor == watchman.Actor).Select(d => d.Weapon).Order());
            },
            third =>
            {
                AssertRoom(third, At(16, 15, 19), loss, 214, "Devoted Hunter");
                var hunter = Assert.Single(third.Combat.Incoming);
                Assert.Equal((8631, 80, 21, 1140), (hunter.Damage, hunter.Hits, hunter.Misses, hunter.MaxDamage10S));
                Assert.Null(third.ObservedClearS);
                Assert.Empty(third.KillEstimates);
            });
        var modeled = await AbyssReportModel.CompareAsync(saved with { Tier = 1, Weather = "exotic" }, replay.Get<SdeService>(),
            null, map, default);
        Assert.Equal("unavailable_recorded_fit", modeled[0].Model?.Status);
        Assert.Equal("t1-sleepers-3-4", Assert.Single(modeled[0].Model!.MatchingRoomIds!));
        Assert.Equal("unavailable_recorded_fit", modeled[1].Model?.Status);
    }

    [Fact]
    public async Task ConfessorReplayPersistsAssetGapAndProjectsRoomsAndEwar()
    {
        // The supplied log starts with volleys and ends at a loot notice. Replay a position exit
        // after the last line so the clock retains an observed lower bound.
        var entry = At(17, 8, 56);
        var exit = At(17, 21, 53);
        using var replay = new ReplayEngine(entry, new() { SystemReports = false }, abyssEnabled: true);
        var map = Configure(replay);
        replay.Pilot.MoveTo(Pocket, 5, entry);
        replay.GameLogFile("abyss-report-confessor.txt", $"20261201_170000_{Pilot}.txt");
        await replay.RunAsync(exit);

        replay.Pilot.MoveTo(ReplayEngine.Tama, 5, exit);
        await replay.GameLog.StepAsync(true, default);

        var reader = new AbyssHistory(replay.Get<ComputerOptions>());
        var saved = Assert.Single(reader.Runs(Pilot));
        var report = Assert.IsType<AbyssRunReport>(saved.Report);
        Assert.Equal("position_exit", report.Clock.EndSource);
        Assert.Null(report.Clock.UsedS);
        Assert.Equal(776, report.Clock.UsedLowerBoundS);
        Assert.Equal(158, report.Clock.ObservedLootWindowS);
        Assert.Equal("unavailable_entry_fit", report.Cargo.Status);
        Assert.Collection(report.Rooms,
            first =>
            {
                AssertRoom(first, entry, At(17, 11, 53), 87, "Sparkneedle Tessella", "Strikeneedle Tessella", "Striking Damavik");
                var strike = Assert.Single(first.Combat.Incoming, d => d.Actor == "Strikeneedle Tessella");
                Assert.Equal((0, 0, 62), (strike.Damage, strike.Hits, strike.Misses));
                Assert.Equal(90, first.IdleOrLootS);
            },
            second =>
            {
                AssertRoom(second, At(17, 12, 55), At(17, 16, 12), 197, "Ephialtes Illuminator", "Karybdis Tyrannos");
                var boss = Assert.Single(second.Combat.Incoming, d => d.Actor == "Karybdis Tyrannos");
                Assert.Equal((439, 2, 38, 271), (boss.Damage, boss.Hits, boss.Misses, boss.MaxDamage10S));
                var weapon = Assert.Single(second.Combat.Outgoing, d => d.Actor == boss.Actor);
                Assert.Equal(("Small Focused Pulse Laser II", 14502, 33, 20, 73.61),
                    (weapon.Weapon, weapon.Damage, weapon.Hits, weapon.Misses, weapon.Dps));
                Assert.Equal(4.52, second.Combat.IncomingHpS);
                Assert.Contains(second.KillEstimates, k => k.Npc == boss.Actor && k.LastHitAt == At(17, 16, 12));
            },
            third =>
            {
                AssertRoom(third, At(17, 17, 39), exit, 67, "Lucifer Cynabal", "Lucifer Fury");
                Assert.Equal(123, third.LootWindow!.ObservedSpanS);
                Assert.Equal(187, third.IdleOrLootS);
                Assert.Equal(23.72, third.Combat.IncomingHpS);
                Assert.Equal(126.55, third.Combat.AppliedDps);
                var cynabal = Assert.Single(third.Combat.Ewar);
                Assert.Equal(("Lucifer Cynabal", 308, 7), (cynabal.Npc, cynabal.NeutralizedGj, cynabal.Events.Length));
                Assert.Equal(0, cynabal.Events[0].NeutralizedGj);
            });
        var modeled = await AbyssReportModel.CompareAsync(saved with { Tier = 1, Weather = "exotic" }, replay.Get<SdeService>(),
            null, map, default);
        Assert.Equal("unavailable_recorded_fit", modeled[1].Model?.Status);
        Assert.Equal("t1-sleepers-foothold-illuminator-local", Assert.Single(modeled[1].Model!.MatchingRoomIds!));

        var history = replay.Get<AbyssHistory>();
        var next = exit.AddMinutes(2);
        Assert.Equal(next, history.TrackPosition(Pilot, map, Pocket, next));
        var me = replay.Get<CharacterDataService>();
        using var result = JsonDocument.Parse(await AbyssTools.LastRun(reader, me, runIndex: 1));
        Assert.Equal(1, result.RootElement.GetProperty("run_index").GetInt32());
        Assert.Equal(0, result.RootElement.GetProperty("report").GetProperty("samples").GetArrayLength());
        var room = result.RootElement.GetProperty("rooms")[2];
        Assert.Equal(67, room.GetProperty("Combat").GetProperty("CombatS").GetDouble());
        Assert.True(room.GetProperty("detail_fields").TryGetProperty("/rooms/2/Combat/Ewar", out _));

        using var ewar = JsonDocument.Parse(await AbyssTools.LastRun(reader, me, start: entry, detail: "/rooms/2/Combat/Ewar"));
        Assert.True(ewar.RootElement.GetProperty("data")[0].GetProperty("detail_fields")
            .TryGetProperty("/rooms/2/Combat/Ewar/0/Events", out _));
        using var firstPage = JsonDocument.Parse(await AbyssTools.LastRun(reader, me, start: entry,
            detail: "/rooms/2/Combat/Ewar/0/Events", limit: 2));
        var cursor = firstPage.RootElement.GetProperty("next_cursor").GetString();
        using var secondPage = JsonDocument.Parse(await AbyssTools.LastRun(reader, me, start: entry,
            detail: "/rooms/2/Combat/Ewar/0/Events", limit: 2, cursor: cursor));
        Assert.Equal(2, secondPage.RootElement.GetProperty("data").GetArrayLength());
        Assert.Equal(53, secondPage.RootElement.GetProperty("data")[0].GetProperty("NeutralizedGj").GetDouble());
    }

    [Fact]
    public void ActiveRunRestoresTheRoomAndDeadlineThenReconcilesALateExit()
    {
        var entry = At(12, 0, 0);
        using var replay = new ReplayEngine(entry, new(), abyssEnabled: true);
        var map = Configure(replay);
        var history = replay.Get<AbyssHistory>();
        var transfer = entry.AddSeconds(25);
        history.Observe(Pilot, "fixture", [Log(entry, "You entered Abyssal Deadspace"),
            Log(transfer, "10 from Ephialtes Lancer - Hits", "combat"),
            Log(transfer, "You jumped through the Transfer Conduit"),
            Log(transfer, "20 from Ephialtes Lancer - Hits", "combat")], map, Pocket, transfer);

        var reader = new AbyssHistory(replay.Get<ComputerOptions>());
        Assert.Equal((entry, 2, transfer), reader.ActiveRun(Pilot, transfer.AddSeconds(10)));
        var sample = new AbyssReportSample(transfer.AddSeconds(1), ShieldPct: 81);
        reader.AppendReportSamples(Pilot, entry, [sample]);
        var deadline = entry.AddSeconds(1200);
        Assert.Null(reader.ActiveRun(Pilot, deadline));
        reader.MarkIdle(Pilot, deadline);
        Assert.Null(Assert.Single(reader.Runs(Pilot)).Report!.Clock.UsedS);
        reader.Observe(Pilot, "fixture", [Log(deadline.AddSeconds(-1), "You successfully exited the Abyssal Deadspace")],
            map, ReplayEngine.Tama, deadline.AddSeconds(2));

        var saved = Assert.Single(reader.Runs(Pilot));
        Assert.Equal("completed", saved.Outcome);
        Assert.Equal(1199, saved.Report!.Clock.UsedS);
        Assert.Equal(new long[] { 10, 20 }, saved.Report.Rooms.Select(room => room.Combat.LoggedDamageTaken));
        Assert.Equal(sample, Assert.Single(saved.Report.Samples));
        Assert.Null(reader.ActiveRun(Pilot, deadline));
    }

    private static void AssertRoom(AbyssReportRoom room, DateTime start, DateTime end, double combat, params string[] npcs)
    {
        Assert.Equal((start, end, combat), (room.Start, room.End, room.Combat.CombatS));
        Assert.Equal(npcs, room.MinimumCounts.Keys.Order());
        Assert.All(room.MinimumCounts.Values, n => Assert.Equal(1, n));
        Assert.Equal(combat, (room.Combat.LastShotAt - room.Combat.FirstShotAt)?.TotalSeconds);
    }

    private static SdeLite Configure(ReplayEngine replay)
    {
        var map = ReplayEngine.Sde();
        map.Systems[Pocket] = new("AD168", -.99, 12000005, 22000021);
        map.Types[628] = new("Arbitrator", 26, true, null);
        map.TypeLists[57] = new("Cruisers", [], [26]);
        foreach (var (id, name) in new (long, string)[]
        {
            (47953, "Drifter Foothold Battleship"), (48234, "Ephialtes Lancer"), (48248, "Lucid Watchman"), (56138, "Devoted Hunter"),
            (47849, "Strikeneedle Tessella"), (47847, "Sparkneedle Tessella"), (48092, "Striking Damavik"),
            (48237, "Ephialtes Illuminator"), (56348, "Lucifer Fury"), (56295, "Lucifer Cynabal")
        })
            map.Types[id] = new(name, 1982, false, null);
        map.Index();
        replay.Pilot.SetSde(map);
        var who = new StoredCharacter(Pilot, "", "fixture", [], replay.Time.GetUtcNow());
        replay.Get<SsoOptions>().ClientId = "fixture";
        replay.Get<TokenStore>().Upsert(who);
        replay.Pilot.SetWho(who);
        replay.Pilot.SetOnline(true);
        return map;
    }

    private static DateTime At(int h, int m, int s) => new(2026, 12, 1, h, m, s, DateTimeKind.Utc);
    private static string Log(DateTime at, string text, string category = "notify")
        => $"[ {at:yyyy.MM.dd HH:mm:ss} ] ({category}) {text}";
}
