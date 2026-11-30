using System.IO.Compression;
using System.Text.Json;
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
            null, (_, _) => engine, [], []);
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
        Assert.Equal(AbyssSimulation.Policies.Length, cases.Length);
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
        var (raw, failed) = await ToolRunner.WithErrorTrackingAsync<string>(async () => await AbyssTools.Check(dogma, sde,
            null!, null!, Confessor, JsonSerializer.SerializeToElement(2), "firestorm", "destroyer", skills: "all5"));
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
        foreach (var key in new[] { "verdict", "tier_verdicts", "spawns", "upgrade", "crystal_trial", "stress_dangerous_rooms" })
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
        Assert.All(warnings, w =>
        {
            Assert.Equal(1, w.GetProperty("pocket").GetInt32());
            if (w.GetProperty("breakdown").TryGetProperty("last_mode_changes", out var changes))
                Assert.InRange(changes.GetArrayLength(), 1, 3);
        });
        var kikis = Assert.Single(warnings, w => w.GetProperty("roster").EnumerateArray().Any(npc =>
            npc.GetProperty("npc").GetString() == "Striking Kikimora" && npc.GetProperty("count").GetInt32() == 3));
        var breakdown = kikis.GetProperty("breakdown");
        Assert.Equal(6, kikis.GetProperty("roster").EnumerateArray().Sum(npc => npc.GetProperty("count").GetInt32()));
        Assert.Equal(322, breakdown.GetProperty("paper_dps").GetDouble(), 2);
        Assert.Equal(25, breakdown.GetProperty("neut_ceiling_gj_s").GetDouble(), 2);
        Assert.Equal("ship_lost", kikis.GetProperty("failure").GetString());
        Assert.Equal(0, breakdown.GetProperty("end").GetProperty("hp").GetProperty("hull").GetDouble());
        Assert.All(breakdown.GetProperty("damage_by_npc").EnumerateArray(), source => Assert.Contains(
            kikis.GetProperty("roster").EnumerateArray(), npc => npc.GetProperty("type_id").GetInt64() == source.GetProperty("type_id").GetInt64()));
        Assert.Equal(ToolSafety.ReadOnly, ToolSafetyAttribute.Of(ToolSafetyAttribute.ToolMethods["eve_abyss_check"]));

        var (error, invalid) = await ToolRunner.WithErrorTrackingAsync<string>(async () => await AbyssTools.Check(dogma, sde,
            null!, null!, Confessor, JsonSerializer.SerializeToElement(2), "firestorm", "cruiser", skills: "all5"));
        Assert.True(invalid);
        Assert.Equal("ineligible_hull", JsonDocument.Parse(error).RootElement.GetProperty("code").GetString());
    }

    [SdeFact]
    public async Task OptInStressShowsTheSecondMarshalPocketAndItsOwnEntryState()
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var dogma = new DogmaService(sde, NullLogger<DogmaService>.Instance);
        var raw = await AbyssTools.Check(dogma, sde, null!, null!, Confessor, JsonSerializer.SerializeToElement(1),
            "firestorm", "destroyer", skills: "all5", stress: true);
        using var response = JsonDocument.Parse(raw);
        var result = response.RootElement;
        Assert.All(result.GetProperty("dangerous_rooms").EnumerateArray(), w => Assert.Equal(1, w.GetProperty("pocket").GetInt32()));
        var marshal = Assert.Single(result.GetProperty("stress_dangerous_rooms").EnumerateArray(), w =>
            w.GetProperty("stress").GetString() == "repeat" && w.GetProperty("pocket").GetInt32() == 2 &&
            w.GetProperty("room").GetString() == "Attacker Marshal Disparu Troop");
        Assert.True(marshal.GetProperty("run_elapsed_s").GetDouble() > marshal.GetProperty("pocket_elapsed_s").GetDouble());
        var npc = Assert.Single(marshal.GetProperty("roster").EnumerateArray());
        Assert.Equal(.28, npc.GetProperty("start_hp_fraction").GetProperty("armor").GetDouble());
        var breakdown = marshal.GetProperty("breakdown");
        Assert.Equal(427.5, breakdown.GetProperty("paper_dps").GetDouble());
        Assert.Equal(0, breakdown.GetProperty("neut_ceiling_gj_s").GetDouble());
        Assert.True(breakdown.GetProperty("entry").GetProperty("cap_gj").GetDouble() <
            result.GetProperty("weather_fit")[0].GetProperty("cap_gj").GetDouble());
        var damage = Assert.Single(breakdown.GetProperty("damage_by_npc").EnumerateArray());
        Assert.Equal(npc.GetProperty("type_id").GetInt64(), damage.GetProperty("type_id").GetInt64());
    }

    [SdeFact]
    public async Task AssaultDamageControlFitShowsPassiveStatsAndAnExplicitCoverageGap()
    {
        var sde = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var dogma = new DogmaService(sde, NullLogger<DogmaService>.Instance);
        const string fit = "[Retribution, ADC fixture]\nAssault Damage Control II";
        var raw = await AbyssTools.Check(dogma, sde, null!, null!, fit, JsonSerializer.SerializeToElement(1),
            "firestorm", "frigate", skills: "all5");
        using var response = JsonDocument.Parse(raw);
        var result = response.RootElement;
        Assert.Empty(result.GetProperty("dangerous_rooms").EnumerateArray());
        Assert.Equal("assault_damage_control_passive", result.GetProperty("assumptions").GetProperty("tank").GetString());
        Assert.Equal(2, result.GetProperty("weather_fit").GetArrayLength());
        var coverage = result.GetProperty("coverage");
        Assert.Equal("assault_damage_control_activation", coverage.GetProperty("status").GetString());
        Assert.Equal(0, coverage.GetProperty("checked_rosters").GetInt32());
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
