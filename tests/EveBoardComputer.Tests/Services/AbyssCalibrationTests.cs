using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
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
