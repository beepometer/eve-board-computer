using System.Diagnostics.Metrics;
using System.IO.Compression;
using System.Net;
using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Logs;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class AbyssTests
{
    internal const string Confessor = """
        [Confessor, Abyss Firestorm]
        Small Armor Repairer II
        Damage Control II
        Heat Sink II
        Heat Sink II
        Multispectrum Coating II

        1MN Y-S8 Compact Afterburner
        Small Compact Pb-Acid Cap Battery
        Small Capacitor Booster II, Navy Cap Booster 200

        Small Focused Pulse Laser II, Scorch S
        Small Focused Pulse Laser II, Scorch S
        Small Focused Pulse Laser II, Scorch S
        Small Focused Pulse Laser II, Scorch S

        Small Capacitor Control Circuit I
        Small Auxiliary Nano Pump I
        Small Energy Locus Coordinator I

        Scorch S x4
        Imperial Navy Multifrequency S x4
        Navy Cap Booster 200 x10
        """;

    private static readonly Lazy<(SdeLite Sde, DogmaData Dogma)> Data = new(() =>
    {
        var sde = SdeService.BuildFromZip(TestData.SdeZip, default);
        sde.Index();
        return (sde, ClientEffects.Patch(DogmaData.Build(TestData.SdeZip, sde, default)));
    });

    internal static (FitEngine Engine, FitParser.ParsedFit Fit) ConfessorLossFit()
    {
        var (sde, dogma) = Data.Value;
        var ship = new CharShip { ShipItemId = 100, ShipTypeId = 34317, ShipName = "Confessor" };
        var fit = FitParser.FromAssets(ship, ConfessorLossAssets(ship), sde);
        if (fit.Unknown.Count != 0) throw new InvalidOperationException("Unresolved loss fit.");
        var engine = new FitEngine(dogma, sde, fit.ShipTypeId);
        foreach (var m in fit.Modules)
            engine.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
        foreach (var skill in sde.Skills.Keys.Where(s => sde.Types.GetValueOrDefault(s)?.Published == true))
            engine.AddSkill(skill, 5);
        engine.Wire();
        return (engine, fit);
    }

    private static List<CharAsset> ConfessorLossAssets(CharShip ship)
    {
        var items = JsonSerializer.Deserialize<List<KillmailItem>>(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Services", "Fixtures", "confessor-loss-items.json")))!;
        return items.Select((item, i) => new CharAsset
        {
            ItemId = 101 + i, LocationId = ship.ShipItemId, TypeId = item.ItemTypeId,
            LocationFlag = item.Flag switch
            {
                >= 11 and <= 18 => $"LoSlot{item.Flag - 11}",
                >= 19 and <= 26 => $"MedSlot{item.Flag - 19}",
                >= 27 and <= 34 => $"HiSlot{item.Flag - 27}",
                >= 92 and <= 99 => $"RigSlot{item.Flag - 92}",
                5 => "Cargo",
                _ => throw new InvalidOperationException($"Unhandled fixture flag {item.Flag}")
            },
            Quantity = (item.QuantityDropped ?? 0) + (item.QuantityDestroyed ?? 0)
        }).ToList();
    }

    [SdeFact]
    public void ConfessorKillmailAssetRowsRetainEveryLoadedStack()
    {
        var (sde, dogma) = Data.Value;
        var ship = new CharShip { ShipItemId = 100, ShipTypeId = 34317, ShipName = "Confessor" };
        var rows = ConfessorLossAssets(ship);
        // Charges and modules are separate rows. Row ordering must not change the result.
        rows.Reverse();
        var fit = FitParser.FromAssets(ship, rows, sde);
        Assert.Empty(fit.Unknown);
        var booster = Assert.Single(fit.Modules, m => m.Flag == "MedSlot1");
        Assert.Equal((3568L, 31998L, 2L), (booster.TypeId, booster.ChargeTypeId, booster.LoadedQuantity));
        var tracking = Assert.Single(fit.Modules, m => m.Flag == "MedSlot2");
        Assert.Equal((6173L, 28999L, 1L), (tracking.TypeId, tracking.ChargeTypeId, tracking.LoadedQuantity));
        Assert.Equal(4, fit.Modules.Count(m => m is { TypeId: 3041, ChargeTypeId: 12563, LoadedQuantity: 1 }));
        Assert.Equal(492, fit.Cargo[28668]);
        Assert.DoesNotContain(31998, fit.Cargo.Keys);
        Assert.Empty(FitCharges.Missing(sde, dogma, fit));

        // Preserve the stack when split between direct and module-owned rows.
        var charge = Assert.Single(rows, a => a.TypeId == 31998);
        charge.Quantity = 1;
        rows.Add(new() { ItemId = 200, LocationId = rows.Single(a => a.TypeId == 3568).ItemId,
            LocationFlag = "MedSlot1", TypeId = 31998, Quantity = 1 });
        var split = FitParser.FromAssets(ship, rows, sde);
        Assert.Empty(split.Unknown);
        Assert.Equal(2, split.Modules.Single(m => m.Flag == "MedSlot1").LoadedQuantity);

        rows.AddRange([
            new() { ItemId = 201, LocationId = 100, LocationFlag = "LoSlot5", TypeId = 33076, Quantity = 1 },
            new() { ItemId = 202, LocationId = 100, LocationFlag = "LoSlot5", TypeId = 28668, Quantity = 8 },
            new() { ItemId = 203, LocationId = 100, LocationFlag = "MedSlot3", TypeId = 32774, Quantity = 1 },
            new() { ItemId = 204, LocationId = 100, LocationFlag = "MedSlot3", TypeId = 31998, Quantity = 2 }
        ]);
        var ancillary = FitParser.FromAssets(ship, rows, sde);
        Assert.Equal((28668L, 8L), ancillary.Modules.Where(m => m.Flag == "LoSlot5")
            .Select(m => (m.ChargeTypeId, m.LoadedQuantity)).Single());
        Assert.Equal((31998L, 2L), ancillary.Modules.Where(m => m.Flag == "MedSlot3")
            .Select(m => (m.ChargeTypeId, m.LoadedQuantity)).Single());
    }

    [SdeTheory]
    [InlineData("assets_cached_before_undock", false)]
    [InlineData("ship_cached_before_undock", false)]
    [InlineData("missing_page_timestamp", false)]
    [InlineData("later_undock", false)]
    [InlineData("loaded", false)]
    [InlineData("fresh_empty", true)]
    public async Task UndockWarnsOnlyFromTheCurrentDepartureAndACompletePostUndockGeneration(string scenario, bool warns)
    {
        var (sde, dogma) = Data.Value;
        using var tmp = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(tmp.Folder, "tokens.bin") };
        var now = DateTime.UtcNow;
        var departure = now.AddSeconds(-20);
        var pilot = new StoredCharacter(90000001, "Demo Pilot", "refresh", [.. SsoOptions.DefaultScopes, "esi-assets.read_assets.v1"], now);
        var tokens = new TokenStore(options);
        tokens.Upsert(pilot);
        using var http = new HttpClient();
        var sso = new EveSsoService(options, tokens, http, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(pilot.CharacterId, "test", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, sso, new UniverseService(esi, tmp.Tables, tmp.Service),
            new SearchService(esi), new MarketService(esi));
        var before = departure.AddSeconds(-10);
        var after = departure.AddSeconds(10);
        var generation = scenario == "assets_cached_before_undock" ? before : after;
        handler.QueueResponse(HttpStatusCode.OK, new { ship_type_id = 34317, ship_item_id = 100, ship_name = "Confessor" },
            expiresIn: TimeSpan.FromMinutes(10), lastModified: scenario == "ship_cached_before_undock" ? before : after);
        handler.QueueResponse(HttpStatusCode.OK, new CharAsset[]
        {
            new() { ItemId = 100, TypeId = 34317, LocationId = 60000001, LocationFlag = "Hangar", Quantity = 1 },
            new() { ItemId = 101, TypeId = 3568, LocationId = 100, LocationFlag = "MedSlot1", Quantity = 1 }
        }, expiresIn: TimeSpan.FromMinutes(10), pages: 2, lastModified: generation);
        handler.QueueResponse(HttpStatusCode.OK, new CharAsset[]
        {
            scenario == "loaded"
                ? new() { ItemId = 102, TypeId = 31998, LocationId = 100, LocationFlag = "MedSlot1", Quantity = 2 }
                : new() { ItemId = 102, TypeId = 28668, LocationId = 100, LocationFlag = "Cargo", Quantity = 1 }
        }, expiresIn: TimeSpan.FromMinutes(10), pages: 2,
            lastModified: scenario == "missing_page_timestamp" ? null : generation);

        if (scenario == "missing_page_timestamp")
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => FitParser.CurrentShipAsync(me, pilot, sde, default));
            return;
        }
        var fit = await FitParser.CurrentShipAsync(me, pilot, sde, default);
        var model = new FitEngine(dogma, sde, fit.ShipTypeId);
        foreach (var m in fit.Modules)
            model.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
        var session = new PilotSession();
        session.Feed(scenario == "later_undock" ? departure.AddSeconds(5) : departure, "notify",
            "Undocking from Station to Amarr solar system.");
        var warnings = GameLogFeature.UndockMissingCharges(model, fit, session.Latest, departure, now);
        if (warns)
            Assert.Equal(new FitCharges.MissingCharge("Small Capacitor Booster II", "MedSlot1"), Assert.Single(warnings));
        else
            Assert.Empty(warnings);
    }

    [SdeFact]
    public void LocalDevotedKnightObservationUsesTheSdeAndKeepsTheTablePending()
    {
        var (sde, dogma) = Data.Value;
        var pack = AbyssRoomPack.Current;
        var room = Assert.Single(pack.LocalObservations, r => r.Id == "t1-sansha-devoted-knight-local");
        Assert.Contains(pack.Pending, p => p.Tier == room.Tier && p.Family == room.Family && p.Table == 1);
        var member = Assert.Single(room.Members);
        Assert.Contains(pack.Rooms, r => r.Tier == room.Tier && r.Family == room.Family && r.Members.Contains(member));
        Assert.Equal((56148L, 1, 827), (member.TypeId, member.Count, room.LocalEvidence!.LargestHit));

        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 1, 30, sde, dogma, zip);
        var knight = AbyssNpc.Read(member.TypeId, sde, dogma, weather);
        var turret = Assert.Single(knight.Weapons);
        Assert.Equal(3.5, turret.Cycle);
        Assert.Equal(new[] { 312.0, 208.0, 0.0, 0.0 }, turret.Volley);
        Assert.Contains(knight.Effects, e => e is { Kind: "neut", Amount: 160, Range: 10000, Falloff: 3000, Cycle: 10 });
        Assert.Contains(knight.Effects, e => e is { Kind: "web", Amount: -50, Range: 10000, Cycle: 5 });
        Assert.Contains(knight.Effects, e => e is { Kind: "shield_rep", Amount: 78, Cycle: 3.5 });
    }

    [SdeFact]
    public void FightFactionUsesAbyssEntityTypesIncludingTypesWithoutFactionIds()
    {
        var sde = Data.Value.Sde;
        foreach (var (name, faction) in new[]
        {
            ("Devoted Knight", "Sansha"), ("Striking Leshak", "Triglavian Collective"),
            ("Drifter Nullwarp Cruiser", "Drifters"), ("Lucid Deepwatcher", "Sleepers"),
            ("Sparkgrip Tessera", "Rogue Drones"), ("Lucifer Dramiel", "Angel Cartel"),
            ("Skybreaker Disparu Troop", "EDENCOM"), ("Attacker Pacifier Disparu Troop", "CONCORD")
        })
            Assert.Equal(faction, FightCoach.FactionOf(name, sde));
        Assert.Null(FightCoach.FactionOf("Devoted Human Pilot", sde));
    }

    [SdeFact]
    public async Task EmptyInjectorAndGunsHaveWarningsAndDoNotCycleInTheAbyssModel()
    {
        const string eft = """
            [Confessor, Demo]
            Small Armor Repairer II

            Small Capacitor Booster II

            Small Focused Pulse Laser II
            Small Focused Pulse Laser II, Scorch S
            """;
        var (sde, dogma) = Data.Value;
        var service = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var analyzer = new FitAnalysisService(new DogmaService(service, NullLogger<DogmaService>.Instance), service, null!);
        var prepare = await analyzer.PrepareAsync(new(eft, "all5"), requireLogin: false, default);
        var context = await prepare(eft);
        var engine = context.BuildChosen(context.Fit);
        var missing = FitCharges.Missing(engine, context.Fit, context.Fit.Cargo);
        Assert.Equal(new[] { "HiSlot0", "MedSlot0" }, missing.Select(m => m.Slot).Order());
        var delivery = GameLogFeature.UndockChargeDelivery(1, "Demo Pilot", DateTime.UnixEpoch, [missing[0].Module]);
        Assert.Equal("No charges · Small Capacitor Booster II", delivery.Title);

        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 1, 30, sde, dogma, zip);
        var fit = AbyssFit.Project(context, engine, context.Fit, weather, null);
        Assert.Null(fit.Module("MedSlot0"));
        Assert.Null(fit.Module("HiSlot0"));
        Assert.NotNull(fit.Module("HiSlot1")?.Weapon);

        var cargo = new Dictionary<long, int> { [sde.TypeByName["Navy Cap Booster 200"]] = 3 };
        var supplied = AbyssFit.Project(context, engine, context.Fit, weather, cargo);
        Assert.True(supplied.Module("MedSlot0")?.Inject > 0);
        Assert.Equal(0, supplied.Module("MedSlot0")?.Loaded);
    }

    [SdeFact]
    public void AutoTargeterKeepsPassiveLockSlotsWithoutCycling()
    {
        var (sde, dogma) = Data.Value;
        const string eft = """
            [Retribution, Utility fixture]
            Auto Targeting System I
            """;
        var parsed = FitParser.Parse(eft, sde, dogma);
        Assert.Empty(parsed.Unknown);
        var (engine, _) = AllFive(parsed, sde, dogma);
        var utility = Assert.Single(engine.Modules);
        Assert.Equal(ModuleState.Active, utility.State);
        Assert.True(engine.Get(utility, 6) > 0);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 2, 50, sde, dogma, zip);
        var fit = AbyssFit.Read(engine, parsed, weather, null);
        Assert.Empty(fit.Modules);
        Assert.Equal(engine.Get(engine.Ship, 192), fit.LockSlots);
        var (bare, _) = AllFive(parsed with { Modules = [] }, sde, dogma);
        Assert.True(fit.LockSlots > bare.Get(bare.Ship, 192));

        var policy = new AbyssSimulation.Policy(1000, 0, 0, 20, false, Maneuver: false);
        var result = AbyssSimulation.Run(fit with { CapRecharge = 0 }, [new(new("empty", 2, "fixture", 1, []), [])], policy);
        Assert.Equal("cleared", result.Outcome);
        Assert.Equal(fit.Cap, Assert.Single(result.Rooms).EndCap);
    }

    [SdeFact]
    public void AbyssLockSlotsRespectPilotTargetingSkills()
    {
        var (sde, dogma) = Data.Value;
        var parsed = FitParser.Parse("[Retribution, fixture]", sde, dogma);
        var engine = new FitEngine(dogma, sde, parsed.ShipTypeId);
        engine.Wire();
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 1, 30, sde, dogma, zip);

        Assert.Equal(5, engine.Get(engine.Ship, 192));
        Assert.Equal(2, AbyssFit.Read(engine, parsed, weather, null).LockSlots);

        engine.AddSkill(3429, 5);
        engine.Wire();
        Assert.Equal(5, AbyssFit.Read(engine, parsed, weather, null).LockSlots);
    }

    [SdeFact]
    public void AncillaryShieldBoosterUsesCapacitorAfterChargesRunOut()
    {
        var (sde, dogma) = Data.Value;
        var parsed = FitParser.Parse("[Rifter, fixture]\nSmall Ancillary Shield Booster, Navy Cap Booster 50", sde, dogma);
        var (engine, _) = AllFive(parsed, sde, dogma);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 1, 30, sde, dogma, zip);
        var fit = AbyssFit.Read(engine, parsed, weather, null);
        var booster = Assert.Single(fit.Modules);
        var charge = booster.Charge!.Value;
        var (bareEngine, _) = AllFive(parsed with { Modules = [parsed.Modules[0] with { ChargeTypeId = null }] }, sde, dogma);
        var unchargedNeed = bareEngine.Get(Assert.Single(bareEngine.Modules), 6);
        Assert.True(unchargedNeed > 0);
        Assert.Equal(unchargedNeed, booster.UnchargedCap);
        Assert.Equal(0, booster.Cap);

        var dry = RunRepairUnderFire(fit with { Cap = 0, Cargo = new Dictionary<long, long> { [charge] = 1 } }, layer: 0);
        Assert.Equal(booster.LoadedRepair * (booster.Loaded!.Value + 1), dry.DeliveredRepair, 5);
        Assert.NotNull(dry.FirstMissedRep);

        var funded = RunRepairUnderFire(fit with { Cap = unchargedNeed, Cargo = new Dictionary<long, long> { [charge] = 1 } }, layer: 0);
        Assert.Equal(dry.DeliveredRepair + booster.Repair, funded.DeliveredRepair, 5);
        Assert.Equal(0, funded.EndCap, 5);
    }

    [SdeTheory]
    [InlineData(2, 1)]
    [InlineData(4, 1)]
    [InlineData(6, 2)]
    public void PartialAncillaryArmorMagazineCombinesLoadedAndCargoPaste(int cargo, int chargedCycles)
    {
        var (sde, dogma) = Data.Value;
        var parsed = FitParser.Parse("[Arbitrator, fixture]\nMedium Ancillary Armor Repairer, Nanite Repair Paste", sde, dogma);
        parsed = parsed with { Modules = [parsed.Modules[0] with { LoadedQuantity = 2 }] };
        var (engine, _) = AllFive(parsed, sde, dogma);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 1, 30, sde, dogma, zip);
        var fit = AbyssFit.Read(engine, parsed, weather, null);
        var repairer = Assert.Single(fit.Modules);
        Assert.Equal(4, repairer.ChargesPerCycle);
        Assert.Equal(2, repairer.Loaded);

        var room = RunRepairUnderFire(fit with
        {
            Cap = repairer.Cap * chargedCycles,
            Cargo = new Dictionary<long, long> { [repairer.Charge!.Value] = cargo }
        }, layer: 1);
        Assert.Equal(repairer.LoadedRepair * chargedCycles, room.DeliveredRepair, 5);
    }

    private static AbyssSimulation.RoomResult RunRepairUnderFire(AbyssFit fit, int layer)
    {
        double[][] res = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];
        double[] hp = layer == 0 ? [100_000, 100, 100] : [0, 100_000, 100];
        var gun = new WeaponApplication(false, 10_000, 0, 1, 1, 0, 0, 0, 0);
        var npc = new AbyssNpc(1, "Fixture target", [0, 0, 30], res, 0, 50, 0, 0, 1000, 10_000, 10_000,
            [new([100, 0, 0, 0], 1, gun)], [], []);
        var member = new AbyssMember(1, 1);
        var room = new AbyssEncounter(new("fixture", 1, "fixture", 1, [member]), [(npc, member)]);
        var policy = new AbyssSimulation.Policy(1000, 1000, 0, 2, false, Maneuver: false);
        return Assert.Single(AbyssSimulation.Run(fit with
        {
            Hp = hp, Resonance = res, PassiveResonance = res, ShieldRecharge = 0, CapRecharge = 0
        }, [room], policy).Rooms);
    }

    [SdeFact]
    public void HudCapacitorCalibrationSurvivesSupplyChangesButRequiresSameCapacity()
    {
        var (sde, dogma) = Data.Value;
        var parsed = FitParser.Parse("[Rifter, fixture]\nSmall Ancillary Shield Booster, Navy Cap Booster 50", sde, dogma);
        var (engine, context) = AllFive(parsed, sde, dogma);
        var charge = parsed.Modules[0].ChargeTypeId!.Value;
        var seed = AbyssLoadout.Capture(context, engine, "frigate", new Dictionary<long, int> { [charge] = 10 });
        var changedSupply = context with { Fit = parsed with { Modules = [parsed.Modules[0] with { LoadedQuantity = 2 }] } };
        var restocked = AbyssLoadout.Capture(changedSupply, engine, "frigate", new Dictionary<long, int> { [charge] = 5 });
        var batteryFit = FitParser.Parse("[Rifter, fixture]\nSmall Cap Battery II", sde, dogma);
        var (batteryEngine, batteryContext) = AllFive(batteryFit, sde, dogma);
        var battery = AbyssLoadout.Capture(batteryContext, batteryEngine, "frigate");

        var profile = new AbyssHudProfile(1, Guid.NewGuid(), 380, 250, .5, .5, 85, 6, seed.CapacitorKey, false);
        var region = profile.Region(380, 250)!.Value;
        Assert.NotEqual(seed.Key, restocked.Key);
        Assert.Equal(6, profile.ForRegion(region, restocked.CapacitorKey).Classic!.CapacitorSpokes);
        Assert.Null(profile.ForRegion(region, battery.CapacitorKey).Classic!.CapacitorSpokes);
    }

    [SdeFact]
    public void PinnedSleeperRoomMatchesProbeAndSharedCatalog()
    {
        var (sde, dogma) = Data.Value;
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 2, 50, sde, dogma, zip);
        var room = Assert.Single(AbyssRoomPack.Current.Rooms, r => r.Tier == 2 &&
            r.Members.Select(m => m.TypeId).SequenceEqual([48234L, 48238L]));
        var encounter = new AbyssEncounter(room, room.Members.Select(m => (AbyssNpc.Read(m.TypeId, sde, dogma, weather), m)).ToArray());
        Assert.Equal(new[] { 70.0, 70.0, 16.6, 16.6 }, encounter.Paper.Select(d => Math.Round(d, 4)));
        Assert.Equal(173.2, encounter.Paper.Sum(), 4);
        Assert.Equal(40, encounter.Neut, 4);
        var neut = Assert.Single(encounter.Members[1].Npc.Effects);
        Assert.Equal((100.0, 10.0, 8000.0), (neut.Amount, neut.Cycle, neut.Range));
        Assert.Equal(100.24, encounter.Paper.Zip(new[] { .5, weather.Apply(270, .4), .6, .8 }, (d, r) => d * r).Sum(), 4);
        Assert.Equal(1.5, weather.Apply(270, 1), 6);
        Assert.Equal(150, weather.Apply(265, 100));
        var catalog = NpcCatalog.Build(TestData.SdeZip);
        Assert.Equal(173.2, catalog.Find("Ephialtes Lancer")!.Dps * 2 + catalog.Find("Ephialtes Dissipator")!.Dps * 4, 4);
        var disintegrator = catalog.Find("Striking Damavik")!;
        Assert.Equal(24, disintegrator.Dps, 4);
        Assert.Equal(1, disintegrator.TurretMultiplierAtCycle(0));
        Assert.Equal(1.4, disintegrator.TurretMultiplierAtCycle(10), 4);
        Assert.Equal(2.5, disintegrator.TurretMultiplierAtCycle(100));
        Assert.Equal(new[] { 30, 50 }, AbyssWeather.Rolls(3));
        Assert.Equal(new[] { 50, 70 }, AbyssWeather.Rolls(4));
        Assert.Equal(new[] { "destroyer" }, AbyssData.AllowedTraces(zip, 34317, 1305));
        Assert.Empty(AbyssData.AllowedTraces(zip, 29984, 963));
        Assert.Empty(AbyssData.AllowedTraces(zip, 3756, sde.Types[3756].GroupId));
        Assert.Equal(new[] { ("frigate", 3, 3, true), ("destroyer", 2, 2, true), ("cruiser", 1, 1, false) },
            AbyssTrace.All.Select(t => (t.Name, t.Filaments, t.MaxShips, t.RequiresFleet)));
        Assert.Contains(AbyssRoomPack.Current.Pending, g => g.Tier == 2 && g.Family == "sansha" && g.Reason == "empty_family");
    }

    [SdeTheory]
    [InlineData("t5-edencom-1-1", 56177, "dark", 0, 2100, 5200)]
    [InlineData("t5-edencom-1-1", 56177, "firestorm", 0, 5850, 5200)]
    [InlineData("t5-edencom-1-1", 56200, "dark", 0, 0, 3461)]
    [InlineData("t5-edencom-1-1", 56200, "firestorm", 0, 2550, 3461)]
    [InlineData("t2-edencom-1-2", 56200, "firestorm", 920, 0, 2960)]
    [InlineData("t1-sleepers-3-1", 47959, "firestorm", 2400, 3750, 2250)]
    [InlineData("t1-angels-2-1", 56295, "gamma", 4368, 1460, 1460)]
    public void NpcSpawnsAtDogmaHpUnlessRoomOverridesIt(string roomId, long typeId, string name,
        double shield, double armor, double hull)
    {
        var (sde, dogma) = Data.Value;
        var room = Assert.Single(AbyssRoomPack.Current.Rooms, r => r.Id == roomId);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve(name, room.Tier, 50, sde, dogma, zip);
        var member = Assert.Single(room.Members, m => m.TypeId == typeId).InWeather(name) with { Count = 1 };
        double[][] res = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];
        var npc = AbyssNpc.Read(typeId, sde, dogma, weather) with { Resonance = res, Recharge = 0, Weapons = [], Effects = [] };
        var fit = new AbyssFit([100, 100, 100], res, res, 0, 100, 0, 1, 1, 100, 100, 50, 50, false, 10_000, 10_000,
            [new("HiSlot0", 5, 0, AreaVolley: [100_000, 0, 0, 0], AreaRange: 10_000)], new Dictionary<long, long>(), []);
        var policy = new AbyssSimulation.Policy(1000, 1000, 0, 2, false, Maneuver: false);
        var result = AbyssSimulation.Run(fit, [new(room, [(npc, member)])], policy);
        Assert.Equal("cleared", result.Outcome);
        Assert.Equal(shield + armor + hull, Assert.Single(result.Rooms).AppliedDamage, 5);
        if (member.Start is null) Assert.Equal(new[] { shield, armor, hull }, npc.StartingHp);
    }

    [Fact]
    public void RecoveredRostersCarryProvenanceAndKeepRemainingGapsNamed()
    {
        var pack = AbyssRoomPack.Current;
        Assert.Equal(64, pack.ContentHash.Length);
        var archived = Assert.Single(pack.Rooms, room => room.Tier == 2 && room.Family == "drones" && room.Table == 2);
        Assert.Equal(165921, archived.SourceRevision);
        Assert.Equal(4, archived.SourceTable);
        Assert.Contains(archived.Members, m => m.TypeId == 47851 && m.Count == 3);

        var nullcharge = Assert.Single(pack.Rooms, room => room.Tier == 3 && room.Family == "sleepers" && room.Table == 4);
        var scylla = Assert.Single(nullcharge.Members, m => m.TypeId == 47960);
        Assert.Equal(new[] { .24, .14, .30 }, scylla.InWeather("gamma").Start);
        Assert.Equal(new[] { .24, .50, .30 }, scylla.InWeather("firestorm").Start);
        Assert.DoesNotContain(pack.Pending, p => p.Tier == 3 && p.Family == "sleepers" && p.Table == 4);

        var drekavacs = pack.Rooms.Where(room => room.Tier == 1 && room.Family == "triglavians" && room.Table == 4)
            .Select(room => Assert.Single(room.Members)).ToArray();
        Assert.Equal(new long[] { 56160, 56161 }, drekavacs.Select(m => m.TypeId).Order());
        Assert.All(drekavacs, member => Assert.Equal(new[] { .37, .69, .11 }, member.Start));

        var t4Escorts = pack.Rooms.Where(room => room.Tier == 4 && room.Family == "sleepers" && room.Table == 1)
            .Select(room => Assert.Single(room.Members, m => m.TypeId == 48238).Count).Order();
        Assert.Equal(new[] { 1, 2, 3 }, t4Escorts);

        var sleepy = pack.Rooms.Where(room => room.Tier == 5 && room.Family == "sleepers" && room.Table == 3).ToArray();
        Assert.Equal(2, sleepy.Length);
        Assert.All(sleepy, room => Assert.Contains(room.Members, m => m.TypeId == 48252 && m.Count == 3));
        Assert.All(pack.Pending, gap => Assert.False(string.IsNullOrWhiteSpace(gap.Name)));
        Assert.Contains(pack.Pending, p => p.Tier == 6 && p.Family == "sleepers" && p.Note != null);
        Assert.Equal("unverified", pack.ClassScope);
        Assert.Equal("unverified", pack.WeatherScope);
    }

    [SdeFact]
    public void ConfessorFitPreservesCargoAndUsesRawPerWeaponFacts()
    {
        var (sde, dogma) = Data.Value;
        var parsed = FitParser.Parse(Confessor, sde, dogma);
        Assert.Empty(parsed.Unknown);
        Assert.Equal(4, parsed.Cargo[sde.TypeByName["Scorch S"]]);
        var (engine, context) = AllFive(parsed, sde, dogma, 34319);
        AbyssFit.Validate(context, engine, parsed);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 2, 50, sde, dogma, zip);
        var state = AbyssFit.Read(engine, parsed, weather, null);
        var report = FitStats.Compute(engine);
        var guns = state.Modules.Where(m => m.Weapon is not null).ToArray();
        Assert.Equal(4, guns.Length);
        Assert.All(guns, gun => Assert.True(gun.Crystal && gun.Loaded == 1 && gun.CrystalWear > 0));
        Assert.Equal(report.Damage.WeaponDps, guns.Sum(g => g.Weapon!.Volley.Sum() / g.Cycle), .051);
        Assert.Equal(engine.Get(engine.Ship, 265) * 1.5, state.Hp[1], 5);
        Assert.Equal(engine.Get(engine.Ship, 270) * 1.5, state.Resonance[1][1], 5);
        Assert.True(state.NeutResonance < 1);
        Assert.Single(state.Modules, m => m.Repair > 0);
        Assert.True(Assert.Single(state.Modules, m => m.Inject > 0).Clip >= 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentShipRequiresAssetEvidenceForAnEmptyFit(bool hullPresent)
    {
        using var data = new FakeSde();
        using var http = new HttpClient();
        var (esi, handler) = TestEsiClientFactory.Create();
        using var client = esi;
        var options = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(data.Folder, "tokens") };
        var tokens = new TokenStore(options);
        var now = DateTimeOffset.UtcNow;
        var pilot = new StoredCharacter(1, "Pilot", "refresh", [.. SsoOptions.DefaultScopes, "esi-assets.read_assets.v1"], now);
        tokens.Upsert(pilot);
        var sso = new EveSsoService(options, tokens, http, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(pilot.CharacterId, "test", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, sso, new UniverseService(esi), new SearchService(esi), new MarketService(esi));

        handler.QueueResponse(HttpStatusCode.OK, new { ship_type_id = 34317, ship_item_id = 100, ship_name = "Confessor" },
            expiresIn: TimeSpan.FromMinutes(10), lastModified: now);
        handler.QueueResponse(HttpStatusCode.OK, new CharAsset[]
        {
            new() { ItemId = hullPresent ? 100 : 99, TypeId = 34317, LocationId = 60003760, LocationFlag = "Hangar", Quantity = 1 }
        }, expiresIn: TimeSpan.FromMinutes(10), pages: 1, lastModified: now.AddMinutes(-5));
        var sde = await data.Service.GetAsync();

        if (!hullPresent)
        {
            var error = await Assert.ThrowsAsync<ToolUserException>(() => FitParser.CurrentShipAsync(me, pilot, sde, default));
            Assert.Contains("missing from the asset snapshot", error.Message);
            return;
        }

        var fit = await FitParser.CurrentShipAsync(me, pilot, sde, default);
        Assert.True(fit.ShipInAssetSnapshot);
        Assert.Empty(fit.Modules);
        Assert.Empty(fit.Drones);
    }

    private static (FitEngine Engine, FitAnalysisService.PreparedFit Context) AllFive(
        FitParser.ParsedFit parsed, SdeLite sde, DogmaData dogma, long? mode = null)
    {
        var engine = new FitEngine(dogma, sde, parsed.ShipTypeId);
        foreach (var m in parsed.Modules) engine.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
        foreach (var d in parsed.Drones) engine.AddDrone(d.TypeId, d.Quantity);
        foreach (var s in sde.Skills.Keys.Where(k => sde.Types[k].Published)) engine.AddSkill(s, 5);
        if (mode is { } id) engine.SetMode(id);
        engine.Wire();
        var context = new FitAnalysisService.PreparedFit(sde, dogma, parsed, "all5", "", new Dictionary<string, long>(),
            null, (_, _, _) => engine, [], []);
        return (engine, context);
    }

    [SdeTheory]
    [InlineData("Rifter", "200mm AutoCannon II, Republic Fleet EMP S", "frigate", "dark", 0, "turret")]
    [InlineData("Thrasher", "250mm Light Artillery Cannon II, Republic Fleet EMP S", "destroyer", "exotic", 3, "turret")]
    [InlineData("Catalyst", "Light Ion Blaster II, Void S", "destroyer", "electrical", 1, "turret")]
    [InlineData("Kestrel", "Light Missile Launcher II, Caldari Navy Scourge Light Missile", "frigate", "dark", 0, "missile")]
    [InlineData("Coercer", "Dual Light Pulse Laser II, Multifrequency S", "destroyer", "firestorm", 2, "crystal")]
    [InlineData("Kikimora", "Light Entropic Disintegrator II, Occult S", "destroyer", "gamma", 3, "spool")]
    [InlineData("Skybreaker", "Small Vorton Projector II, StrikeSnipe Ultra S", "frigate", "dark", 1, "vorton")]
    [InlineData("Gila", "Hammerhead II x2", "cruiser", "gamma", 3, "drone")]
    public void WideCoverageProjectsHullWeaponsAndWeather(string hull, string fitting, string size, string weather, int tier,
        string kind)
    {
        var (sde, dogma) = Data.Value;
        var parsed = FitParser.Parse($"[{hull}, Abyss fixture]\n{fitting}", sde, dogma);
        Assert.Empty(parsed.Unknown);
        var (engine, context) = AllFive(parsed, sde, dogma);
        AbyssFit.Validate(context, engine, parsed);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        Assert.Equal(size, Assert.Single(AbyssData.AllowedTraces(zip, parsed.ShipTypeId, engine.Ship.GroupId)));

        var model = AbyssWeather.Resolve(weather, tier, 50, sde, dogma, zip);
        var state = AbyssFit.Read(engine, parsed, model, null);
        double H(int attr) => engine.Get(engine.Ship, attr);
        switch (weather)
        {
            case "dark": Assert.Equal(H(37) * 1.5, state.Speed, 5); break;
            case "electrical": Assert.Equal(H(55) / 2000, state.CapRecharge, 5); break;
            case "exotic": Assert.Equal(H(564) * 1.5, state.Scan, 5); break;
            case "firestorm": Assert.Equal(H(265) * 1.5, state.Hp[1], 5); break;
            case "gamma": Assert.Equal(H(263) * 1.5, state.Hp[0], 5); break;
        }
        if (kind == "drone")
        {
            var drones = Assert.Single(state.Drones);
            Assert.Equal(2, drones.Count);
            Assert.True(drones.TravelSpeed > drones.OrbitSpeed && state.DroneControl > 20_000);
            Assert.Contains("drone_aggro_and_losses", state.Gaps);
        }
        else
        {
            var module = Assert.Single(state.Modules, m => m.Weapon is not null);
            var weapon = module.Weapon!;
            Assert.True(weapon.Volley.Sum() > 0 && weapon.Cycle > 0 && module.Clip > 0);
            Assert.Equal(kind is "vorton" or "missile", weapon.Application.Missile);
            if (kind == "vorton") Assert.True(weapon.ChainRangeM > 0 && weapon.ChainTargets > 0 && weapon.FlightSpeed == 0);
            if (kind == "missile") Assert.True(weapon.FlightSpeed > 0 && weapon.Application.FlightRangeM > 0);
            if (kind == "spool") Assert.True(weapon.Spool.Multiplier(3) > 1);
            if (kind == "crystal") Assert.True(module.Crystal && module.Clip == 1);
            if (weather == "dark")
            {
                var original = Assert.Single(FitStats.Compute(engine).Damage.Weapons).Application!;
                Assert.Equal(original.OptimalM * .5, weapon.Application.OptimalM, 5);
                Assert.Equal(original.FlightRangeM, weapon.Application.FlightRangeM, 5);
            }
        }
        var room = AbyssRoomPack.Current.Rooms.First(r => r.Tier == tier);
        var encounter = new AbyssEncounter(room, room.Members.Select(m => (AbyssNpc.Read(m.TypeId, sde, dogma, model), m)).ToArray());
        var cases = AbyssAssessment.Assess(model, state, [encounter], stress: false, default);
        Assert.Equal(AbyssSimulation.Policies.Length + 1, cases.Length);
        Assert.Contains(cases, c => c.Policy.DamageFirst);
        Assert.All(cases, c =>
        {
            Assert.Equal(AbyssPlan.Fresh, c.Plan);
            Assert.Single(c.Sequence);
            Assert.Single(c.Run.Rooms);
        });
    }

    [SdeFact]
    public async Task ConfessorKitesTesseraAndCarriesTacticalModeCooldownAcrossGates()
    {
        var (sde, dogma) = Data.Value;
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var service = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var analyzer = new FitAnalysisService(new DogmaService(service, NullLogger<DogmaService>.Instance), service, null!);
        var prepare = await analyzer.PrepareAsync(new(Confessor, "all5", TacticalMode: "defense"), requireLogin: false, default);
        var context = await prepare(Confessor);
        var weather = AbyssWeather.Resolve("firestorm", 1, 50, sde, dogma, zip);
        var fit = AbyssFit.Project(context, context.BuildChosen(context.Fit), context.Fit, weather, null);
        Assert.Equal(new[] { "defense", "propulsion", "sharpshooter" }, fit.Modes.Keys.Order());
        Assert.True(fit.Modes["propulsion"].PropSpeed > fit.PropSpeed);
        Assert.Contains(fit.Ammo.Values.SelectMany(m => m), m => m.Charge == sde.TypeByName["Imperial Navy Multifrequency S"]);
        Assert.NotEmpty(fit.Hot);
        var source = AbyssRoomPack.Current.Rooms.First(r => r.Tier == 1 && r.Members.Length == 1 && r.Members[0].TypeId == 48263);
        var encounter = new AbyssEncounter(source, source.Members.Select(m => (AbyssNpc.Read(m.TypeId, sde, dogma, weather), m)).ToArray());
        var run = AbyssSimulation.Run(fit, [encounter, encounter, encounter], AbyssSimulation.Policies[0]);
        Assert.Equal("cleared", run.Outcome);
        Assert.All(run.Rooms, r => Assert.True(r.RangeLowM >= 5000));
        var switches = run.Rooms.SelectMany(r => r.Modes).ToArray();
        Assert.Contains(switches, m => m.Mode == "sharpshooter");
        Assert.Contains(switches, m => m.Mode == "propulsion");
        Assert.All(switches.Zip(switches.Skip(1)), x => Assert.True(x.Second.Seconds - x.First.Seconds >= 10));
    }

    [SdeFact]
    public void FilamentGridAndHigherTierExamplesResolveFromInstalledDogma()
    {
        var (sde, dogma) = Data.Value;
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        foreach (var tier in Enumerable.Range(0, 7))
            foreach (var name in AbyssWeather.Names)
                foreach (var roll in AbyssWeather.Rolls(tier))
                    Assert.Equal(roll, AbyssWeather.Resolve(name, tier, roll, sde, dogma, zip).Roll);
        foreach (var tier in new[] { 4, 5, 6 })
        {
            Assert.Contains(AbyssRoomPack.Current.Rooms, r => r.Tier == tier);
            Assert.Contains(AbyssRoomPack.Current.Pending, r => r.Tier == tier);
        }
    }

    [SdeFact]
    public async Task ToolReportsRequestedTierAndOnlyTheFailingKnownRosterByDefault()
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var dogma = new DogmaService(sde, NullLogger<DogmaService>.Instance);
        var predictions = new AbyssPredictions();
        var (raw, failed) = await ToolRunner.WithErrorTrackingAsync<string>(async () => await AbyssTools.Check(dogma, sde,
            null!, null!, Confessor, JsonSerializer.SerializeToElement(2), "firestorm", "destroyer", skills: "all5", predictions: predictions));
        Assert.False(failed);
        using var document = JsonDocument.Parse(raw);
        var result = document.RootElement;
        Assert.Equal("dangerous_rooms", result.EnumerateObject().First().Name);
        Assert.Equal("unknown", result.GetProperty("solo_viability").GetString());
        Assert.Equal(2, result.GetProperty("tier").GetInt32());
        Assert.Equal(0, result.GetProperty("your_runs").GetProperty("recorded").GetInt32());
        Assert.Equal(2, result.GetProperty("entry").GetProperty("filament_count").GetInt32());
        Assert.True(result.GetProperty("entry").GetProperty("fleet_required").GetBoolean());
        Assert.Equal("defense", result.GetProperty("assumptions").GetProperty("initial_mode").GetString());
        foreach (var key in new[] { "verdict", "tier_verdicts", "spawns", "upgrade", "crystal_trial", "stress_dangerous_rooms", "run_timing" })
            Assert.False(result.TryGetProperty(key, out _), key);
        var coverage = result.GetProperty("coverage");
        Assert.Equal(17, coverage.GetProperty("known_room_types").GetInt32());
        Assert.Equal(19, coverage.GetProperty("total_listed").GetInt32());
        Assert.NotEmpty(coverage.GetProperty("pending").EnumerateArray());
        Assert.Contains(coverage.GetProperty("unmodeled_hazards").EnumerateArray(), g => g.GetString() == "pylons_clouds_boundary");

        var weather = result.GetProperty("weather_fit").EnumerateArray().ToArray();
        Assert.Equal(new[] { 30, 50 }, weather.Select(w => w.GetProperty("roll_pct").GetInt32()));
        Assert.Equal(weather[0].GetProperty("hp").GetProperty("armor").GetDouble(),
            weather[1].GetProperty("hp").GetProperty("armor").GetDouble());
        Assert.True(weather[0].GetProperty("resist_pct").GetProperty("armor").GetProperty("thermal").GetDouble() >
            weather[1].GetProperty("resist_pct").GetProperty("armor").GetProperty("thermal").GetDouble());

        var warnings = result.GetProperty("dangerous_rooms").EnumerateArray().ToArray();
        Assert.InRange(warnings.Length, 1, 5);
        Assert.True(result.GetProperty("dangerous_rooms_omitted").GetInt32() > 0);
        Assert.All(warnings, w =>
        {
            Assert.Equal(1, w.GetProperty("pocket").GetInt32());
            Assert.False(w.TryGetProperty("breakdown", out _));
            Assert.False(w.TryGetProperty("roster", out _));
        });
        var (pinnedSde, dogmaData) = Data.Value;
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var pinnedWeather = AbyssWeather.Resolve("firestorm", 2, 50, pinnedSde, dogmaData, zip);
        var room = Assert.Single(AbyssRoomPack.Current.Rooms, r => r.Tier == 2 && r.Members.Any(m =>
            m.Count == 3 && pinnedSde.TypeName(m.TypeId) == "Striking Kikimora"));
        var encounter = new AbyssEncounter(room, room.Members.Select(m =>
            (AbyssNpc.Read(m.TypeId, pinnedSde, dogmaData, pinnedWeather), m)).ToArray());
        Assert.Equal(6, encounter.Members.Sum(m => m.Member.Count));
        Assert.Equal(322, encounter.Paper.Sum(), 2);
        Assert.Equal(25, encounter.Neut, 2);
        foreach (var warning in warnings)
        {
            using var detail = JsonDocument.Parse(await AbyssTools.RoomDetail(predictions,
                result.GetProperty("prediction_id").GetString()!, warning.GetProperty("room_id").GetString()!,
                warning.GetProperty("case_id").GetInt32()));
            var roomDetail = detail.RootElement.GetProperty("detail");
            var breakdown = roomDetail.GetProperty("breakdown");
            Assert.All(breakdown.GetProperty("damage_by_npc").EnumerateArray(), source => Assert.Contains(
                roomDetail.GetProperty("roster").EnumerateArray(), npc =>
                    npc.GetProperty("type_id").GetInt64() == source.GetProperty("type_id").GetInt64()));
        }

        var predictionId = result.GetProperty("prediction_id").GetString()!;
        var roomId = warnings[0].GetProperty("room_id").GetString()!;
        var caseId = warnings[0].GetProperty("case_id").GetInt32();
        using var cached = JsonDocument.Parse(await AbyssTools.RoomDetail(predictions, predictionId, roomId, caseId));
        var roster = cached.RootElement.GetProperty("detail").GetProperty("roster").EnumerateArray().Select(Member).ToArray();
        var pagedRoster = new List<(long TypeId, int Count)>();
        string? cursor = null;
        do
        {
            var page = await AbyssTools.RoomDetail(predictions, predictionId, roomId, caseId,
                detail: "/detail/roster", limit: 1, cursor: cursor);
            Assert.True(ToolOutput.ByteCount(page) <= ToolOutput.ByteBudget);
            using var detail = JsonDocument.Parse(page);
            var root = detail.RootElement;
            Assert.Equal(predictionId, root.GetProperty("summary").GetProperty("prediction_id").GetString());
            Assert.Equal(roomId, root.GetProperty("summary").GetProperty("room_id").GetString());
            Assert.Equal(caseId, root.GetProperty("summary").GetProperty("case_id").GetInt32());
            var member = Assert.Single(root.GetProperty("data").EnumerateArray());
            pagedRoster.Add(Member(member));
            Assert.Equal(roster.Length, root.GetProperty("total").GetInt32());
            cursor = root.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);
        Assert.Equal(roster, pagedRoster);

        var stressPage = await AbyssTools.Check(dogma, sde, null!, null!, Confessor, JsonSerializer.SerializeToElement(2),
            "firestorm", "destroyer", skills: "all5", stress: true, predictions: predictions,
            detail: "/run_timing/timeout_sequences", limit: 1);
        Assert.True(ToolOutput.ByteCount(stressPage) <= ToolOutput.ByteBudget);
        using var stress = JsonDocument.Parse(stressPage);
        var stressSummary = stress.RootElement.GetProperty("summary");
        Assert.Equal(AbyssSimulation.Budget, stressSummary.GetProperty("run_timing").GetProperty("budget_s").GetInt32());
        var timeout = Assert.Single(stress.RootElement.GetProperty("data").EnumerateArray());
        var failingRoom = timeout.GetProperty("sequence")[timeout.GetProperty("pocket").GetInt32() - 1].GetString()!;
        using var timeDetail = JsonDocument.Parse(await AbyssTools.RoomDetail(predictions,
            stressSummary.GetProperty("prediction_id").GetString()!, failingRoom, timeout.GetProperty("case_id").GetInt32()));
        Assert.Equal(AbyssSimulation.Budget, timeDetail.RootElement.GetProperty("detail").GetProperty("run_elapsed_s").GetDouble());

        static (long TypeId, int Count) Member(JsonElement member)
            => (member.GetProperty("type_id").GetInt64(), member.GetProperty("count").GetInt32());

        Assert.Equal(ToolSafety.ReadOnly, ToolSafetyAttribute.Of(ToolSafetyAttribute.ToolMethods["eve_abyss_check"]));

        var (error, invalid) = await ToolRunner.WithErrorTrackingAsync<string>(async () => await AbyssTools.Check(dogma, sde,
            null!, null!, Confessor, JsonSerializer.SerializeToElement(2), "firestorm", "cruiser", skills: "all5"));
        Assert.True(invalid);
        Assert.Equal("ineligible_hull", JsonDocument.Parse(error).RootElement.GetProperty("code").GetString());
    }

    [SdeFact]
    public async Task ToolSummarizesEveryCheckedRoomHardestFirstOnAnySdeBuild()
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var dogma = new DogmaService(sde, NullLogger<DogmaService>.Instance);
        var (raw, failed) = await ToolRunner.WithErrorTrackingAsync<string>(async () => await AbyssTools.Check(dogma, sde,
            null!, null!, Confessor, JsonSerializer.SerializeToElement(2), "firestorm", "destroyer", skills: "all5"));
        Assert.False(failed);
        Console.WriteLine(raw);
        using var document = JsonDocument.Parse(raw);
        var result = document.RootElement;
        var coverage = result.GetProperty("coverage");
        Assert.Equal("partial", coverage.GetProperty("status").GetString());
        Assert.False(coverage.TryGetProperty("unreadable_rooms", out _));
        var hardest = result.GetProperty("hardest_rooms").EnumerateArray().ToArray();
        Assert.InRange(hardest.Length, 1, 6);
        Assert.Equal(coverage.GetProperty("checked_rosters").GetInt32(), result.GetProperty("detail_fields").GetProperty("/rooms").GetInt32());
        var share = hardest.Select(r => r.GetProperty("cleared_cases").GetDouble() / r.GetProperty("tested_cases").GetInt32()).ToArray();
        Assert.Equal(share.Order(), share);
        Assert.All(hardest, r => Assert.True(r.GetProperty("incoming_hp_s").GetDouble() >= 0));
        Assert.Equal(hardest[0].GetProperty("room_id").GetString(),
            result.GetProperty("dangerous_rooms")[0].GetProperty("room_id").GetString());
    }

    [SdeFact]
    public async Task AssessmentDetailPagesReuseTheCachedPredictionWithoutRerunningSimulations()
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var dogma = new DogmaService(sde, NullLogger<DogmaService>.Instance);
        var predictions = new AbyssPredictions();
        var tier = JsonSerializer.SerializeToElement(2);
        var tracking = new AsyncLocal<bool>();
        long calls = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "EveBoardComputer.Abyss" && instrument.Name == "abyss.assessments")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, count, _, _) =>
        {
            if (tracking.Value) calls += count;
        });
        listener.Start();
        tracking.Value = true;

        using var first = await Read();
        Assert.Equal(AbyssWeather.Rolls(2).Count(), calls);
        var initialCalls = calls;
        var page = first.RootElement;
        var predictionId = page.GetProperty("summary").GetProperty("prediction_id").GetString();
        var expected = page.GetProperty("summary").GetProperty("coverage").GetProperty("pending").EnumerateArray()
            .Select(row => row.GetProperty("Name").GetString()).ToArray();
        Assert.True(expected.Length > 1);
        Assert.Equal(expected[0], page.GetProperty("data")[0].GetProperty("Name").GetString());

        var cursor = page.GetProperty("next_cursor").GetString();
        using var second = await Read(cursor);
        Assert.Equal(initialCalls, calls);
        Assert.Equal(predictionId, second.RootElement.GetProperty("summary").GetProperty("prediction_id").GetString());
        Assert.Equal(expected[1], second.RootElement.GetProperty("data")[0].GetProperty("Name").GetString());

        using var invalid = await Read(cursor, detail: "/weather_fit");
        Assert.Equal("invalid_input", invalid.RootElement.GetProperty("code").GetString());
        Assert.Equal(initialCalls, calls);

        async Task<JsonDocument> Read(string? cursor = null, string detail = "/coverage/pending") => JsonDocument.Parse(
            await AbyssTools.Check(dogma, sde, null!, null!, Confessor, tier, "firestorm", "destroyer",
                skills: "all5", predictions: predictions, detail: detail, limit: 1, cursor: cursor));
    }

    [Fact]
    public void StressWarningUsesSecondPocketAndItsOwnEntryState()
    {
        var res = new[] { new[] { 1d, 1, 1, 1 }, [1, 1, 1, 1], [1, 1, 1, 1] };
        var npc = new AbyssNpc(42, "First contact", [10, 20, 30], res, 0, 45, 0, 0, 500, 60_000, 1000, [], [], []);
        var start = new AbyssMember(42, 1);
        var first = new AbyssEncounter(new("first", 1, "fixture", 1, [start]), [(npc, start)]);
        var other = npc with { Id = 43, Name = "Second contact" };
        var carried = new AbyssMember(43, 1, [0, .28, 1]);
        var second = new AbyssEncounter(new("second", 1, "fixture", 2, [carried]), [(other, carried)]);
        var initial = new AbyssSimulation.RoomResult(first, "cleared", 75, 70, .6, null, 0, [0, 0, 50],
            0, 0, [20, 30, 0], "armor", 0, [], [], 32, 1, 0, 50, 100, 500, 50, 30, [], null, null);
        var witness = initial with
        {
            Encounter = second, Outcome = "ship_lost", Elapsed = 8, FirstArmorGone = 0,
            Entry = new(initial.EndHp, initial.EndCap, 1, 9, "defense"), EndHp = [0, 0, 0], FirstIncoming = 2,
            DamageByNpc = new() { [43] = 50 }
        };
        var policy = AbyssSimulation.Policies[0];
        var plan = new AbyssScenario(50, policy, AbyssPlan.Mixed, new("ship_lost", 83, [initial, witness], false),
            [first, second, first]);
        var raw = JsonSerializer.SerializeToElement(AbyssTools.Warning(Assert.Single(AbyssAssessment.Warnings([plan]))),
            CompactJson.Options);
        Assert.Equal("second", raw.GetProperty("room_id").GetString());
        Assert.Equal(2, raw.GetProperty("pocket").GetInt32());
        var breakdown = raw.GetProperty("breakdown");
        Assert.Equal(32, breakdown.GetProperty("entry").GetProperty("cap_gj").GetDouble());
        Assert.Equal(43, Assert.Single(breakdown.GetProperty("damage_by_npc").EnumerateArray()).GetProperty("type_id").GetInt64());
        Assert.Equal(.28, Assert.Single(raw.GetProperty("roster").EnumerateArray())
            .GetProperty("start_hp_fraction").GetProperty("armor").GetDouble());
    }

    [SdeFact]
    public async Task AssaultDamageControlHasSdeDurationAndIndependentHardenerStates()
    {
        var service = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var analyzer = new FitAnalysisService(new DogmaService(service, NullLogger<DogmaService>.Instance), service, null!);
        const string text = "[Retribution, ADC fixture]\nAssault Damage Control II\nEM Armor Hardener II\nThermal Armor Hardener II";
        var prepare = await analyzer.PrepareAsync(new(text, "all5"), requireLogin: false, default);
        var context = await prepare(text);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("firestorm", 1, 50, context.Sde, context.Dogma, zip);
        var engine = context.BuildChosen(context.Fit);
        var fit = AbyssFit.Project(context, engine, context.Fit, weather, null);
        var adc = Assert.Single(fit.Modules, m => m.Assault);
        Assert.Equal(10.125, adc.Cycle);
        Assert.Equal(150, adc.Reactivation);
        Assert.Equal(35, adc.Cap);
        var off = fit.Defenses(_ => false);
        var hardener = engine.Modules.Single(m => m.Name == "Thermal Armor Hardener II").Flag;
        var thermalOnly = fit.Defenses(slot => slot == hardener);
        Assert.Equal(off[1][0], thermalOnly[1][0], 8);
        Assert.True(thermalOnly[1][1] < off[1][1]);
        var adcOnly = fit.Defenses(slot => slot == adc.Slot);
        var adcDogma = engine.Modules.Single(m => m.Flag == adc.Slot);
        Assert.Equal(off[1][1] * .25 / adcDogma.Base[FitStats.Layers[1].Res[1]], adcOnly[1][1], 8);
        Assert.Equal(off[2][1] * .25 / adcDogma.Base[977], adcOnly[2][1], 8);
        Assert.Equal(thermalOnly[1][1], fit.Defenses(slot => slot == hardener)[1][1], 8);
    }

    [Fact]
    public void IncomingMissilesNeedLifetimeAndWebsStack()
    {
        Assert.Null(AbyssApplication.Intercept(new(7800, 0), new(500, 0), 1000, 10_000));
        Assert.Equal(8, AbyssApplication.Intercept(new(12_000, 0), new(-500, 0), 1000, 10_000));
        Assert.Equal(.5, AbyssApplication.Falloff(18_000, 10_000, 8000), 6);
        Assert.Equal(.1914, AbyssApplication.Stacked([-.6, -.6]), 4);
        var motion = AbyssMovement.Accelerate(default, new(1000, 0), 1, 4);
        Assert.InRange(motion.X, 220, 222);
    }

    [Fact]
    public void AssaultDamageControlPaysCapAndStaysOffDuringReactivation()
    {
        double[][] off = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];
        double[][] on = [[.25, .25, .25, .25], [.25, .25, .25, .25], [.25, .25, .25, .25]];
        var adc = new AbyssModule("LoSlot0", 10.125, 35, Hardener: true, Reactivation: 150, Assault: true);
        var fit = new AbyssFit([0, 1250, 25_000], on, off, 0, 1000, 0, 1, 1, 100, 100, 50, 50, false,
            10_000, 10_000, [adc], new Dictionary<long, long>(), [])
        {
            TankSlots = [adc.Slot], TankResonance = mask => mask == 0 ? off : on
        };
        var app = new WeaponApplication(false, 10_000, 0, 1, 1, 0, 0, 0, 0);
        var npc = new AbyssNpc(1, "Fixture target", [0, 0, 25], off, 0, 35, 0, 0, 1000, 10_000, 1000,
            [new([10, 0, 0, 0], 1, app)], [], []);
        var member = new AbyssMember(npc.Id, 1);
        var encounter = new AbyssEncounter(new("fixture", 2, "fixture", 1, [member]), [(npc, member)]);
        var policy = new AbyssSimulation.Policy(1000, 1000, 0, 2, false, Maneuver: false);
        var room = Assert.Single(AbyssSimulation.Run(fit, [encounter], policy).Rooms);
        Assert.True(room.AssaultActivations.Count >= 2);
        Assert.All(room.AssaultActivations.Zip(room.AssaultActivations.Skip(1)),
            pair => Assert.True(pair.Second - pair.First >= adc.Cycle + adc.Reactivation));
        Assert.Equal(fit.Cap - adc.Cap * room.AssaultActivations.Count, room.EndCap);
        Assert.InRange(room.DamageReceived, 10_000, 12_000);
    }

    [SdeFact]
    public async Task DualWebMissileFitChoosesRangeWithItsDronesAndCurrentCharge()
    {
        var service = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var analyzer = new FitAnalysisService(new DogmaService(service, NullLogger<DogmaService>.Instance), service, null!);
        const string text = """
            [Sacrilege, Web application fixture]
            Federation Navy Stasis Webifier
            Federation Navy Stasis Webifier
            10MN Afterburner II

            Heavy Assault Missile Launcher II, Nova Javelin Heavy Assault Missile

            Hammerhead II x5
            Nova Rage Heavy Assault Missile x300
            """;
        var prepare = await analyzer.PrepareAsync(new(text, "all5"), requireLogin: false, default);
        var context = await prepare(text);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var weather = AbyssWeather.Resolve("dark", 5, 50, context.Sde, context.Dogma, zip);
        var fit = AbyssFit.Project(context, context.BuildChosen(context.Fit), context.Fit, weather, null);
        Assert.NotEmpty(fit.Drones);
        var gun = Assert.Single(fit.Modules, m => m.Weapon is not null);
        var rage = Assert.Single(fit.Ammo[gun.Slot]);
        var npc = AbyssNpc.Read(56176, context.Sde, context.Dogma, weather);
        var far = AbyssSimulation.PreferredRange(fit, npc, [gun], 5000);
        var near = AbyssSimulation.PreferredRange(fit, npc, [rage], 5000);
        var web = Assert.Single(fit.Modules.Where(m => m.Web != 0).Select(m => m.WebRange).Distinct());
        Assert.InRange(far, .8 * web, web);
        Assert.InRange(near, .5 * web, web);
        Assert.True(rage.Weapon!.Application.FlightRangeM < gun.Weapon!.Application.FlightRangeM);
        var withoutWeb = fit with { Modules = fit.Modules.Where(m => m.Web == 0).ToArray() };
        Assert.True(AbyssSimulation.PreferredRange(withoutWeb, npc, [gun], 5000) >
            AbyssSimulation.PreferredRange(withoutWeb, npc, [rage], 5000));
    }

    [Theory]
    [InlineData("paint", 40)]
    [InlineData("web", -50)]
    public void PilotKillsCheapApplicationSupportWhileDamageFirstPicksTheLauncher(string effect, double amount)
    {
        double[][] resistances = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];
        var playerWeapon = new AbyssWeapon([50, 0, 0, 0], 2, new(false, 20_000, 5000, 1, 1, 0, 0, 0, 0));
        var launcher = new AbyssWeapon([60, 0, 0, 0], 2, new(true, 0, 0, 0, 0, 25_000, 100, 100, .7), 4000);
        var fit = new AbyssFit([2000, 100, 100], resistances, resistances, 0, 100, 0, 1, 1,
            500, 500, 40, 40, false, 25_000, 10_000, [new("HiSlot0", 2, 0, Weapon: playerWeapon)], new Dictionary<long, long>(), [])
        {
            LockSlots = 2
        };
        var damage = new AbyssNpc(1, "Launcher", [0, 0, 800], resistances, 0, 100, 0, 0, 8000, 25_000, 10_000,
            [launcher], [], []);
        var support = damage with { Id = 2, Name = "Support", Hp = [0, 0, 40], Weapons = [],
            Effects = [new(effect, amount, 25_000, Cycle: 5)] };
        var members = new[] { new AbyssMember(damage.Id, 1), new AbyssMember(support.Id, 1) };
        var room = new AbyssEncounter(new("fixture", 2, "fixture", 1, members), [(damage, members[0]), (support, members[1])]);
        var policy = AbyssSimulation.Policies[0] with { EntryM = 8000, GateM = 0 };

        var nominal = Assert.Single(AbyssSimulation.Run(fit, [room], policy).Rooms);
        var damageFirst = Assert.Single(AbyssSimulation.Run(fit, [room], policy with { DamageFirst = true }).Rooms);

        Assert.Equal(new[] { support.Id, damage.Id }, nominal.Kills.Select(k => k.TypeId));
        Assert.Equal(new[] { damage.Id, support.Id }, damageFirst.Kills.Select(k => k.TypeId));
        Assert.True(nominal.CombatDamage < damageFirst.CombatDamage);
    }

    [Fact]
    public void LayerSpillAndApplicationFollowHandCalculations()
    {
        double[] hp = [10, 50, 100];
        double[][] resonance = [[.5, 1, 1, 1], [1.5, 1, 1, 1], [1, 1, 1, 1]];
        var byLayer = new double[3];
        Assert.Equal(40, AbyssSimulation.Damage(hp, resonance, [40, 0, 0, 0], byLayer), 5);
        Assert.Equal(new[] { 0.0, 20, 100 }, hp);
        Assert.Equal(new[] { 10.0, 30, 0 }, byLayer);
        var turret = new WeaponApplication(false, 5000, 2000, 40, 40_000, 0, 0, 0, 0);
        Assert.Equal(.39505, DuelModel.Turret(turret, 7000, 0, 40), 5);
        var missile = new WeaponApplication(true, 0, 0, 0, 0, 9000, 100, 100, .5);
        Assert.Equal(.25, DuelModel.Missile(missile, 9000, 25, 400), 5);
        Assert.Equal(0, DuelModel.Missile(missile, 9001, 25, 400));
        Assert.True(AbyssSimulation.BeforeDeadline(1199));
        Assert.False(AbyssSimulation.BeforeDeadline(1200));
    }

    [Fact]
    public void RunCarriesAmmoCapAndTankAcrossAllThreeGates()
    {
        double[][] res = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];
        var app = new WeaponApplication(false, 10_000, 0, 1, 1, 0, 0, 0, 0);
        var shot = new AbyssWeapon([25, 0, 0, 0], 2, app);
        var ship = new AbyssFit([100, 100, 100], res, res, 0, 100, 0, 1, 1, 100, 100, 50, 50, false, 100_000, 10_000,
            [new("HiSlot0", 2, 10, 2, 1, Charge: 42, Loaded: 2, Weapon: shot),
             new("MedSlot0", 2, 0, 1, 3, Charge: 24, Loaded: 1, Inject: 40)],
            new Dictionary<long, long> { [42] = 6, [24] = 1 }, []);
        var npc = new AbyssNpc(1, "Fixture target", [0, 0, 30], res, 0, 50, 0, 0, 1000, 10000, 10000,
            [new([2, 0, 0, 0], 1, app)], [], []);
        var member = new AbyssMember(1, 1);
        var room = new AbyssEncounter(new("fixture", 2, "fixture", 1, [member]), [(npc, member)]);
        var policy = new AbyssSimulation.Policy(1000, 1000, 0, 2, false, Maneuver: false);
        var result = AbyssSimulation.Run(ship, [room, room, room], policy);
        Assert.Equal("cleared", result.Outcome);
        Assert.Equal(3, result.Rooms.Count);
        Assert.Equal(new long[] { 2, 2, 2 }, result.Rooms.Select(r => r.AmmoSpent));
        Assert.True(result.Rooms[2].EndHp[0] < result.Rooms[0].EndHp[0]);
        Assert.Equal(new[] { 80.0, 100, 80 }, result.Rooms.Select(r => r.EndCap));
        Assert.Equal(new long[] { 2, 1, 1 }, result.Rooms.Select(r => r.BoosterChargesLeft));
        var dry = ship with { Cargo = new Dictionary<long, long>() };
        var failed = AbyssSimulation.Run(dry, [room, room, room], policy);
        Assert.Equal("ship_lost", failed.Outcome);
        Assert.Contains("ammo_depleted", failed.Rooms[^1].Threats);

        var slowPolicy = policy with { GateSeconds = 400 };
        var timed = AbyssSimulation.Run(ship, [room, room, room], slowPolicy);
        Assert.Equal("timeout", timed.Outcome);
        Assert.Equal(AbyssSimulation.Budget, timed.Elapsed);
        Assert.Equal(timed.Elapsed, timed.Rooms.Sum(r => r.Elapsed));
        Assert.Equal(new[] { "cleared", "cleared", "timeout" }, timed.Rooms.Select(r => r.Outcome));
        Assert.Equal("cleared", AbyssSimulation.Run(ship, [room], slowPolicy).Outcome);
        for (var i = 1; i < timed.Rooms.Count; i++)
        {
            var entry = Assert.IsType<AbyssSimulation.PocketEntry>(timed.Rooms[i].Entry);
            Assert.Equal(timed.Rooms[i - 1].EndHp, entry.Hp);
            Assert.Equal(timed.Rooms[i - 1].EndCap, entry.Cap);
            Assert.Equal(timed.Rooms[i - 1].BoosterChargesLeft, entry.Boosters);
        }

        var plan = new AbyssScenario(30, slowPolicy, AbyssPlan.Repeat, timed, [room, room, room]);
        var clear = new AbyssScenario(50, policy, AbyssPlan.Repeat, result, [room, room, room]);
        var warnings = AbyssAssessment.Warnings([plan, clear]).ToArray();
        var timing = JsonSerializer.SerializeToElement(AbyssTools.RunTiming([plan, clear], warnings), CompactJson.Options);
        Assert.Equal(AbyssSimulation.Budget, timing.GetProperty("budget_s").GetInt32());
        Assert.Equal(2, timing.GetProperty("tested_cases").GetInt32());
        Assert.Equal(1, timing.GetProperty("timeout_cases").GetInt32());
        Assert.Equal(result.Elapsed, timing.GetProperty("slowest_clear_s").GetDouble());
        var sequence = Assert.Single(timing.GetProperty("timeout_sequences").EnumerateArray());
        Assert.Equal(3, sequence.GetProperty("pocket").GetInt32());
        Assert.Equal(new[] { "fixture", "fixture", "fixture" },
            sequence.GetProperty("sequence").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public void AbandonedDronesDoNotReturnInTheNextPocket()
    {
        double[][] res = [[1, 1, 1, 1], [1, 1, 1, 1], [1, 1, 1, 1]];
        var app = new WeaponApplication(false, 2200, 0, 1, 1, 0, 0, 0, 0);
        var ship = new AbyssFit([100, 100, 100], res, res, 0, 100, 0, 1, 1,
            0, 0, 50, 50, false, 10_000, 100_000, [], new Dictionary<long, long>(), [])
        {
            DroneControl = 10_000,
            Drones = [new("Fixture drone", 1, [100, 0, 0, 0], 4, app, 1000, 500, 1000)]
        };
        var npc = new AbyssNpc(1, "Fixture target", [0, 0, 25], res, 0, 50, 0, 0, 1000, 10_000, 10_000, [], [], []);
        var member = new AbyssMember(1, 1);
        var room = new AbyssEncounter(new("fixture", 1, "fixture", 1, [member]), [(npc, member)]);
        // The long gate transit leaves just enough time to jump by abandoning the drone.
        var policy = AbyssSimulation.Policies[0] with { EntryM = 4000, GateM = 0, GateSeconds = 1196 };
        var run = AbyssSimulation.Run(ship, [room, room, room], policy, recordDroneFire: true);

        Assert.Equal("timeout", run.Outcome);
        Assert.Equal(2, run.Rooms.Count);
        Assert.Equal("cleared", run.Rooms[0].Outcome);
        Assert.Equal(1, run.Rooms[0].Entry!.Drones);
        Assert.Equal(1, run.Rooms[0].AbandonedDrones);
        Assert.Equal(0, run.Rooms[1].Entry!.Drones);
        Assert.Empty(run.Rooms[1].DroneFireByTarget);
    }

    [Fact]
    public void ReviewPreservesEqualVolleysAndOnlyReportsSampledHp()
    {
        var root = Directory.CreateTempSubdirectory("abyss-review-");
        try
        {
            var folder = root.CreateSubdirectory("Gamelogs");
            File.WriteAllText(Path.Combine(folder.FullName, "fixture.txt"), """
                ------------------------------------------------------------
                  Gamelog
                  Listener: Test Pilot
                  Session Started: 2026.01.01 00:00:00
                ------------------------------------------------------------
                [ 2026.01.01 00:00:03 ] (combat) 50 from Ephialtes Lancer - Hits
                [ 2026.01.01 00:00:03 ] (combat) 50 from Ephialtes Lancer - Hits
                """);
            var logs = new EveLogService(new EveLogOptions { Path = root.FullName });
            var entry = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var input = new AbyssReviewInput("fixture", "fixture.txt", "Test Pilot", entry, entry.AddSeconds(20),
                Samples: [new(entry.AddSeconds(5), 82), new(entry.AddSeconds(10), 70)]);
            var result = JsonSerializer.SerializeToElement(AbyssReview.Compare(logs, "fixture", input, [], "Test Pilot"),
                CompactJson.Options);
            Assert.Equal("reviewed", result.GetProperty("status").GetString());
            Assert.Equal(5, result.GetProperty("comparisons")[0].GetProperty("observed_in_hp_s").GetDouble());
            Assert.Equal(70, result.GetProperty("observed_min_armor_pct").GetDouble());
            Assert.False(result.TryGetProperty("observed_min_hull_pct", out _));
            Assert.Equal("prediction_mismatch", JsonSerializer.SerializeToElement(
                AbyssReview.Compare(logs, "wrong", input, [], null)).GetProperty("status").GetString());
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void NamedTierResolves() => Assert.Equal(2, AbyssTools.ParseTier("Agitated"));
}
