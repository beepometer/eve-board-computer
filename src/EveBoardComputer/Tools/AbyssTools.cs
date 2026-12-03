using System.ComponentModel;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Esi;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class AbyssTools
{
    private const int PredictionIdLength = 24;
    private static readonly string[] Tiers = AbyssData.Tiers;
    private static readonly string[] Sizes = AbyssTrace.All.Select(t => t.Name).ToArray();

    [McpServerTool(Name = "eve_abyss_check"), Description("Alpha: Check solo Abyss entry, weather-adjusted fit and worst modeled failures.")]
    public static Task<string> Check(
        DogmaService dogmaService, SdeService sdeService, CharacterDataService me, EveLogService logs,
        [Description("EFT fit including loaded charges and spare cargo, or 'current'")] string fit,
        [Description("Tier 0–6 or tier name (e.g. agitated)")] JsonElement tier,
        [Description("dark, electrical, exotic, firestorm, or gamma")] string weather,
        [Description("frigate, destroyer, or cruiser")] string filament_size,
        [Description("mine, trained, or all5 for an explicit EFT fit")] string skills = "mine",
        [Description("Optional logged-in character ID or name")] string? character = null,
        [Description("Initial tactical destroyer mode: defense, sharpshooter, or propulsion")] string? tactical_mode = null,
        [Description("Spare cargo overrides by type ID, excluding loaded quantities")] Dictionary<long, int>? supplies = null,
        [Description("Also test hypothetical repeated and mixed three-pocket sequences")] bool stress = false,
        [Description("Optional local gamelog comparison for a modeled room or repeated sequence")] AbyssReviewInput? review = null,
        AbyssHistory? history = null, AbyssTelemetry? telemetry = null,
        CancellationToken ct = default, AbyssPredictions? predictions = null,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null) => ToolRunner.RunAsync<object>(async () =>
    {
        var n = ParseTier(tier.ValueKind switch
        {
            JsonValueKind.String => tier.GetString()!,
            JsonValueKind.Number => tier.GetRawText(),
            _ => ""
        });
        var size = EnumOf(filament_size, "filament_size", Sizes);
        var trace = AbyssTrace.All.Single(t => t.Name == size);
        var w = EnumOf(weather, "weather", AbyssWeather.Names);
        var skillMode = EnumOf(skills, "skills", ["mine", "trained", "all5"]);
        var mode = tactical_mode is null ? null : EnumOf(tactical_mode, "tactical_mode", ["defense", "sharpshooter", "propulsion"]);
        if (string.IsNullOrWhiteSpace(fit)) throw new AbyssInputException("invalid_input", "fit");
        var current = fit.Trim().Equals("current", StringComparison.OrdinalIgnoreCase);
        if (current && skillMode == "all5") throw new AbyssInputException("invalid_input", "skills", allowed: new[] { "mine", "trained" });
        if (supplies?.Any(kv => kv.Key <= 0 || kv.Value < 0) == true)
            throw new AbyssInputException("invalid_input", "supplies");

        var skillPilot = skillMode == "all5" ? null : me.ResolveCharacter(character);
        var (pilot, grant) = skillPilot is null ? HistoryPilot(history, me, character) : (skillPilot.CharacterId, skillPilot.GrantId);
        var requestKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            fit, tier = n, weather = w, size, skillMode, mode,
            supplies = supplies?.OrderBy(item => item.Key).ToArray(), stress, review, pilot, grant
        }, CompactJson.Options)));
        var pageScope = new { tool = "eve_abyss_check", requestKey, detail };
        if (cursor is not null)
        {
            var separator = cursor.IndexOf('.');
            if (separator != PredictionIdLength)
                throw ToolOutput.InvalidCursor();
            var predictionId = cursor[..separator];
            var continuation = new ReferencePage(pageScope, limit, cursor, ct, cursorPrefix: predictionId);
            var saved = predictions?.FindAssessment(predictionId, requestKey) ?? throw ToolOutput.InvalidCursor();
            return PageAssessment(saved, continuation, detail);
        }

        if (!File.Exists(sdeService.ZipPath))
            throw new FileNotFoundException(sdeService.MissingDataMessage("Install CCP static data."));
        var analyzer = new FitAnalysisService(dogmaService, sdeService, me);
        var prepare = await analyzer.PrepareAsync(new(fit, skillMode, [0, 0, 0, 0], TacticalMode: mode,
            Character: skillPilot?.CharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? character),
            requireLogin: true, ct);
        var context = await prepare(fit);
        var parsed = context.Fit;
        var sde = context.Sde;
        var dogma = context.Dogma;
        var engine = context.BuildChosen(parsed);
        if (context.Unknown.Count > 0) throw new AbyssInputException("unresolved_fit_item", "fit", context.Unknown[0]);
        if (supplies?.Keys.Any(id => !sde.Types.ContainsKey(id)) == true)
            throw new AbyssInputException("unresolved_fit_item", "supplies");
        if (mode is not null && context.Mode is null) throw new AbyssInputException("invalid_input", "tactical_mode");
        using var archive = SdeService.OpenArchive(sdeService.ZipPath);
        if (FileStamp.OfOpenFile(archive) != sde.Source) throw new SdeGenerationChangedException();
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        var allowed = AbyssData.AllowedTraces(zip, parsed.ShipTypeId, engine.Ship.GroupId);
        if (!allowed.Contains(size)) throw new AbyssInputException("ineligible_hull", "filament_size", allowed: allowed);
        if (current && parsed.Modules.Count == 0) throw new AbyssInputException("incomplete_current_fit", "fit");
        AbyssFit.Validate(context, engine, parsed, supplies);
        var missingCharges = FitCharges.Missing(engine, parsed, AbyssFit.CargoFor(parsed, supplies));
        var loadout = AbyssLoadout.Capture(context, engine, size, supplies);
        var pack = AbyssRoomPack.Current;
        var documented = pack.Rooms.Where(r => r.Tier == n).ToArray();
        var pending = pack.Pending.Where(r => r.Tier == n).ToArray();
        var observed = telemetry is not null ? await telemetry.LookupAsync(n, w, size, sde, ct) : null;
        var localRooms = pack.LocalObservations.Where(r => r.Tier == n && r.ObservedWeather == w
            && r.ObservedTrace == size).ToArray();
        var knownRosters = documented.Select(r => Signature(r.Members)).ToHashSet();
        var extra = localRooms.Where(r => !knownRosters.Contains(Signature(r.Members))).ToList();
        var observedRosters = extra.Select(r => (Signature(r.Members), r.ObservedRoll)).ToHashSet();
        if (observed is not null)
        {
            foreach (var run in observed.Runs)
            {
                foreach (var room in run.Rooms)
                {
                    var signature = Signature(room.Members);
                    if (knownRosters.Contains(signature) || !observedRosters.Add((signature, run.Roll))) continue;
                    var families = room.Members.Select(m => AbyssData.Family(sde.TypeName(m.TypeId), sde)).Distinct().ToArray();
                    extra.Add(new(room.Id, n, families.Length == 1 ? families[0] : "mixed", -1,
                        room.Members, Label: Label(room.Members), ObservationSource: room.Source, ObservedAt: room.CapturedAt,
                        ObservedRoll: run.Roll));
                }
            }
            if (n == 0 && observed.EliteDramiel && !knownRosters.Contains(Signature([new(56347, 1)])) &&
                observedRosters.Add((Signature([new(56347, 1)]), null)))
                extra.Add(new("t0-angels-elite-dramiel-observed", 0, "angels", -1, [new(56347, 1)],
                    Label: sde.TypeName(56347), ObservationSource: "QSNA / " + AbyssTelemetry.Credit));
        }

        string Label(IEnumerable<AbyssMember> members) => string.Join(", ", members
            .OrderByDescending(m => m.Count)
            .Select(m => m.Count == 1 ? sde.TypeName(m.TypeId) : $"{m.Count}× {sde.TypeName(m.TypeId)}"));
        static string Signature(IEnumerable<AbyssMember> members) => string.Join(",", members.GroupBy(m => m.TypeId)
            .OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Sum(m => m.Count)}"));

        var gaps = new SortedSet<string>(StringComparer.Ordinal)
        {
            "approximate_npc_aggro_and_movement", "ewar_falloff_expectation", "missile_lead_approximation",
            "npc_repair_capacitor", "rack_heat_and_paste", "volley_variance", "loot_time"
        };
        if (pack.HazardScope != "verified") gaps.Add("pylons_clouds_boundary");
        if (pack.SequenceScope != "verified") gaps.Add("room_sequence");

        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            loadout.Key, tier = n, weather = w, size, context.SkillSource, pack.ContentHash,
            observed_rooms = extra.Select(r => new { r.Id, r.ObservedRoll, roster = Signature(r.Members) }), stress, model = "known_rooms_v4"
        })))[..PredictionIdLength].ToLowerInvariant();
        var page = new ReferencePage(pageScope, limit, null, ct, cursorPrefix: fingerprint);

        var scenarios = new List<AbyssScenario>();
        var stats = new List<object>();
        var unreadable = new SortedSet<string>(StringComparer.Ordinal);
        long filament = 0;
        foreach (var roll in AbyssWeather.Rolls(n))
        {
            var model = AbyssWeather.Resolve(w, n, roll, sde, dogma, zip);
            filament = model.FilamentTypeId;
            var ship = AbyssFit.Project(context, engine, parsed, model, supplies);
            stats.Add(Stats(model, ship));
            gaps.UnionWith(ship.Gaps);

            // The pack names NPC types; a room whose types the installed SDE no longer carries is reported, not simulated.
            var npcs = new Dictionary<long, AbyssNpc?>();
            var encounters = new List<AbyssEncounter>();
            foreach (var r in documented.Concat(extra.Where(r => r.ObservedRoll is null || r.ObservedRoll == roll)))
            {
                var room = r.Label is null ? r with { Label = Label(r.Members) } : r;
                if (AbyssEncounter.Read(room, w, sde, dogma, model, npcs) is { } encounter)
                    encounters.Add(encounter);
                else
                    unreadable.Add(r.Id);
            }
            gaps.UnionWith(npcs.Values.OfType<AbyssNpc>().SelectMany(npc => npc.Gaps));
            scenarios.AddRange(AbyssAssessment.Assess(model, ship, [.. encounters], stress, ct));
        }
        var warnings = AbyssAssessment.Warnings(scenarios).ToArray();
        var knownTypes = documented.Select(r => (r.Family, r.Table)).Distinct().ToArray();
        var pendingTypes = pending.Select(r => (r.Family, r.Table)).Distinct().ToArray();

        var personalRuns = pilot is { } characterId && history is not null ? history.Runs(characterId) : [];
        var local = AbyssHistory.Summarize(personalRuns, n, w, loadout, name => AbyssData.Family(name, sde));
        var killEvidence = history?.Losses(size, parsed.ShipTypeId);
        var fresh = WarningSummary(warnings, stress: false);
        var multiRoom = WarningSummary(warnings, stress: true);
        var rooms = RoomSummary(scenarios);
        var assessment = JsonSerializer.SerializeToElement(new
        {
            dangerous_rooms = fresh.Rows, dangerous_rooms_omitted = fresh.Omitted,
            hardest_rooms = rooms.Take(6),
            run_timing = stress ? RunTiming(scenarios, warnings) : null,
            stress_dangerous_rooms = stress ? multiRoom.Rows : null,
            stress_dangerous_rooms_omitted = stress ? multiRoom.Omitted : (int?)null,
            missing_charges = missingCharges.Length > 0 ? missingCharges : null,
            tier = n, weather = w, hull = engine.Ship.Name, solo_viability = "unknown",
            entry = new
            {
                hull_eligible = true, filament_size = size, filament_type_id = filament, filament_count = trace.Filaments,
                fleet_required = trace.RequiresFleet, max_ships = trace.MaxShips, modeled_ships = 1
            },
            assumptions = new
            {
                fit = current ? "current" : "eft", skills = context.SkillSource, initial_mode = context.Mode,
                asset_snapshot_at = parsed.AssetSnapshotAt,
                fresh_entry = "full_hp_and_cap",
                mode_cooldown_s = context.Mode is null ? (double?)null : AbyssMovement.ModeCooldown,
                spare_cargo = supplies is null ? "fit" : "fit_with_overrides", implants = engine.Implants.Count,
                tank = "sustained_modules_active_burst_inactive"
            },
            weather_fit = stats,
            rooms,
            coverage = new
            {
                status = scenarios.Count == 0 ? "no_known_rooms" : "partial",
                unreadable_rooms = unreadable.Count > 0 ? unreadable : null,
                known_room_types = knownTypes.Length, pending_room_types = pendingTypes.Length,
                total_listed = knownTypes.Union(pendingTypes).Count(), known_variants = documented.Length,
                observed_extra_rosters = extra.Count,
                checked_rosters = scenarios.Where(s => s.Plan == AbyssPlan.Fresh).Select(s => s.Sequence[0].Room.Id).Distinct().Count(),
                trace_scope = pack.ClassScope, weather_scope = pack.WeatherScope,
                pending = pending.Select(p => new { p.Name, p.Family, p.Table, p.Reason }),
                unmodeled_hazards = gaps
            },
            your_runs = new
            {
                recorded = local.Runs, outcomes = local.Outcomes, matching_solo = local.Comparable,
                occupancy_unknown = local.OccupancyUnknown,
                reached_rooms = local.ReachedRooms, identified_rooms = local.IdentifiedRooms,
                first_room_families = local.FirstRoomTypes
            },
            lethal_evidence = killEvidence is { Count: > 0 } ? killEvidence.Take(3).Select(k => new
            {
                hull = sde.TypeName(k.Hull), npc_attackers = k.Npcs.Select(sde.TypeName), source = k.Source, at = k.At.Date
            }) : null,
            local_room_observations = localRooms.Length == 0 ? null : localRooms.Select(r => new
            {
                room = documented.FirstOrDefault(d => Signature(d.Members) == Signature(r.Members))?.Id ?? r.Id,
                source = r.ObservationSource, observed_at = r.ObservedAt,
                minimum_npcs = r.Members.Select(m => new { npc = sde.TypeName(m.TypeId), count = m.Count }),
                combat = r.LocalEvidence
            }),
            telemetry = observed is null ? null : new
            {
                source = AbyssTelemetry.Credit, url = AbyssTelemetry.Url, status = observed.Status,
                public_runs = observed.Runs.Length
            },
            prediction_id = fingerprint,
            data = new { sde = sde.Build, rooms_sde = pack.SdeBuild, rooms_revision = pack.Revision },
            resolutions = FitInput.Notes(context.Resolutions),
            review = review is null ? null : AbyssReview.Compare(logs, fingerprint, review, scenarios, context.Listener, history, pilot)
        }, CompactJson.Options);
        var output = PageAssessment(assessment, page, detail);
        predictions?.Remember(fingerprint, requestKey, warnings, assessment);
        return output;
    }, errorPayload: Error, cancellationToken: ct);

    private static (long? Pilot, Guid? Grant) HistoryPilot(AbyssHistory? history, CharacterDataService? me, string? character)
    {
        if (history is null)
            return (null, null);
        if (character is null && history.FollowedPilot() is { } followed)
            return (followed, me?.Characters.FirstOrDefault(who => who.CharacterId == followed)?.GrantId);
        if (me is null)
            return (null, null);
        try
        {
            var pilot = me.ResolveCharacter(character);
            return (pilot.CharacterId, pilot.GrantId);
        }
        catch (NotLoggedInException)
        {
            return (null, null);
        }
    }

    private static object PageAssessment(JsonElement assessment, ReferencePage page, string? detail)
        => ToolProjection.Decision(assessment, page, detail, preview:
        [
            "/dangerous_rooms", "/hardest_rooms", "/run_timing/timeout_sequences", "/stress_dangerous_rooms",
            "/coverage/unreadable_rooms", "/weather_fit", "/coverage/pending",
            "/coverage/unmodeled_hazards", "/missing_charges", "/review/comparisons", "/review/gaps",
            "/lethal_evidence", "/resolutions"
        ], previewBudget: 4800, detailOnly: ["/your_runs/first_room_families"]);

    [McpServerTool(Name = "eve_abyss_room_detail"), ToolSafety(ToolSafety.ReadOnly, OpenWorld = false),
        Description("Alpha: Page diagnostics for a cached Abyss prediction, room and case.")]
    public static Task<string> RoomDetail(AbyssPredictions predictions,
        [Description("Prediction ID from eve_abyss_check")] string predictionId,
        [Description("Failing room ID from eve_abyss_check")] string roomId,
        [Description("Optional case ID from the warning summary")] int? caseId = null,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(() =>
        {
            var rows = predictions.Find(predictionId.Trim());
            if (rows is null)
                throw new ArgumentException("Prediction unavailable. Run eve_abyss_check again.", nameof(predictionId));
            var matches = rows.Select((warning, i) => (Warning: warning, Id: i + 1))
                .Where(row => row.Warning.Room.Encounter.Room.Id == roomId.Trim()).ToArray();
            var match = matches.FirstOrDefault(row => caseId is null || row.Id == caseId);
            if (match.Warning is null)
                return Task.FromResult<object?>(null);
            var page = new ReferencePage(new { tool = "eve_abyss_room_detail", predictionId = predictionId.Trim(),
                roomId = roomId.Trim(), caseId = match.Id, detail }, limit, cursor, ct);
            var output = ToolProjection.Decision(new
            {
                prediction_id = predictionId.Trim(),
                room_id = roomId.Trim(),
                case_id = match.Id,
                detail = Warning(match.Warning),
                other_case_ids = matches.Where(row => row.Id != match.Id).Select(row => row.Id).ToArray()
            }, page, detail, preview: ["/detail/roster", "/detail/breakdown/damage_by_npc", "/detail/sequence",
                "/detail/documented_hazards", "/detail/breakdown/last_kill_intervals", "/other_case_ids"]);
            return Task.FromResult<object?>(output);
        }, "No modeled failure matches this room and case.", cancellationToken: ct);

    [McpServerTool(Name = "eve_abyss_last_run"), ToolSafety(ToolSafety.ReadOnly, OpenWorld = false),
        Description("Alpha: Read an Abyss run report, combat evidence and model comparison.")]
    public static Task<string> LastRun(AbyssHistory history, CharacterDataService me,
        [Description("Optional character name or ID, required when several are logged in")] string? character = null,
        [Description("Zero-based index from newest to oldest. Defaults to 0.")] int runIndex = 0,
        [Description("Stable run start from a prior result. Overrides runIndex.")] DateTimeOffset? start = null,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(() =>
        {
            if (start is null && runIndex < 0) throw new ArgumentOutOfRangeException(nameof(runIndex));
            var who = me.ResolveCharacter(character);
            var runs = history.Runs(who.CharacterId).OrderByDescending(r => r.Start).ToArray();
            var index = start is { } at ? Array.FindIndex(runs, r => r.Start == at.UtcDateTime) : runIndex;
            if (index < 0 || index >= runs.Length) return Task.FromResult<object?>(null);
            var saved = runs[index];
            var report = saved.Report;
            var page = new ReferencePage(new { tool = "eve_abyss_last_run", pilotId = who.CharacterId,
                start = saved.Start, detail }, limit, cursor, ct);
            return Task.FromResult<object?>(ToolProjection.Decision(new
            {
                pilot_id = who.CharacterId,
                run_index = index,
                run_count = runs.Length,
                run_start = saved.Start,
                run = AbyssRunReview.From(saved),
                report = report is null ? null : new
                {
                    report.Clock, report.Combat, report.Loss, report.Cargo, samples = report.Samples,
                    fit = saved.Fit is { } fit ? new { fit.Hull, fit.Trace, fit.Build, saved.Mode, fit.AssetSnapshotAt, fit.ChargeSnapshotAt } : null,
                    timing_evidence = AbyssRunReport.TimingEvidence,
                    kill_evidence = AbyssRunReport.KillEvidence,
                    cargo_evidence = AbyssCargoReport.Evidence,
                    model_evidence = AbyssReportModel.Evidence
                },
                rooms = report?.Rooms
            }, page, detail, collection: "rooms", preview: ["/run/Rooms", "/report/samples"],
                projectRow: ProjectRow, projectDetailRow: ProjectRow));

            static object ProjectRow(JsonElement row, string path) => row.ValueKind == JsonValueKind.Object
                ? ToolProjection.Summary(row, inlineCollections: ["/Model/MatchingRoomIds"], rowPath: path) : row;
        }, "No matching Abyss run recorded for this pilot.", cancellationToken: ct);

    internal static (object[] Rows, int Omitted) WarningSummary(AbyssWarning[] warnings, bool stress)
    {
        var cases = warnings.Select((warning, i) => (Warning: warning, Id: i + 1))
            .Where(c => stress == (c.Warning.Scenario.Plan != AbyssPlan.Fresh)).ToArray();
        // Reserve space for each failure type, then fill any remaining slots in severity order.
        var selected = cases.DistinctBy(c => c.Warning.Room.Outcome).Concat(cases).DistinctBy(c => c.Id)
            .Take(5).OrderBy(c => c.Id).ToArray();
        return (selected.Select(c =>
        {
            var r = c.Warning.Room;
            return (object)new
            {
                case_id = c.Id, room_id = r.Encounter.Room.Id, room = ToolOutput.Excerpt(r.Encounter.Room.Label ?? r.Encounter.Room.Id, 80),
                failure = r.Outcome == "timeout" ? "timer_exceeded" : r.Outcome, pocket = c.Warning.Pocket,
                pocket_elapsed_s = r.Elapsed, roll_pct = c.Warning.Scenario.Roll,
                failed_cases = c.Warning.FailedCases, tested_cases = c.Warning.TestedCases,
                run_elapsed_s = stress ? c.Warning.Scenario.Run.Elapsed : (double?)null,
                stress = c.Warning.Scenario.Plan == AbyssPlan.Fresh ? null : c.Warning.Scenario.Plan.ToString().ToLowerInvariant()
            };
        }).ToArray(), cases.Length - selected.Length);
    }

    internal static object RunTiming(IEnumerable<AbyssScenario> scenarios, AbyssWarning[] warnings)
    {
        var runs = scenarios.Where(s => s.Plan != AbyssPlan.Fresh).Select(s => s.Run).ToArray();
        return new
        {
            budget_s = AbyssSimulation.Budget,
            tested_cases = runs.Length,
            timeout_cases = runs.Count(r => r.Outcome == "timeout"),
            slowest_clear_s = runs.Where(r => r.Outcome == "cleared").Select(r => (double?)r.Elapsed).Max(),
            timeout_sequences = warnings.Select((w, i) => (Warning: w, CaseId: i + 1))
                .Where(x => x.Warning.Scenario.Plan != AbyssPlan.Fresh && x.Warning.Room.Outcome == "timeout")
                .Select(x => new
                {
                    case_id = x.CaseId, sequence = x.Warning.Scenario.Sequence.Select(e => e.Room.Id),
                    pocket = x.Warning.Pocket, timeout_cases = x.Warning.FailedCases, tested_cases = x.Warning.TestedCases
                })
        };
    }

    /// <summary>One row per checked room across its fresh-entry cases, hardest first.</summary>
    internal static object[] RoomSummary(IEnumerable<AbyssScenario> scenarios) => scenarios
        .Where(s => s.Plan == AbyssPlan.Fresh).GroupBy(s => s.Sequence[0].Room.Id).Select(g =>
        {
            var runs = g.Select(s => s.Run.Rooms[0]).ToArray();
            var cleared = runs.Where(r => r.Outcome == "cleared").ToArray();
            var room = runs[0].Encounter.Room;
            var hp = g.First().Run.Rooms[0].Entry?.Hp.Sum() ?? 0;
            return new
            {
                room_id = room.Id, room = ToolOutput.Excerpt(room.Label ?? room.Id, 60),
                cleared_cases = cleared.Length, tested_cases = runs.Length,
                incoming_hp_s = R(runs.Max(r => r.CombatDamage / Math.Max(.5, r.Combat ?? r.Elapsed))),
                clear_s = cleared.Length > 0 ? cleared.Max(r => r.Elapsed) : (double?)null,
                hp_min_pct = hp > 0 ? R(runs.Min(r => r.MinBuffer) / hp * 100) : 0,
                cap_min_pct = R(runs.Min(r => r.MinCap) * 100),
                threats = runs.SelectMany(r => r.Threats).Distinct().Order().ToArray()
            };
        }).OrderBy(r => (double)r.cleared_cases / r.tested_cases).ThenBy(r => r.hp_min_pct)
        .ThenByDescending(r => r.incoming_hp_s).Cast<object>().ToArray();

    private static object Stats(AbyssWeather weather, AbyssFit ship)
    {
        var guns = ship.Modules.Select(m => m.Weapon).OfType<AbyssWeapon>().ToArray();
        var protection = ship.Defenses(slot => ship.Module(slot)?.Assault != true);
        return new
        {
            roll_pct = weather.Roll,
            hp = Hitpoints(ship.Hp),
            resist_pct = new
            {
                shield = Resist(protection[0]), armor = Resist(protection[1]), hull = Resist(protection[2])
            },
            cap_gj = R(ship.Cap), peak_cap_recharge_gj_s = ship.CapRecharge > 0 ? R(2.5 * ship.Cap / ship.CapRecharge) : 0,
            speed_m_s = R(ship.Speed), prop_speed_m_s = R(ship.PropSpeed), signature_m = R(ship.Signature),
            prop_signature_m = R(ship.PropSignature), lock_range_km = R(ship.LockRange / 1000),
            paper_weapon_dps = R(guns.Sum(w => w.Volley.Sum() / w.Cycle)),
            paper_drone_dps = R(ship.Drones.Sum(d => d.Volley.Sum() * d.Count / d.Cycle)),
            tank_repair_hp_s = ship.Modules.Where(m => m.RepairLayer >= 0).GroupBy(m => m.RepairLayer)
                .ToDictionary(g => FitStats.Layers[g.Key].Layer, g => R(g.Sum(m => m.Repair / m.Cycle)))
        };
    }

    internal static object Warning(AbyssWarning warning)
    {
        var scenario = warning.Scenario;
        var r = warning.Room;
        var e = r.Encounter;
        var room = e.Room;
        var combatSeconds = Math.Max(.5, r.Combat ?? r.Elapsed);
        return new
        {
            room_id = room.Id, room = room.Label ?? room.Id, room.Family,
            failure = r.Outcome == "timeout" ? "timer_exceeded" : r.Outcome,
            pocket = warning.Pocket, pocket_elapsed_s = r.Elapsed, run_elapsed_s = scenario.Run.Elapsed,
            roll_pct = scenario.Roll, adverse = scenario.Policy.Adverse, entry_km = R(scenario.Policy.EntryM / 1000),
            heat = scenario.Policy.BurstHeat ? "bounded_burst" : "cold",
            targeting = scenario.Policy.DamageFirst ? "damage_first" : "ewar_priority",
            failed_cases = warning.FailedCases, tested_cases = warning.TestedCases,
            stress = scenario.Plan switch { AbyssPlan.Repeat => "repeat", AbyssPlan.Mixed => "mixed", _ => null },
            sequence = scenario.Plan == AbyssPlan.Fresh ? null : scenario.Sequence.Select(p => p.Room.Id),
            source = room.ObservationSource ?? "EVE University", source_revision = room.SourceRevision, source_table = room.SourceTable,
            observed_at = room.ObservedAt, documented_hazards = room.DocumentedHazards,
            roster = e.Members.Select(m => new
            {
                type_id = m.Npc.Id, npc = m.Npc.Name, count = m.Member.Count,
                start_hp_fraction = m.Member.Start is { } hp ? Hitpoints(hp) : null,
                nonblocking = m.Member.NonBlocking ? true : (bool?)null
            }),
            breakdown = new
            {
                entry = r.Entry is { } entry ? new { hp = Hitpoints(entry.Hp), cap_gj = R(entry.Cap),
                    booster_charges = entry.Boosters, ammo_charges = entry.Ammo, drones = entry.Drones, mode = entry.Mode } : null,
                paper_dps = R(e.Paper.Sum()), neut_ceiling_gj_s = R(e.Neut),
                first_incoming_s = r.FirstIncoming, first_cap_empty_s = r.FirstCapEmpty,
                first_missed_repair_s = r.FirstMissedRep, first_armor_gone_s = r.FirstArmorGone,
                cap_min_pct = R(r.MinCap * 100), booster_charges_used = r.Boosters,
                damage_received_hp = Hitpoints(r.DamageByLayer),
                damage_by_npc = r.DamageByNpc.Select(p => new { type_id = p.Key, hp = R(p.Value) }),
                largest_modeled_hit_hp = R(r.LargestHit), repair_delivered_hp = R(r.DeliveredRepair),
                targets_clear_s = r.Combat, gate_reached_s = r.GateReached, gate_activation_s = r.GateActivated,
                combat_incoming_hp_s = R(r.CombatDamage / combatSeconds), combat_repair_hp_s = R(r.CombatRepair / combatSeconds),
                abandoned_drones = r.AbandonedDrones > 0 ? r.AbandonedDrones : (int?)null,
                tank_repair_hp_s = R(r.RepUncapped),
                kills = r.Kills.Count, last_kill_intervals = r.Kills.Count == 0 ? null : r.Kills.TakeLast(3).Select(k => new
                    { type_id = k.TypeId, since_entry_or_previous_kill_s = k.Seconds }),
                end = new { hp = Hitpoints(r.EndHp), cap_gj = R(r.EndCap), booster_charges = r.BoosterChargesLeft,
                    drones = r.Entry?.Drones - r.AbandonedDrones,
                    mode = r.LastMode, speed_m_s = R(r.LastSpeed), signature_m = R(r.LastSignature),
                    range_km = r.LastRangeM is { } range ? R(range / 1000) : (double?)null },
                mode_switches = r.Modes.Count,
                last_mode_changes = r.Modes.Count == 0 ? null : r.Modes.TakeLast(3).Select(m => new { m.Mode, at_run_s = m.Seconds }),
                overheated_cycles = r.HeatedCycles,
                assault_activations_at_run_s = r.AssaultActivations.Count == 0 ? null : r.AssaultActivations,
                ammo_used = r.AmmoSpent,
                threats = r.Threats
            }
        };
    }

    private static double R(double x) => Math.Round(x, 2);
    private static object Hitpoints(double[] hp) => new { shield = R(hp[0]), armor = R(hp[1]), hull = R(hp[2]) };
    private static object Resist(double[] r) => new
    {
        em = R((1 - r[0]) * 100), thermal = R((1 - r[1]) * 100),
        kinetic = R((1 - r[2]) * 100), explosive = R((1 - r[3]) * 100)
    };

    internal static int ParseTier(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        var n = Array.IndexOf(Tiers, normalized);
        if (n >= 0) return n;
        if (normalized.StartsWith('t')) normalized = normalized[1..];
        if (int.TryParse(normalized, out n) && n is >= 0 and <= 6) return n;
        throw new AbyssInputException("invalid_input", "tier", allowed: Tiers);
    }

    private static string EnumOf(string value, string field, string[] allowed)
    {
        var normalized = value.Trim().ToLowerInvariant();
        return allowed.Contains(normalized) ? normalized : throw new AbyssInputException("invalid_input", field, allowed: allowed);
    }

    private static object Error(Exception ex) => ex switch
    {
        AbyssInputException input => input.Payload,
        NotLoggedInException => new { verdict = "error", code = "needs_login" },
        EsiApiException { StatusCode: 403 } => new { verdict = "error", code = "missing_scope" },
        EsiApiException or HttpRequestException => new { verdict = "error", code = "esi_unavailable", retryable = true },
        FitParser.UnknownHull => new { verdict = "error", code = "unresolved_fit_item", field = "fit" },
        IOException or InvalidDataException or JsonException => new { verdict = "error", code = "data_unavailable", retryable = true },
        ArgumentException => new { verdict = "error", code = "invalid_input", message = ex.Message },
        _ => new { verdict = "error", code = "unavailable" }
    };
}
