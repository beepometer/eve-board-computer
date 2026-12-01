using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class AbyssCalibrationTests(ITestOutputHelper output)
{
    private const int CacheAndLootSecondsPerRoom = 26;

    private sealed record Tolerance(double AbsoluteSeconds, double RelativeFraction);
    private sealed record Cohort(string Hull, string Weather, int Tier, string FitId, string[] Eft,
        int Starts, int Survived, int Timed, double? MedianSeconds, string[] PagesSha256);
    private sealed record Benchmark(Tolerance Tolerance, Cohort[] Cohorts);

    private const string ArbitratorFit = """
        [Arbitrator, T1 run]
        Drone Damage Amplifier II
        Drone Damage Amplifier II
        Damage Control II
        Medium Armor Repairer II
        Medium Armor Repairer II

        10MN Afterburner II
        Medium Capacitor Booster II, Navy Cap Booster 400
        Medium Compact Pb-Acid Cap Battery
        Drone Navigation Computer I

        Small Energy Nosferatu II
        Small Energy Nosferatu II

        Medium Auxiliary Nano Pump I
        Medium Capacitor Control Circuit I
        Medium Capacitor Control Circuit I

        Hammerhead I x5
        Hobgoblin I x5

        Navy Cap Booster 400 x20
        """;

    private const string ConfessorKiteFit = """
        [Confessor, Abyss T1 kite]
        Heat Sink II
        Heat Sink II
        Damage Control II
        Small Armor Repairer II
        Small Ancillary Armor Repairer, Nanite Repair Paste

        1MN Afterburner II
        Small Capacitor Booster II, Navy Cap Booster 100
        Optical Compact Tracking Computer, Optimal Range Script

        Small Focused Pulse Laser II, Scorch S
        Small Focused Pulse Laser II, Scorch S
        Small Focused Pulse Laser II, Scorch S
        Small Focused Pulse Laser II, Scorch S

        Small Capacitor Control Circuit II
        Small Capacitor Control Circuit II
        Small Energy Locus Coordinator I
        """;

    [SdeTheory]
    [InlineData("cruiser", "t1-sleepers-3-4", 252, 2635, 14495, 133)]
    [InlineData("destroyer", "t1-sleepers-foothold-illuminator-local", 197, 891, 14502, 33)]
    public async Task KarybdisRun(string trace, string roomId, int loggedS, int loggedIncoming,
        int loggedBossDamage, int loggedBossHits)
    {
        const string weatherName = "exotic";
        const long foothold = 47953;
        var isConfessor = trace == "destroyer";
        var eft = isConfessor ? ConfessorKiteFit : ArbitratorFit;
        var mode = isConfessor ? "sharpshooter" : null;
        var service = new SdeService(new() { Path = Path.GetDirectoryName(TestData.SdeZip) }, NullLogger<SdeService>.Instance);
        var dogma = new DogmaService(service, NullLogger<DogmaService>.Instance);
        var analyzer = new FitAnalysisService(dogma, service, null!);
        var prepare = await analyzer.PrepareAsync(new(eft, "all5", TacticalMode: mode), requireLogin: false, default);
        var context = await prepare(eft);
        Assert.Empty(context.Unknown);
        Assert.Equal(mode, context.Mode);
        var engine = context.BuildChosen(context.Fit);
        var pack = AbyssRoomPack.Current;
        var room = Assert.Single(pack.Rooms.Concat(pack.LocalObservations), r => r.Id == roomId);
        if (isConfessor)
        {
            Assert.Null(room.SourceRevision);
            Assert.Equal((weatherName, trace), (room.ObservedWeather, room.ObservedTrace));
            Assert.Equal((loggedS, (long)loggedIncoming), (room.LocalEvidence!.CombatSeconds, room.LocalEvidence.DamageTaken));
        }
        else
        {
            Assert.Equal((213993, 16), (room.SourceRevision, room.SourceTable));
        }
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        foreach (var roll in AbyssWeather.Rolls(1))
        {
            var weather = AbyssWeather.Resolve(weatherName, 1, roll, context.Sde, context.Dogma, zip);
            var fit = AbyssFit.Project(context, engine, context.Fit, weather, null);
            var encounter = Assert.IsType<AbyssEncounter>(
                AbyssEncounter.Read(room, weatherName, context.Sde, context.Dogma, weather, []));
            var (boss, member) = Assert.Single(encounter.Members, entry => entry.Npc.Id == foothold);
            Assert.Null(member.Start);
            Assert.Equal(new[] { 3356d, 431d, 10710d }, boss.StartingHp);
            // Allow one HP per logged hit for integer rounding. The simulator caps damage at remaining HP.
            Assert.InRange(Math.Abs(boss.StartingHp!.Sum() - loggedBossDamage), 0, loggedBossHits);
            foreach (var scenario in AbyssAssessment.Assess(weather, fit, [encounter], stress: false, default))
            {
                var result = Assert.Single(scenario.Run.Rooms);
                Assert.Equal("cleared", result.Outcome);
                var clearS = Assert.IsType<double>(result.Combat);
                // Timing and incoming are diagnostics because the logs do not capture the flight path.
                output.WriteLine($"{trace} {roll}% {scenario.Policy.EntryM}m, damage first {scenario.Policy.DamageFirst}, "
                    + $"burst heat {scenario.Policy.BurstHeat}: {clearS}s ({clearS - loggedS:+0.#;-0.#;0}s vs log), "
                    + $"{result.CombatDamage:F1} incoming ({result.CombatDamage - loggedIncoming:+0.0;-0.0;0} vs log), "
                    + $"boss {result.DamageByNpc.GetValueOrDefault(foothold):F1} incoming, "
                    + $"{result.AppliedDamage:F1} dealt, kills {string.Join(", ", result.Kills)}");
            }
        }

        // Read the actual checker room table, following the tool's paging with the same prediction.
        var predictions = new AbyssPredictions();
        string? cursor = null;
        var listed = new List<string?>();
        do
        {
            var (raw, failed) = await ToolRunner.WithErrorTrackingAsync<string>(async () => await AbyssTools.Check(
                dogma, service, null!, null!, eft, JsonSerializer.SerializeToElement(1), weatherName, trace,
                skills: "all5", tactical_mode: mode, predictions: predictions, detail: "/rooms", cursor: cursor, limit: 100));
            Assert.False(failed, raw);
            using var page = JsonDocument.Parse(raw);
            listed.AddRange(page.RootElement.GetProperty("data").EnumerateArray()
                .Select(row => row.GetProperty("room_id").GetString()));
            cursor = page.RootElement.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);
        Assert.Contains(roomId, listed);
        Assert.Equal(isConfessor, listed.Contains("t1-sleepers-foothold-illuminator-local"));
        Assert.Contains("t1-sleepers-3-4", listed);
    }

    [SdeFact]
    public async Task ArbitratorDevotedHunterRun()
    {
        var service = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var analyzer = new FitAnalysisService(new DogmaService(service, NullLogger<DogmaService>.Instance), service, null!);
        var prepare = await analyzer.PrepareAsync(new(ArbitratorFit, "all5"), requireLogin: false, default);
        var context = await prepare(ArbitratorFit);
        Assert.Empty(context.Unknown);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        foreach (var name in new[] { "exotic", "dark" })
        foreach (var roll in AbyssWeather.Rolls(1))
        {
            var weather = AbyssWeather.Resolve(name, 1, roll, context.Sde, context.Dogma, zip);
            var fit = Project(context.Fit);
            Assert.InRange(fit.Drones.Sum(d => d.Count * d.Volley.Sum() / d.Cycle), 162.5, 163.5);
            Assert.Contains("nosferatu_npc_capacitor", fit.Gaps);
            var withoutNos = Project(context.Fit with { Modules = context.Fit.Modules.Where(m => m.TypeId != 13001).ToList() });
            Assert.Equal(withoutNos.Modules, fit.Modules);
            // Four Hammerhead shots and one Hobgoblin shot per volley recur early in the log.
            var mixed = Project(context.Fit with { Drones = context.Fit.Drones.Select(d =>
                d with { Quantity = d.TypeId == 2183 ? 4 : 1 }).ToList() });
            var pack = AbyssRoomPack.Current.Rooms;
            foreach (var (id, profile, flight) in new[]
                {
                    ("t1-sansha-1-1", fit, "medium"), ("t1-sansha-1-1", mixed, "mixed"),
                    ("t1-sleepers-2-3", mixed, "mixed")
                })
            {
                var source = Assert.Single(pack, r => r.Id == id);
                var room = new AbyssEncounter(source, source.Members.Select(member =>
                    (AbyssNpc.Read(member.TypeId, context.Sde, context.Dogma, weather), member.InWeather(name))).ToArray());
                foreach (var policy in AbyssSimulation.Policies)
                {
                    var r = Assert.Single(AbyssSimulation.Run(profile, [room], policy, recordDroneFire: true).Rooms);
                    output.WriteLine($"RUN1 | {name} {roll} {id} {policy.EntryM}m {flight}"
                        + $" | {r.Outcome} {r.Elapsed} combat {r.Combat} kills {string.Join(",", r.Kills.Select(k => k.Seconds))}"
                        + $" | paper {profile.Drones.Sum(d => d.Count * d.Volley.Sum() / d.Cycle):F1} cap {profile.Cap:F1} control {profile.DroneControl}");
                    foreach (var (key, fire) in r.DroneFireByTarget)
                    {
                        var cycle = profile.Drones.Single(d => d.Name == key.Drone).Cycle;
                        output.WriteLine($"DRONE | {context.Sde.TypeName(key.Target)} {key.Drone} | {fire.ExpectedHits / fire.Shots:P1}"
                            + $" {fire.Shots} shots | {fire.AppliedDamage / (fire.LastShot - fire.FirstShot + cycle):F1} HP/s"
                            + $" | {fire.FirstShot:F1}–{fire.LastShot:F1}s {fire.AppliedDamage:F0} HP"
                            + $" | {fire.RangeSum / fire.Shots:F0}m {fire.SpeedSum / fire.Shots:F0}m/s {fire.AngleSum / fire.Shots:F3}rad/s");
                    }
                    if (id != "t1-sansha-1-1") continue;
                    Assert.True(r.Kills.Count >= 2, $"{name} {roll} {flight}: only {r.Kills.Count} kills");
                    // Anchor to the first damaging volley, 64 s after room entry. The earliest two full HP
                    // pools of damage were logged at 157 s, and the second kill preceded expiry at 233 s.
                    // Allow six 4 s cycles on the early side for the fixed flight's steadier shot cadence
                    // and the uncertain start/targets. This keeps the observed timer as the upper bound.
                    var secondKill = 64 + r.Kills.Take(2).Sum(k => k.Seconds) - r.DroneFireByTarget.Values.Min(d => d.FirstShot);
                    Assert.InRange(secondKill, flight == "mixed" ? 157 - 6 * 4 : 64, 233);
                }
            }

            AbyssFit Project(FitParser.ParsedFit parsed)
            {
                var engine = context.BuildChosen(parsed);
                // The skill sheet is unavailable. These plausible levels reproduce the paper damage and cap
                // from the fit snapshot. The command-range failure in the log establishes 40 km.
                foreach (var skill in engine.Skills)
                    if (skill.Name is "Amarr Cruiser" or "Medium Drone Operation" or "Light Drone Operation"
                        or "Drone Interfacing" or "Capacitor Management")
                        skill.Base[280] = skill.Name switch { "Drone Interfacing" => 2, "Capacitor Management" => 4, _ => 3 };
                engine.Wire();
                return AbyssFit.Project(context, engine, parsed, weather, null) with { DroneControl = 40_000 };
            }
        }
    }

    [SdeFact]
    public async Task FirestormMarshalAndKikimoraDogmaDiagnosticsCompareTacticsAndRosterOrder()
    {
        var service = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var analyzer = new FitAnalysisService(new DogmaService(service, NullLogger<DogmaService>.Instance), service, null!);
        var prepare = await analyzer.PrepareAsync(new(AbyssTests.Confessor, "all5"), requireLogin: false, default);
        var context = await prepare(AbyssTests.Confessor);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        const long marshal = 56176;
        for (var tier = 1; tier <= 2; tier++)
        {
            var weather = AbyssWeather.Resolve("firestorm", tier, 50, context.Sde, context.Dogma, zip);
            var fit = AbyssFit.Project(context, context.BuildChosen(context.Fit), context.Fit, weather, null);
            Assert.Equal(1.0 / 3, fit.Modes["sharpshooter"].DampResonance, 5);
            Assert.Equal(1.0 / 3, fit.Modes["sharpshooter"].DisruptionResonance, 5);
            Assert.True(fit.Modes["propulsion"].PropVelocityTime < fit.Modes["defense"].PropVelocityTime);
            var source = tier == 1
                ? Assert.Single(AbyssRoomPack.Current.Rooms, r => r.Tier == 1 && r.Members.Length == 1 && r.Members[0].TypeId == marshal)
                : Assert.Single(AbyssRoomPack.Current.Rooms, r => r.Tier == 2 && r.Members.Any(m =>
                    m.Count == 3 && context.Sde.Types.GetValueOrDefault(m.TypeId)?.Name == "Striking Kikimora"));
            var room = new AbyssEncounter(source, source.Members.Select(member =>
                (AbyssNpc.Read(member.TypeId, context.Sde, context.Dogma, weather), member.InWeather("firestorm"))).ToArray());
            if (tier == 1)
            {
                var weapon = Assert.Single(room.Members[0].Npc.Weapons);
                Assert.Equal(2565, weapon.Volley.Sum(), 4);
                Assert.Equal(6, weapon.Cycle);
            }
            else
            {
                Assert.Equal(322, room.Paper.Sum(), 4);
                Assert.Equal(25, room.Neut, 4);
            }
            var policy = AbyssSimulation.Policies[0];
            var cold = AbyssSimulation.Run(fit, [room], policy);
            var permuted = AbyssSimulation.Run(fit, [room with { Members = room.Members.Reverse().ToArray() }], policy);
            Assert.Equal((cold.Outcome, cold.Elapsed), (permuted.Outcome, permuted.Elapsed));
            Assert.Equal(cold.Rooms[0].DamageReceived, permuted.Rooms[0].DamageReceived, 8);
            var burst = AbyssSimulation.Run(fit, [room], policy with { BurstHeat = true });
            var fixedMode = AbyssSimulation.Run(fit.Modes["sharpshooter"], [room], policy);
            Assert.Empty(fixedMode.Rooms[0].Modes);
            output.WriteLine($"DIAGNOSTIC T{tier} {room.Room.Id} | cold {cold.Outcome} {cold.Elapsed}s"
                + $" | burst {burst.Outcome} {burst.Elapsed}s | fixed sharpshooter {fixedMode.Outcome} {fixedMode.Elapsed}s");
        }
    }

    [SdeFact]
    public async Task CompareModelWithPublicSoloRuns()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "abyss-calibration.json");
        var fixture = JsonSerializer.Deserialize<Benchmark>(await File.ReadAllTextAsync(path),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
        var service = new SdeService(new SdeOptions { Path = Path.GetDirectoryName(TestData.SdeZip) },
            NullLogger<SdeService>.Instance);
        var analyzer = new FitAnalysisService(new DogmaService(service, NullLogger<DogmaService>.Instance), service, null!);
        using var zip = ZipFile.OpenRead(TestData.SdeZip);
        var pack = AbyssRoomPack.Current;
        var outside = new List<string>();
        var fleet = 0;
        Assert.Equal(19, fixture.Cohorts.Length);
        foreach (var cohort in fixture.Cohorts)
        {
            Assert.True(Guid.TryParse(cohort.FitId, out _));
            Assert.InRange(cohort.Timed, 3, cohort.Survived);
            Assert.InRange(cohort.Survived, 1, cohort.Starts);
            Assert.All(cohort.PagesSha256, digest => Assert.Equal(64, digest.Length));
            var label = $"{cohort.Hull} T{cohort.Tier} {cohort.Weather}";
            var observed = string.Create(CultureInfo.InvariantCulture,
                $"{cohort.Survived}/{cohort.Starts} {cohort.MedianSeconds:F1}s n={cohort.Timed}");
            var eft = string.Join('\n', cohort.Eft);
            var prepare = await analyzer.PrepareAsync(new(eft, "all5"), requireLogin: false, default);
            var context = await prepare(eft);
            if (context.Unknown.Count > 0)
            {
                outside.Add(label);
                output.WriteLine($"BENCH | {label} | unknown | {observed} | unknown | False False | {string.Join(", ", context.Unknown)}");
                continue;
            }
            var engine = context.BuildChosen(context.Fit);
            Assert.Equal(cohort.Hull, engine.Ship.Name);
            var trace = Assert.Single(AbyssData.AllowedTraces(zip, context.Fit.ShipTypeId, engine.Ship.GroupId));
            // A remote repairer with no local repair is a fleet fit. A one-ship label on it is not a solo run.
            if (cohort.Eft.Any(line => line.Contains("Remote Armor Repairer", StringComparison.Ordinal) ||
                    line.Contains("Remote Shield Booster", StringComparison.Ordinal)) &&
                !cohort.Eft.Any(line => line.Contains(" Armor Repairer", StringComparison.Ordinal) && !line.Contains("Remote", StringComparison.Ordinal) ||
                    line.Contains("Shield Booster", StringComparison.Ordinal) && !line.Contains("Remote", StringComparison.Ordinal)))
            {
                fleet++;
                output.WriteLine($"BENCH | {label} | {trace} | {observed} | fleet fit, not scored");
                continue;
            }
            var runs = new List<AbyssSimulation.RunResult>();
            var withoutEdencom = new List<AbyssSimulation.RunResult>();
            foreach (var roll in AbyssWeather.Rolls(cohort.Tier))
            {
                var weather = AbyssWeather.Resolve(cohort.Weather, cohort.Tier, roll, context.Sde, context.Dogma, zip);
                var fit = AbyssFit.Project(context, engine, context.Fit, weather, null);
                Assert.True(fit.Modules.Any(m => m.Weapon is not null) || fit.Drones.Length > 0, cohort.Hull);
                var families = pack.Rooms.Where(r => r.Tier == cohort.Tier).OrderBy(r => r.Id, StringComparer.Ordinal)
                    .GroupBy(r => r.Family).Select(group => group.Select(room => new AbyssEncounter(room,
                        room.Members.Select(member => (AbyssNpc.Read(member.TypeId, context.Sde, context.Dogma, weather),
                            member.InWeather(cohort.Weather))).ToArray())).ToArray()).ToArray();
                Sample(families, runs);
                Sample(families.Where(f => f[0].Room.Family != "edencom").ToArray(), withoutEdencom);

                void Sample(AbyssEncounter[][] included, List<AbyssSimulation.RunResult> samples)
                {
                    for (var sample = 0; sample < 12; sample++)
                    {
                        var sequence = Enumerable.Range(0, 3).Select(pocket =>
                        {
                            var family = included[(sample + pocket) % included.Length];
                            return family[(sample / included.Length + pocket) % family.Length];
                        }).ToArray();
                        var distance = 35_000 + (sample % 3) * 17_500;
                        var policy = AbyssSimulation.Policies[0] with { EntryM = distance, GateM = distance };
                        samples.Add(WithLootAllowance(AbyssSimulation.Run(fit, sequence, policy)));
                    }
                }
            }
            if (!WriteBenchmark(runs, "")) outside.Add(label);
            WriteBenchmark(withoutEdencom, " NO EDENCOM");

            bool WriteBenchmark(List<AbyssSimulation.RunResult> samples, string suffix)
            {
                var clear = samples.Where(r => r.Outcome == "cleared").Select(r => r.Elapsed).Order().ToArray();
                double? median = clear.Length == 0 ? null : (clear[(clear.Length - 1) / 2] + clear[clear.Length / 2]) / 2;
                var outcome = (clear.Length * 2 > samples.Count) == (cohort.Survived * 2 > cohort.Starts);
                var tolerance = Math.Max(fixture.Tolerance.AbsoluteSeconds, cohort.MedianSeconds!.Value * fixture.Tolerance.RelativeFraction);
                var timing = median is { } predicted && Math.Abs(predicted - cohort.MedianSeconds.Value) <= tolerance;
                var failures = samples.Where(r => r.Outcome != "cleared").ToArray();
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"BENCH{suffix} | {label} | {trace} | {observed} | {clear.Length}/{samples.Count} {median:F1}s | {outcome} {timing} | {string.Join(", ", failures.GroupBy(r => r.Outcome).Select(g => $"{g.Key}={g.Count()}"))}"));
                foreach (var failed in failures.GroupBy(r => (r.Rooms[^1].Encounter.Room.Id, r.Outcome, Pocket: r.Rooms.Count))
                    .OrderByDescending(g => g.Count()))
                {
                    var worst = failed.First().Rooms[^1];
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  FAIL{suffix} | {failed.Key.Id} {failed.Key.Outcome} pocket {failed.Key.Pocket} x{failed.Count()} | {worst.Encounter.Room.Label ?? string.Join(", ", worst.Encounter.Members.Select(m => $"{m.Member.Count}x {m.Npc.Name}"))} | {worst.Elapsed}s simulated in {worst.CombatDamage / Math.Max(.5, worst.Combat ?? worst.Elapsed):F0} hp/s rep {worst.CombatRepair / Math.Max(.5, worst.Combat ?? worst.Elapsed):F0} hp/s cap min {worst.MinCap:P0} kills {worst.Kills.Count}/{worst.Encounter.Members.Sum(m => m.Member.Count)} entry hp {worst.Entry?.Hp.Sum():F0} range {worst.LastRangeM:F0} threats {string.Join(",", worst.Threats)}"));
                }
                return outcome && timing;
            }
        }
        output.WriteLine($"CALIBRATION | {fixture.Cohorts.Length - fleet - outside.Count}/{fixture.Cohorts.Length - fleet} within both outcome and timing tolerance, {fleet} fleet fits not scored");
        if (Environment.GetEnvironmentVariable("ABYSS_REQUIRE_CALIBRATION") == "1")
            Assert.True(outside.Count == 0, $"Outside calibration tolerance: {string.Join(", ", outside)}");
    }

    private static AbyssSimulation.RunResult WithLootAllowance(AbyssSimulation.RunResult run)
    {
        double elapsed = 0;
        for (var i = 0; i < run.Rooms.Count; i++)
        {
            var room = run.Rooms[i];
            elapsed += room.Elapsed + (room.Outcome == "cleared" ? CacheAndLootSecondsPerRoom : 0);
            if (!AbyssSimulation.BeforeDeadline(elapsed))
                return run with { Outcome = "timeout", Elapsed = AbyssSimulation.Budget, Rooms = run.Rooms.GetRange(0, i + 1) };
        }
        return run with { Elapsed = elapsed };
    }
}
