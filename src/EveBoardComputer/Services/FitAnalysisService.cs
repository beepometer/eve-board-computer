using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Services;

/// <summary>What to simulate: a fit (EFT text or "current"), whose skills, against what damage, in what conditions.</summary>
/// <param name="Fit">EFT text, or "current" for the ship the character is flying.</param>
/// <param name="Skills">"mine" (active levels), "trained" (what Omega gives) or "all5".</param>
/// <param name="Profile">Incoming damage weights em, thermal, kinetic, explosive (null: omni).</param>
/// <param name="Boosters">Booster type names.</param>
public sealed record FitAnalysisRequest(
    string Fit,
    string Skills = "mine",
    double[]? Profile = null,
    string? CompareWith = null,
    string? TacticalMode = null,
    string? Character = null,
    bool Overheat = false,
    string? Environment = null,
    IReadOnlyList<string>? Boosters = null,
    bool BoosterSideEffects = false);

/// <summary>A tactical destroyer mode in brief.</summary>
public sealed record ModeSummary(double Dps, string? WeaponRange, double Ehp, double SpeedWithProp, double AlignSeconds, double SignatureM, double LockRangeKm);

public sealed record FitSimulationOptions(bool Overheat, string? Environment, IReadOnlyList<string> Boosters,
    bool? BoosterSideEffects, bool ReactiveHardenerAdaptation);

/// <summary>One simulated fit; for tactical destroyers the chosen mode plus every mode in brief.</summary>
public sealed record FitVariant(string Name, List<string> Unknown, string? Mode, IReadOnlyDictionary<string, ModeSummary>? Modes, FitReport Stats, FitSimulationOptions Options)
{
    public List<FitItemResolution> Resolutions { get; init; } = [];
}

/// <summary>The fit (and the one compared with it, if any), and whose skills were used.</summary>
public sealed record FitAnalysis(string SkillNote, FitVariant Fit, FitVariant? CompareWith);

/// <summary>
/// Fit simulation through the fitting engine: shared by eve_fit_stats, the duel and mission
/// planners and the board computer's ship profile, which read the typed <see cref="FitReport"/>.
/// </summary>
public sealed class FitAnalysisService(DogmaService dogmaService, SdeService sdeService, CharacterDataService me)
{
    /// <exception cref="ArgumentException">An unreadable fit, environment, booster or mode (the pilot's mistake).</exception>
    public async Task<FitAnalysis> AnalyzeAsync(FitAnalysisRequest request, CancellationToken ct)
    {
        SdeLite sde;
        DogmaData dogma;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            sde = await sdeService.GetCurrentAsync(ct);
            try
            {
                dogma = await dogmaService.GetAsync(sde, ct);
                break;
            }
            catch (Exception ex) when (ex is SdeGenerationChangedException or FileNotFoundException
                && sdeService.ZipStamp is { } stamp && stamp != sde.Source)
            {
                // The requested export was replaced before dogma could open it. Retry with its new core.
            }
        }
        var environmentType = request.Environment is null ? (long?)null : FitParser.ResolveEnvironment(request.Environment, sde);
        var resolver = FitItemResolver.For(sde);
        var boosterInputs = (request.Boosters ?? []).Select(name => (Name: name, Item: resolver.Resolve(name)))
            .Select(x => (x.Name, Item: x.Item is { } item && dogma.TypeAttributes.GetValueOrDefault(item.Id)?.ContainsKey(1087) == true ? item : null))
            .ToList();

        // Skills
        SkillLevels? levels = null;
        List<long> implants = [];
        var mode = request.Skills.Trim().ToLowerInvariant();
        Auth.StoredCharacter? who = null;
        if (mode != "all5")
        {
            try
            {
                who = me.ResolveCharacter(request.Character);
                levels = (await SkillService.LoadSkillsAsync(me, who, ct)).Levels;
                implants = await me.GetAsync<List<long>>(who, "implants", ct) ?? [];
            }
            catch (NotLoggedInException)
            {
                mode = "all5";
            }
        }
        var skillNote = mode switch
        {
            "all5" => "all skills V",
            "trained" => $"{who?.Name}'s trained levels (as Omega)",
            _ => $"{who?.Name}'s active levels"
        };

        var profile = request.Profile;
        double[] adaptationProfile = profile ?? [1, 1, 1, 1];

        // Tactical destroyer modes are separate items: "<Hull> Defense Mode" etc. (group 1306)
        Dictionary<string, long> ModesFor(long shipTypeId)
        {
            var hull = sde.Types.GetValueOrDefault(shipTypeId)?.Name;
            return hull is null ? [] : sde.Types
                .Where(kv => kv.Value.GroupId == 1306 && kv.Value.Name.StartsWith(hull + " ") && kv.Value.Name.EndsWith(" Mode"))
                .ToDictionary(kv => kv.Value.Name[(hull.Length + 1)..^5].ToLowerInvariant(), kv => kv.Key);
        }

        FitEngine Build(FitParser.ParsedFit parsed, long? modeType)
        {
            var engine = new FitEngine(dogma, sde, parsed.ShipTypeId);
            if (modeType is { } mt) engine.SetMode(mt);
            foreach (var m in parsed.Modules)
                engine.AddModule(m.TypeId, m.Flag, request.Overheat && m.State == ModuleState.Active ? ModuleState.Overload : m.State, m.ChargeTypeId);
            if (environmentType is { } env) engine.AddSystemEffect(env);
            foreach (var id in parsed.Boosters.Concat(boosterInputs.Select(b => b.Item).OfType<FitItemResolver.Match>().Select(b => b.Id)).Distinct())
                engine.AddBooster(id, request.BoosterSideEffects);
            foreach (var d in parsed.Drones)
                engine.AddDrone(d.TypeId, d.Quantity);
            foreach (var skill in sde.Skills.Keys.Where(s => sde.Types.GetValueOrDefault(s)?.Published == true))
            {
                var lvl = mode switch
                {
                    "all5" => 5,
                    "trained" => levels?.Trained.GetValueOrDefault(skill) ?? 0,
                    _ => levels?.Active.GetValueOrDefault(skill) ?? 0
                };
                engine.AddSkill(skill, lvl);
            }
            foreach (var i in parsed.Implants.Count > 0 ? parsed.Implants.Distinct() : implants)
                engine.AddImplant(i);
            engine.Wire();
            // Reactive Armor Hardeners settle to the incoming damage (uniform when no enemy is given, like Pyfa)
            engine.AdaptReactiveHardeners(adaptationProfile);
            return engine;
        }

        async Task<FitVariant> Run(string eft)
        {
            var parsed = eft.Trim().Equals("current", StringComparison.OrdinalIgnoreCase)
                ? await FitParser.CurrentShipAsync(me, who ?? me.ResolveCharacter(request.Character), sde, ct)
                : FitParser.Parse(eft, sde, dogma);
            var unknown = parsed.Unknown.Concat(boosterInputs.Where(b => b.Item is null).Select(b => b.Name)).ToList();
            var resolutions = parsed.Resolutions.Concat(boosterInputs.Select(b => b.Item?.Describe(b.Name)).OfType<FitItemResolution>()).ToList();
            FitVariant Report(long? modeType, string? modeName, IReadOnlyDictionary<string, ModeSummary>? otherModes)
            {
                var engine = Build(parsed, modeType);
                var options = new FitSimulationOptions(engine.Modules.Any(m => m.State == ModuleState.Overload),
                    request.Environment, engine.Boosters.Select(b => sde.TypeName(b.TypeId)).ToList(), engine.Boosters.Count > 0 ? request.BoosterSideEffects : null,
                    adaptationProfile.Sum() > 0 && engine.Modules.Any(m => m.State >= ModuleState.Active && engine.HasEffect(m, "adaptiveArmorHardener")));
                return new FitVariant(parsed.Name, unknown, modeName, otherModes, FitStats.Compute(engine, profile), options) { Resolutions = resolutions };
            }

            var modes = ModesFor(parsed.ShipTypeId);
            if (modes.Count == 0)
                return Report(null, null, null);

            var chosen = request.TacticalMode?.Trim().ToLowerInvariant() ?? "defense";
            if (!modes.TryGetValue(chosen, out var chosenType))
                throw new ArgumentException($"mode must be one of: {string.Join(", ", modes.Keys)}.");
            var summary = modes.OrderBy(m => m.Key).ToDictionary(m => m.Key, m =>
            {
                var s = FitStats.Compute(Build(parsed, m.Value), profile);
                return new ModeSummary(s.Damage.Dps, s.Damage.Weapons.Select(w => w.Range).FirstOrDefault(), s.Tank.Ehp,
                    s.Navigation.Speed(), s.Navigation.AlignTimeSeconds, s.Navigation.SignatureM, s.Targeting.LockRangeKm);
            });
            return Report(chosenType, chosen, summary);
        }

        var a = await Run(request.Fit);
        var b = request.CompareWith is null ? null : await Run(request.CompareWith);
        return new FitAnalysis(skillNote, a, b);
    }

    /// <summary>The ship being flown with the character's active skills (and implants).</summary>
    public async Task<FitVariant> CurrentShipAsync(string? character, double[]? profile, CancellationToken ct)
        => (await AnalyzeAsync(new FitAnalysisRequest("current", "mine", profile, Character: character), ct)).Fit;
}
