using EveBoardComputer.Dogma;
using EveBoardComputer.Logs;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class AbyssReportEnrichmentTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CargoDeltaRequiresDatedSnapshotsOfTheSameFittedShipAndValuesNetChanges()
    {
        var map = new SdeLite();
        map.Groups[30] = new("Charge", 8);
        map.Groups[31] = new("Loot", 17);
        map.Groups[1979] = new("Filament", 8);
        map.Groups[916] = new("Repair Paste", 8);
        map.Groups[50] = new("Module", 7);
        map.Types[10] = new("Gun", 50, true, null);
        map.Types[20] = new("Charge", 30, true, null);
        map.Types[30] = new("Filament", 1979, true, null);
        map.Types[40] = new("Loot", 31, true, null);
        map.Types[50] = new("Booster", 303, true, null);
        map.Types[28668] = new("Nanite Repair Paste", 916, true, null);
        var end = Start.AddMinutes(10);
        var fit = new AbyssLoadout("fixture", 100, 0, "cruiser", null, [new(10, "HiSlot0", ModuleState.Active, 20, 5)], [],
            new() { [20] = 12, [30] = 3, [50] = 1, [28668] = 20 }, Start.AddSeconds(-10), ShipItemId: 900);
        var run = new AbyssLogRun(Start, 1, "exotic", null, true, true, null, "completed", end, end, [], fit);
        var post = new[] { Asset(900, 100, 1, "Hangar", 1), Asset(901, 10, 900, "HiSlot0", 1),
            Asset(902, 20, 901, "HiSlot0", 3), Asset(903, 20, 900, "Cargo", 7), Asset(904, 30, 900, "Cargo", 2),
            Asset(905, 40, 900, "Cargo", 8), Asset(906, 28668, 900, "Cargo", 17) };
        var now = end.AddSeconds(30);
        Assert.Equal("unavailable_entry_asset_cache_timing",
            AbyssCargoReport.Initial(run with { Fit = fit with { AssetSnapshotAt = Start.AddMinutes(-10) } }).Status);
        Assert.Equal("unavailable_post_run_asset_cache_timing", AbyssCargoReport.Compare(run, map, post, end, now).Status);
        Assert.Equal("unavailable_post_run_asset_cache_timing",
            AbyssCargoReport.Compare(run, map, post, end.AddMinutes(3), end.AddMinutes(4)).Status);
        Assert.Equal("unavailable_post_run_ship_inventory",
            AbyssCargoReport.Compare(run, map, post.Skip(1).ToArray(), end.AddSeconds(1), now).Status);

        var delta = AbyssCargoReport.Compare(run, map, post, end.AddSeconds(1), now);
        Assert.Equal("observed_net_delta", delta.Status);
        Assert.Equal(new (string, long)[] { ("charge", -7), ("filament", -1), ("cargo_gained", 8), ("booster", -1), ("repair_paste", -3) },
            delta.Changes!.Select(c => (c.Kind, c.QuantityDelta)));
        var valued = AbyssCargoReport.Value(delta, delta.Changes!,
            new() { [20] = 2, [30] = 300, [40] = 20, [50] = 400, [28668] = 100 });
        Assert.Equal((160, 1014, "complete"), (valued.LootIsk, valued.ConsumedIsk, valued.ValuationStatus));
        var partial = AbyssCargoReport.Value(delta, delta.Changes!, new() { [40] = 20 });
        Assert.Equal((160, (double?)null, "partial"), (partial.LootIsk, partial.ConsumedIsk, partial.ValuationStatus));
    }

    [SdeFact]
    public async Task ModelReplaysRecordedFitAndPackRosterAcrossCheckerRollsAndPolicies()
    {
        var folder = Directory.CreateTempSubdirectory("abyss-report-sde-");
        try
        {
            TestData.StageSde(TestData.SdeZip, folder.FullName);
            var sdeService = new SdeService(new() { Path = folder.FullName }, NullLogger<SdeService>.Instance);
            var dogmaService = new DogmaService(sdeService, NullLogger<DogmaService>.Instance);
            var sde = await sdeService.GetCurrentAsync(default);
            var (engine, parsed) = AbyssTests.ConfessorLossFit();
            var fit = new AbyssLoadout("fixture", parsed.ShipTypeId, sde.Build, "destroyer", "defense",
                [.. parsed.Modules], [.. parsed.Drones], parsed.Cargo,
                Skills: engine.Skills.ToDictionary(s => s.TypeId, s => (int)engine.Get(s, 280)), Implants: [], Boosters: []);
            var end = Start.AddSeconds(200);
            var run = new AbyssLogRun(Start, 1, "exotic", null, true, false, "defense", "completed", end, end,
                [new(1, Start, end, new() { ["Devoted Hunter"] = 1 })], fit);
            run = run with { Report = AbyssRunReport.Build(run) };

            var rooms = await AbyssReportModel.CompareAsync(run, sdeService, dogmaService, sde, default);
            var result = Assert.IsType<AbyssRoomModel>(Assert.Single(rooms).Model);
            Assert.Equal("simulated", result.Status);
            Assert.Equal("t1-sansha-1-1", Assert.Single(result.MatchingRoomIds!));
            Assert.Equal(new[] { 30, 50 }, result.Cases!.Select(c => c.WeatherRollPct).Distinct().Order());
            Assert.Contains(result.Cases!, c => c.Policy == "damage_first");
            Assert.All(result.Cases!, c => Assert.True(c.IncomingHpS > 0 && c.AppliedDps > 0));
            Assert.All(result.Cases!.Where(c => c.Outcome == "cleared"), c => Assert.True(c.ClearS > 0));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void EwarRecordsNamedIncomingEffectsWithoutInventingNeutAmounts()
    {
        var run = new AbyssLogRun(Start, null, null, null, true, null, null, "completed", Start.AddSeconds(10),
            Start.AddSeconds(10), [new(1, Start, Start.AddSeconds(10), new() { ["NPC"] = 1 })], ReportEvents:
            [
                Read("Warp scramble attempt from NPC - to you!", "notify")!,
                Read("Stasis webifier from NPC - to you!", "combat")!,
                Read("Energy neutralizer from NPC - to you!", "combat")!
            ]);
        var ewar = Assert.Single(AbyssRunReport.Build(run).Combat.Ewar);
        Assert.Equal(new[] { "scram", "web", "neut" }, ewar.Events.Select(e => e.Kind));
        Assert.Null(ewar.NeutralizedGj);
        Assert.Null(Read("+40 GJ energy drained from NPC - Small Energy Nosferatu II", "combat"));
        Assert.Null(Read("Warp scramble attempt from NPC - to Other Ship [Other]!", "combat"));

        static AbyssReportEvent? Read(string text, string kind) =>
            AbyssReportEvent.Read(new(Start, kind, null, text), name => name == "NPC", "Pilot");
    }

    private static CharAsset Asset(long id, long type, long parent, string flag, long count) => new()
    {
        ItemId = id, TypeId = type, LocationId = parent, LocationFlag = flag, Quantity = count
    };
}
