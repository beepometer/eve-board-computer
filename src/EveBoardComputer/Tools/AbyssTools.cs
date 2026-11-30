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
    private const string Policy = "tactical_engagement_v3";
    private static readonly string[] Tiers = AbyssData.Tiers;
    private static readonly string[] Sizes = AbyssTrace.All.Select(t => t.Name).ToArray();
    private static readonly string[] ReplacementModules =
        ["Small Compact Pb-Acid Cap Battery", "Small Cap Battery II", "Medium Cap Battery II", "Cap Recharger II",
         "Small Armor Repairer II", "Small Ancillary Armor Repairer", "Medium Armor Repairer II",
         "Small Shield Booster II", "Medium Shield Booster II", "Multispectrum Coating II",
         "Multispectrum Energized Membrane II", "Multispectrum Shield Hardener II"];
    private static readonly string[] Crystals = ["Multifrequency S", "Standard S", "Radio S", "Scorch S", "Conflagration S", "Aurora S", "Gleam S"];

    [McpServerTool(Name = "eve_abyss_check"), Description("Assess a solo Abyssal fit against documented rooms and a 1200-second three-room budget. Names the first supported hazard or limiting room. A pass requires a one-sided 95% loss bound from the pilot’s matching recorded solo runs.")]
    public static Task<string> Check(
        DogmaService dogmaService, SdeService sdeService, CharacterDataService me, MarketService market, EveLogService logs,
        [Description("EFT fit including loaded charges and spare cargo, or 'current'")] string fit,
        [Description("Tier 0–6 or tier name (e.g. agitated)")] JsonElement tier,
        [Description("dark, electrical, exotic, firestorm, or gamma")] string weather,
        [Description("frigate, destroyer, or cruiser")] string filament_size,
        [Description("mine, trained, or all5 for an explicit EFT fit")] string skills = "mine",
        [Description("Optional logged-in character ID or name")] string? character = null,
        [Description("Initial tactical destroyer mode: defense, sharpshooter, or propulsion")] string? tactical_mode = null,
        [Description("Additional pilot fits")] string[]? fleet = null,
        [Description("Spare cargo overrides by type ID, excluding loaded quantities")] Dictionary<long, int>? supplies = null,
        string hub = "jita",
        [Description("limiting or all")] string detail = "limiting",
        [Description("Optional prediction ID, local gamelog, listener, UTC entry/exit, gate times and sampled HP")] AbyssReviewInput? review = null,
        [Description("Maximum acceptable loss or timeout percentage for a personal-history pass, default 5")] double loss_limit_pct = 5,
        AbyssHistory? history = null, AbyssTelemetry? telemetry = null,
        CancellationToken ct = default) => ToolRunner.RunAsync<object>(async () =>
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
        var selection = EnumOf(detail, "detail", ["limiting", "all"]);
        var mode = tactical_mode is null ? null : EnumOf(tactical_mode, "tactical_mode", ["defense", "sharpshooter", "propulsion"]);
        var station = TradeHubs.Resolve(hub);
        if (!double.IsFinite(loss_limit_pct) || loss_limit_pct is <= 0 or >= 100)
            throw new AbyssInputException("invalid_input", "loss_limit_pct");
        if (string.IsNullOrWhiteSpace(fit)) throw new AbyssInputException("invalid_input", "fit");
        var current = fit.Trim().Equals("current", StringComparison.OrdinalIgnoreCase);
        if (current && skillMode == "all5") throw new AbyssInputException("invalid_input", "skills", allowed: new[] { "mine", "trained" });
        if (fleet?.Length >= trace.MaxShips)
            throw new AbyssInputException("invalid_input", "fleet");
        if (supplies?.Any(kv => kv.Key <= 0 || kv.Value < 0) == true)
            throw new AbyssInputException("invalid_input", "supplies");

        if (!File.Exists(sdeService.ZipPath)) throw new FileNotFoundException("Install CCP static data.");
        var analyzer = new FitAnalysisService(dogmaService, sdeService, me);
        var prepare = await analyzer.PrepareAsync(new(fit, skillMode, [0, 0, 0, 0], TacticalMode: mode, Character: character),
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
        var pack = AbyssRoomPack.Current;
        var matching = sde.Build == pack.SdeBuild;
        var scope = fleet is { Length: > 0 } ? "fleet_unassessed" : matching ? null : "sde_generation";
        var observed = telemetry is not null && scope is null
            ? await telemetry.LookupAsync(n, w, size, sde, ct) : null;
        var extra = new List<AbyssRoom>();
        var seen = pack.Rooms.Where(r => r.Tier == n).Select(r => Signature(r.Members)).ToHashSet();
        if (observed is not null)
        {
            foreach (var run in observed.Runs)
            {
                foreach (var room in run.Rooms)
                {
                    if (!seen.Add(Signature(room.Members))) continue;
                    var families = room.Members.Select(m => AbyssData.Family(sde.TypeName(m.TypeId))).Distinct().ToArray();
                    extra.Add(new(room.Id, n, families.Length == 1 ? families[0] : "mixed", -1,
                        room.Members, Label: Label(room.Members), ObservationSource: room.Source, ObservedAt: room.CapturedAt,
                        ObservedRoll: run.Roll));
                }
            }
            if (n == 0 && observed.EliteDramiel && seen.Add(Signature([new(56347, 1)])))
                extra.Add(new("t0-angels-elite-dramiel-observed", 0, "angels", -1, [new(56347, 1)],
                    Label: sde.TypeName(56347), ObservationSource: "QSNA / " + AbyssTelemetry.Credit));
        }

        string Label(IEnumerable<AbyssMember> members) => string.Join(", ", members
            .OrderByDescending(m => m.Count).Take(3)
            .Select(m => m.Count == 1 ? sde.TypeName(m.TypeId) : $"{m.Count}× {sde.TypeName(m.TypeId)}"));
        static string Signature(IEnumerable<AbyssMember> members) => string.Join(",", members.GroupBy(m => m.TypeId)
            .OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Sum(m => m.Count)}"));

        long? pilot = context.CharacterId ?? (character is null ? history?.FollowedPilot() : null);
        if (pilot is null && history is not null && me is not null)
        {
            try { pilot = me.ResolveCharacter(character).CharacterId; }
            catch (NotLoggedInException) { }
        }
        var personalRuns = pilot is { } characterId && history is not null ? history.Runs(characterId) : [];
        var loadout = AbyssLoadout.Capture(context, engine, size, supplies);

        var encounterCache = new Dictionary<int, (AbyssWeather Weather, AbyssEncounter[] Encounters)[]>();

        (AbyssWeather Weather, AbyssEncounter[] Encounters)[] Encounters(int t)
        {
            if (encounterCache.TryGetValue(t, out var cached)) return cached;
            var cases = AbyssWeather.Rolls(t).Select(roll =>
            {
                var model = AbyssWeather.Resolve(w, t, roll, sde, dogma, zip);
                var npcs = new Dictionary<long, AbyssNpc>();
                var rooms = pack.Rooms.Where(r => r.Tier == t).Concat(t == n
                    ? extra.Where(room => room.ObservedRoll is null || room.ObservedRoll == roll) : []);
                var encounters = rooms.Select(r => new AbyssEncounter(r.Label is null ? r with { Label = Label(r.Members) } : r,
                    r.Members.Select(member =>
                    {
                        if (!npcs.TryGetValue(member.TypeId, out var npc))
                            npcs[member.TypeId] = npc = AbyssNpc.Read(member.TypeId, sde, dogma, model);
                        return (npc, member.InWeather(w));
                    }).ToArray())).ToArray();
                return (model, encounters);
            }).ToArray();
            return encounterCache[t] = cases;
        }

        AbyssTier RunTier(int t, FitEngine candidate, FitParser.ParsedFit input)
        {
            if (!pack.Rooms.Any(r => r.Tier == t)) return AbyssAssessment.OutOfScope(t, "room_coverage");
            if (scope is not null) return AbyssAssessment.OutOfScope(t, scope);
            return AbyssAssessment.Assess(t, pack, Encounters(t).Select(@case =>
                (@case.Weather, AbyssFit.Project(context, candidate, input, @case.Weather, supplies), @case.Encounters)), ct);
        }

        var all = Enumerable.Range(0, 7).Select(t => RunTier(t, engine, parsed)).ToArray();
        var selected = all[n];
        var next = all[Math.Min(n + 1, 6)];
        var candidates = new List<AbyssUpgrade.Candidate>();
        if (n < 6 && selected.Scenarios.Length > 0 && next.Scenarios.Length > 0 &&
            (selected.Verdict != "unknown" && next.Verdict != "unknown" ||
                n == 1 && parsed.ShipTypeId == 34317 && w == "firestorm"))
        {
            var guns = engine.Modules.Where(m => m.GroupId == 53 && m.State >= ModuleState.Active).ToArray();
            foreach (var crystal in Crystals)
            {
                if (guns.Length == 0 || !sde.TypeByName.TryGetValue(crystal, out var id) || guns.All(m => m.Charge?.TypeId == id)) continue;
                var charge = engine.Make(id, ItemKind.Charge);
                if (guns.Any(m => !AbyssFit.Compatible(engine, m, charge))) continue;
                var affected = guns.Where(m => m.Charge?.TypeId != id).Select(m => m.Flag).ToHashSet();
                var edit = parsed with { Modules = parsed.Modules.Select(m => affected.Contains(m.Flag)
                    ? m with { ChargeTypeId = id, LoadedQuantity = 1 } : m).ToList() };
                var owned = supplies?.TryGetValue(id, out var spare) == true ? spare : edit.Cargo.GetValueOrDefault(id);
                var buy = Math.Max(0, affected.Count - owned);
                // Loading the rack consumes the owned spare stacks before a rerun.
                var candidateSupplies = new Dictionary<long, int>(supplies ?? []) { [id] = (int)Math.Min(int.MaxValue, Math.Max(0, owned - affected.Count)) };
                Compare(crystal, id, buy, edit, context.BuildChosen(edit), candidateSupplies);
            }
            if (selected.Verdict != "unknown" && next.Verdict != "unknown")
            {
                foreach (var replacement in ReplacementModules)
                {
                    if (!sde.TypeByName.TryGetValue(replacement, out var id) || FitParser.SlotOf(dogma, id) is not { } slot)
                        continue;
                    foreach (var module in parsed.Modules.Where(m => m.TypeId != id && m.Flag.StartsWith(slot, StringComparison.Ordinal)
                        && m.ChargeTypeId is null && engine.Modules.Any(e => e.Flag == m.Flag &&
                            (e.GroupId is 40 or 61 or 62 or 77 or 98 or 326 or 1199))))
                    {
                        var edit = parsed with
                        {
                            Modules = parsed.Modules.Select(m => m == module ? m with { TypeId = id } : m).ToList()
                        };
                        Compare($"{replacement} in {module.Flag}", id, 1, edit, context.BuildChosen(edit), supplies);
                    }
                }
            }
        }

        void Compare(string change, long id, long buy, FitParser.ParsedFit edit, FitEngine model,
            IReadOnlyDictionary<long, int>? candidateSupplies)
        {
            try { AbyssFit.Validate(context, model, edit, candidateSupplies); }
            catch (AbyssInputException) { return; }
            AbyssTier Rerun(int t) => AbyssAssessment.Assess(t, pack, Encounters(t).Select(c =>
                (c.Weather, AbyssFit.Project(context, model, edit, c.Weather, candidateSupplies), c.Encounters)), ct);
            candidates.Add(new(change, id, buy, Rerun(n), Rerun(n + 1)));
        }

        var prices = new Dictionary<(long TypeId, long Quantity), AbyssUpgrade.Price>();
        if (selected.Verdict != "unknown" && next.Verdict is not ("unknown" or "pass"))
        {
            var quoted = candidates.Where(c => c.Quantity > 0 && c.Before.Verdict == "pass" && c.After.Verdict == "pass").ToArray();
            var quotes = await MarketQuotes.QuoteAsync(market, station, quoted.Select(c => c.TypeId), ct);
            foreach (var c in quoted)
                if (quotes[c.TypeId] is { } quote && quote.Fresh() && quote.BuyNow(c.Quantity) is { } fill
                    && fill.Quantity == c.Quantity && fill.Total > 0)
                    prices[(c.TypeId, c.Quantity)] = new(fill.Total, quote.ObservedAt!.Value);
        }

        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            parsed.ShipTypeId, parsed.Modules, parsed.Drones, cargo = parsed.Cargo.OrderBy(x => x.Key).ToArray(),
            skills = engine.Skills.Select(s => new { s.TypeId, level = engine.Get(s, 280) }).OrderBy(s => s.TypeId).ToArray(),
            implants = engine.Implants.Select(i => i.TypeId).Order().ToArray(), parsed.Boosters,
            context.Mode, context.SkillSource, tier = n, weather = w, size, sde.Build, pack.ContentHash, observed_rooms = extra.Select(r => new { r.Id, r.ObservedRoll }).ToArray(),
            supplies = supplies?.OrderBy(s => s.Key).ToArray(), fleet, policy = Policy
        })))[..24].ToLowerInvariant();

        var personal = all.ToDictionary(t => t.Tier, t =>
            AbyssHistory.Summarize(personalRuns, t.Tier, w, loadout, AbyssData.Family));
        var decisions = all.ToDictionary(t => t.Tier, t =>
            AbyssDecision.For(t, personal[t.Tier], loss_limit_pct / 100));
        var decision = decisions[n];
        object Coverage(int t)
        {
            var known = pack.Rooms.Where(r => r.Tier == t).Select(r => (r.Family, r.Table)).Distinct().ToArray();
            var total = known.Concat(pack.Pending.Where(g => g.Tier == t).Select(g => (g.Family, g.Table))).Distinct().Count();
            return new { known_room_types = known.Length, total_listed = total,
                observed_extra_rosters = t == n ? extra.Count : 0 };
        }

        static double? Percent(double? p) => p is { } value ? Math.Round(value * 100, 2) : null;
        static object Witness(AbyssDecision d) => new
        {
            basis = d.Basis, room = d.Room, failure = d.Failure, at_s = d.Seconds, margin_s = d.Margin,
            pocket = d.Pocket, roll_pct = d.Roll, scenario = d.Scenario, adverse = d.Adverse,
            cap_empty_in_room_s = d.CapEmpty, armor_gone_in_room_s = d.ArmorGone, source = d.Source
        };
        var listed = selection == "all" ? selected.Scenarios : selected.Scenarios
            .GroupBy(s => s.Run.Rooms[0].Encounter.Room.Id).Select(g => g.OrderByDescending(s => s.Severity)
                .ThenByDescending(s => s.RankTime).First())
            .OrderByDescending(s => s.Run.Rooms[0].Encounter.Neut).Take(1);
        var alternative = candidates.Where(c => c.After.Limiting is not null).OrderBy(c => c.After.Limiting!.Severity)
            .ThenBy(c => c.After.Limiting!.Severity == 3 ? -c.After.Limiting.Run.Elapsed : c.After.Limiting.Run.Elapsed).FirstOrDefault();
        var local = personal[n];
        var killEvidence = history?.Losses(size, parsed.ShipTypeId);
        return new
        {
            verdict = decision.Verdict, tier = n, weather = w, hull = engine.Ship.Name,
            limiting = Witness(decision),
            coverage = Coverage(n),
            your_runs = local.Runs,
            loss_bound = new
            {
                n = local.Comparable, losses_or_timeouts = local.Losses, unfinished = local.Unfinished,
                uncertain_setup = local.UncertainSetup == 0 ? (int?)null : local.UncertainSetup,
                upper_95_pct = Percent(local.Upper95), limit_pct = loss_limit_pct, method = "one_sided_exact_fixed_sample"
            },
            tier_verdicts = all.ToDictionary(t => t.Tier, t => new
            {
                verdict = decisions[t.Tier].Verdict,
                room = decisions[t.Tier].Room, failure = decisions[t.Tier].Failure,
                at_s = decisions[t.Tier].Seconds, margin_s = decisions[t.Tier].Margin,
                coverage = Coverage(t.Tier), your_runs = personal[t.Tier].Runs,
                n = personal[t.Tier].Comparable, upper_95_pct = Percent(personal[t.Tier].Upper95)
            }),
            personal_rooms = local.ReachedRooms == 0 ? null : new
            {
                reached = local.ReachedRooms, identified = local.IdentifiedRooms, first_rooms = local.FirstRooms,
                first_room_labels = local.FirstRoomTypes, scope = "observed_names_only"
            },
            lethal_evidence = killEvidence is { Count: > 0 } ? killEvidence.Take(selection == "all" ? 8 : 3).Select(k => new
            {
                hull = sde.TypeName(k.Hull), npc_attackers = k.Npcs.Select(sde.TypeName), source = k.Source, at = k.At.Date
            }) : null,
            telemetry = observed is null ? null : new
            {
                source = AbyssTelemetry.Credit, url = AbyssTelemetry.Url, status = observed.Status, fetched_at = observed.FetchedAt,
                public_runs = observed.Runs.Length, qsna = observed.EliteDramiel ? AbyssTelemetry.QsnaUrl : null
            },
            spawns = listed.Select(s => Spawn(s, selection == "all")),
            upgrade = AbyssUpgrade.Choose(n, selected, next, candidates, prices, hub, candidates.Count),
            crystal_trial = alternative is null ? null : new { crystal = alternative.Change, tier = next.Tier,
                covered_verdict = alternative.After.CoveredVerdict, seconds = alternative.After.Limiting?.Run.Elapsed },
            filament_size = size, filament_count = trace.Filaments, max_ships = trace.MaxShips,
            fleet_required = trace.RequiresFleet, filament_type_id = scope is null ? Encounters(n)[0].Weather.FilamentTypeId : (long?)null,
            skills = skillMode, mode = context.Mode,
            mode_policy = context.Modes.Count > 0 ? "adaptive_10s" : null, prediction_id = fingerprint,
            data = selection == "all" ? new { sde = sde.Build, rooms_rev = pack.Revision, rooms_hash = pack.ContentHash[..12] } : null,
            pending = selection == "all" ? selected.Pending.Select(p => new { name = p.Name, family = p.Family,
                table = p.Table, reason = p.Reason, note = p.Note, conditional_variants = p.ConditionalVariants }) : null,
            gaps = selection == "all" ? selected.Gaps : null,
            resolutions = FitInput.Notes(context.Resolutions),
            review = review is null ? null : AbyssReview.Compare(logs, fingerprint, review, selected, context.Listener)
        };
    }, errorPayload: Error);

    private static object Spawn(AbyssScenario scenario, bool detailed)
    {
        var r = scenario.Run.Rooms[0];
        var e = r.Encounter;
        double R(double x) => Math.Round(x, 2);
        var seconds = Math.Max(.5, r.Elapsed);
        return new
        {
            id = e.Room.Id, family = e.Room.Family, outcome = r.Outcome, source_revision = e.Room.SourceRevision,
            source = e.Room.ObservationSource, observed_at = detailed ? e.Room.ObservedAt : null,
            source_table = detailed ? e.Room.SourceTable : null, documented_hazards = detailed ? e.Room.DocumentedHazards : null,
            mixed_stress = scenario.Mixed ? true : (bool?)null, stress_verdict = scenario.Run.Verdict, stress_outcome = scenario.Run.Outcome, roll_pct = scenario.Roll,
            adverse = scenario.Run.Adverse, members = e.Members.Select(m => new long[] { m.Member.TypeId, m.Member.Count }),
            paper_dps = e.Paper.Select(R), paper_total_dps = R(e.Paper.Sum()), neut_ceiling_gj_s = R(e.Neut),
            layer = r.Layer, layer_applied_hp_s = r.Incoming.Select(x => R(x / seconds)), incoming_hp_s = R(r.DamageReceived / seconds),
            rep_uncapped_hp_s = R(r.RepUncapped), rep_delivered_hp_s = R(r.DeliveredRepair / seconds), cap_min_pct = R(r.MinCap * 100),
            first_missed_rep_s = r.FirstMissedRep, booster_charges_used = r.Boosters, booster_charges_left = r.BoosterChargesLeft,
            applied_out_hp_s = R(r.AppliedDamage / seconds), combat_s = r.Combat, exit_s = r.Outcome == "cleared" ? r.Elapsed : (double?)null,
            range_km = new[] { R(r.RangeLowM / 1000), R(r.RangeHighM / 1000) }, threats = r.Threats,
            mode_switches = r.Modes.Count, overheated_cycles = r.HeatedCycles,
            mode_changes = detailed ? r.Modes : null,
            target_ttk_s = detailed ? r.Kills.Select(k => new { type_id = k.TypeId, ttk_s = k.Seconds }) : null,
            carry = detailed ? scenario.Run.Rooms.Select(room => new { hp = room.EndHp.Select(R), cap_gj = R(room.EndCap),
                ammo_used = room.AmmoSpent, depleted_charge_types = room.DryCharges, boosters_left = room.BoosterChargesLeft, elapsed_s = room.Elapsed }) : null
        };
    }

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
