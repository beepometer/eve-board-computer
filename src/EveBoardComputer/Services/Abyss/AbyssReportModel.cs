using System.IO.Compression;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssModelCase(string RoomId, int WeatherRollPct, string Policy, string Outcome,
    double? ClearS, double PocketS, double? IncomingHpS, double? AppliedDps);
internal sealed record AbyssRoomModel(string Status, string[]? MatchingRoomIds = null, AbyssModelCase[]? Cases = null,
    int? SdeBuild = null, int? PackRevision = null, string? InitialMode = null);

internal static class AbyssReportModel
{
    internal const string Evidence = "Room matches use logged NPC names and minimum counts. Drifter variants can share a combat-log name. Fresh checker cases use defense mode when unobserved. Observed clear spans logged hostile contact when progression supports it.";

    internal static AbyssRoom[] Match(AbyssLogRun run, AbyssReportRoom room, AbyssRoomPack pack, SdeLite sde)
    {
        if (room.MinimumCounts.Count == 0) return [];
        var observed = room.MinimumCounts.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return pack.Rooms.Concat(pack.LocalObservations)
            .Where(r => (run.Tier is null || r.Tier == run.Tier) &&
                (r.ObservedWeather is null || run.Weather is null || r.ObservedWeather == run.Weather) &&
                (r.ObservedTrace is null || run.Fit?.Trace is null || r.ObservedTrace == run.Fit.Trace))
            .Where(r =>
            {
                var counts = r.Members.GroupBy(m => LogName(m.TypeId, sde, observed),
                        StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Sum(m => m.Count), StringComparer.OrdinalIgnoreCase);
                return room.MinimumCounts.Count == counts.Count &&
                    room.MinimumCounts.All(npc => counts.GetValueOrDefault(npc.Key) >= npc.Value);
            }).ToArray();
    }

    private static string LogName(long typeId, SdeLite sde, HashSet<string> observed)
    {
        var name = sde.TypeName(typeId);
        if (observed.Contains(name) || !sde.Types.ContainsKey(typeId)) return name;
        // CCP dogma separates tiers and EWAR roles. The combat log uses the shared pilot names.
        return typeId switch
        {
            >= 47953 and <= 47957 or 56214 => "Karybdis Tyrannos",
            >= 47958 and <= 47960 => "Scylla Tyrannos",
            _ => name
        };
    }

    internal static async Task<AbyssReportRoom[]> CompareAsync(AbyssLogRun run, SdeService sdeService,
        DogmaService? dogmaService, SdeLite? fallback, CancellationToken ct)
    {
        var report = run.Report!;
        var pack = AbyssRoomPack.Current;
        var sde = await CharacterDataService.TryReadAsync(() => sdeService.GetCurrentAsync(ct), ct) ?? fallback;
        if (sde is null)
            return report.Rooms.Select(r => r with { Model = new("unavailable_static_data") }).ToArray();
        var matches = report.Rooms.Select(r => Match(run, r, pack, sde)).ToArray();
        var fit = run.Fit;
        var unavailable = run.Tier is null || run.Weather is null ? "unavailable_tier_or_weather"
            : fit is not { Skills: not null, Implants: not null, Boosters: not null } ? "unavailable_recorded_fit"
            : dogmaService is null ? "unavailable_dogma" : null;
        var cases = new List<AbyssModelCase>();
        var modes = fit is null ? [] : FitAnalysisService.TacticalModes(sde, fit.Hull);
        var mode = modes.Count == 0 ? null : fit?.Mode ?? "defense";
        if (unavailable is null && matches.Any(m => m.Length > 0))
        {
            try
            {
                var dogma = await dogmaService!.GetAsync(sde, ct);
                using var archive = SdeService.OpenArchive(sdeService.ZipPath);
                if (FileStamp.OfOpenFile(archive) != sde.Source) throw new SdeGenerationChangedException();
                using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
                var parsed = new FitParser.ParsedFit(fit!.Hull, sde.TypeName(fit.Hull), [.. fit.Modules], [.. fit.Drones], []);
                foreach (var (id, quantity) in fit.Cargo) parsed.Cargo[id] = quantity;
                FitEngine Build(FitParser.ParsedFit input, long? modeType) => FitAnalysisService.BuildEngine(sde, dogma, input,
                    modeType, id => fit.Skills!.GetValueOrDefault(id), fit.Implants!, fit.Boosters!, [0, 0, 0, 0]);
                var context = new FitAnalysisService.PreparedFit(sde, dogma, parsed, "recorded", "recorded entry skills",
                    modes, mode, (input, modeType, _) => Build(input, modeType), [], []);
                var engine = context.BuildChosen(parsed);
                AbyssFit.Validate(context, engine, parsed, supplies: null);

                foreach (var roll in AbyssWeather.Rolls(run.Tier!.Value))
                {
                    var weather = AbyssWeather.Resolve(run.Weather!, run.Tier.Value, roll, sde, dogma, zip);
                    var ship = AbyssFit.Project(context, engine, parsed, weather, supplies: null);
                    var npcs = new Dictionary<long, AbyssNpc?>();
                    var encounters = matches.SelectMany(m => m).DistinctBy(r => r.Id)
                        .Where(r => r.ObservedRoll is null || r.ObservedRoll == roll)
                        .Select(r => AbyssEncounter.Read(r, run.Weather!, sde, dogma, weather, npcs))
                        .OfType<AbyssEncounter>().ToArray();
                    foreach (var scenario in AbyssAssessment.Assess(weather, ship, encounters, stress: false, ct))
                    {
                        var result = scenario.Run.Rooms[0];
                        var seconds = result.Combat ?? result.Elapsed;
                        var policy = scenario.Policy.DamageFirst ? "damage_first" : scenario.Policy.BurstHeat ? "burst_heat"
                            : scenario.Policy.Adverse ? "adverse" : "reference";
                        cases.Add(new(result.Encounter.Room.Id, roll, policy, result.Outcome,
                            result.Combat, result.Elapsed,
                            seconds > 0 ? Math.Round(result.CombatDamage / seconds, 2) : null,
                            seconds > 0 ? Math.Round(result.AppliedDamage / seconds, 2) : null));
                    }
                }
            }
            catch (Exception ex) when (CharacterDataService.IsReadFailure(ex, ct) ||
                ex is InvalidDataException or KeyNotFoundException or AbyssInputException)
            {
                unavailable = "unavailable_model_inputs";
            }
        }

        return report.Rooms.Select((r, i) =>
        {
            var ids = matches[i].Select(m => m.Id).ToArray();
            var rows = cases.Where(c => ids.Contains(c.RoomId)).ToArray();
            var status = r.MinimumCounts.Count == 0 ? "unavailable_npc_evidence"
                : ids.Length == 0 ? "missing_from_pack"
                : unavailable ?? (rows.Length == 0 ? "unreadable_pack_room" : "simulated");
            return r with { Model = new(status, ids, rows, sde.Build, pack.Revision, mode) };
        }).ToArray();
    }
}
