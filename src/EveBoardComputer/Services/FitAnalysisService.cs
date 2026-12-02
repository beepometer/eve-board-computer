using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>What to simulate: a fit (EFT text or "current"), whose skills, against what damage, in what conditions.</summary>
/// <param name="Fit">EFT text, or "current" for the ship the character is flying.</param>
/// <param name="Skills">"mine" (active levels), "trained" (what Omega gives) or "all5".</param>
/// <param name="Profile">Incoming damage weights em, thermal, kinetic, explosive (null: omni).</param>
/// <param name="Boosters">Booster type names.</param>
public sealed record FitAnalysisRequest(
    string Fit,
    string? Skills = null,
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
public sealed record FitAnalysis(string SkillNote, FitVariant Fit, FitVariant? CompareWith)
{
    internal long? CharacterId { get; init; }
}

/// <summary>
/// Fit simulation through the fitting engine: shared by eve_fit_stats, the duel and mission
/// planners and the board computer's ship profile, which read the typed <see cref="FitReport"/>.
/// </summary>
public sealed class FitAnalysisService(DogmaService dogmaService, SdeService sdeService, CharacterDataService me)
{
    internal sealed record PreparedFit(SdeLite Sde, DogmaData Dogma, FitParser.ParsedFit Fit,
        string SkillSource, string SkillNote, IReadOnlyDictionary<string, long> Modes,
        string? Mode, Func<FitParser.ParsedFit, long?, double[]?, FitEngine> BuildWithProfile,
        List<string> Unknown, List<FitItemResolution> Resolutions, string? Listener = null, long? CharacterId = null)
    {
        public FitEngine Build(FitParser.ParsedFit fit, long? mode) => BuildWithProfile(fit, mode, null);
        public FitEngine BuildChosen(FitParser.ParsedFit fit, double[]? profile = null)
            => BuildWithProfile(fit, Mode is null ? null : Modes[Mode], profile);
    }

    /// <exception cref="ArgumentException">An unreadable fit, environment, booster or mode (the pilot's mistake).</exception>
    public async Task<FitAnalysis> AnalyzeAsync(FitAnalysisRequest request, CancellationToken ct)
    {
        var prepare = await PrepareAsync(request, requireLogin: false, ct);
        FitVariant Report(PreparedFit prepared)
        {
            var engine = prepared.BuildChosen(prepared.Fit);
            var options = new FitSimulationOptions(engine.Modules.Any(m => m.State == ModuleState.Overload),
                request.Environment, engine.Boosters.Select(b => prepared.Sde.TypeName(b.TypeId)).ToList(),
                engine.Boosters.Count > 0 ? request.BoosterSideEffects : null,
                (request.Profile?.Sum() ?? 4) > 0 && engine.Modules.Any(m =>
                    m.State >= ModuleState.Active && engine.HasEffect(m, "adaptiveArmorHardener")));
            var summaries = prepared.Modes.Count == 0 ? null : prepared.Modes.OrderBy(m => m.Key).ToDictionary(m => m.Key, m =>
            {
                var s = FitStats.Compute(prepared.Build(prepared.Fit, m.Value), request.Profile);
                return new ModeSummary(s.Damage.Dps, s.Damage.Weapons.Select(w => w.Range).FirstOrDefault(), s.Tank.Ehp,
                    s.Navigation.Speed(), s.Navigation.AlignTimeSeconds, s.Navigation.SignatureM, s.Targeting.LockRangeKm);
            });
            return new FitVariant(prepared.Fit.Name, prepared.Unknown, prepared.Mode, summaries,
                FitStats.Compute(engine, request.Profile), options) { Resolutions = prepared.Resolutions };
        }
        var first = await prepare(request.Fit);
        return new FitAnalysis(first.SkillNote, Report(first),
            request.CompareWith is { } other ? Report(await prepare(other)) : null) { CharacterId = first.CharacterId };
    }

    internal async Task<Func<string, Task<PreparedFit>>> PrepareAsync(FitAnalysisRequest request, bool requireLogin,
        CancellationToken ct)
    {
        var mode = ResolveSkillMode(request, requireLogin, () => me.Characters.Count == 0);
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
        Auth.StoredCharacter? who = null;
        if (mode != "all5")
        {
            who = me.ResolveCharacter(request.Character);
            levels = (await SkillService.LoadSkillsAsync(me, who, ct)).Levels;
            implants = await me.GetAsync<List<long>>(who, "implants", ct) ?? [];
        }
        var skillNote = mode switch
        {
            "all5" => "all skills V",
            "trained" => $"{who?.Name}'s trained levels (as Omega)",
            _ => $"{who?.Name}'s active levels"
        };

        var profile = request.Profile;
        double[] adaptationProfile = profile ?? [1, 1, 1, 1];

        int SkillLevel(long skill) => mode switch
        {
            "all5" => 5,
            "trained" => levels?.Trained.GetValueOrDefault(skill) ?? 0,
            _ => levels?.Active.GetValueOrDefault(skill) ?? 0
        };

        FitEngine Build(FitParser.ParsedFit parsed, long? modeType, double[]? incoming)
            => BuildEngine(sde, dogma, parsed, modeType, SkillLevel,
                parsed.Implants.Count > 0 ? parsed.Implants.Distinct() : implants,
                parsed.Boosters.Concat(boosterInputs.Select(b => b.Item).OfType<FitItemResolver.Match>().Select(b => b.Id)).Distinct(),
                incoming ?? adaptationProfile, request.Overheat, environmentType, request.BoosterSideEffects);

        return async eft =>
        {
            var parsed = eft.Trim().Equals("current", StringComparison.OrdinalIgnoreCase)
                ? await FitParser.CurrentShipAsync(me, who ?? me.ResolveCharacter(request.Character), sde, ct)
                : FitParser.Parse(eft, sde, dogma);
            var unknown = parsed.Unknown.Concat(boosterInputs.Where(b => b.Item is null).Select(b => b.Name)).ToList();
            var resolutions = parsed.Resolutions.Concat(boosterInputs.Select(b => b.Item?.Describe(b.Name)).OfType<FitItemResolution>()).ToList();
            var modes = TacticalModes(sde, parsed.ShipTypeId);
            var chosen = modes.Count == 0 ? null : request.TacticalMode?.Trim().ToLowerInvariant() ?? "defense";
            if (chosen is not null && !modes.ContainsKey(chosen))
                throw new ArgumentException($"mode must be one of: {string.Join(", ", modes.Keys)}.");
            return new PreparedFit(sde, dogma, parsed, mode, skillNote, modes, chosen, Build, unknown, resolutions, who?.Name, who?.CharacterId);
        };
    }

    internal static Dictionary<string, long> TacticalModes(SdeLite sde, long shipTypeId)
    {
        var hull = sde.Types.GetValueOrDefault(shipTypeId)?.Name;
        return hull is null ? [] : sde.Types
            .Where(kv => kv.Value.GroupId == 1306 && kv.Value.Name.StartsWith(hull + " ") && kv.Value.Name.EndsWith(" Mode"))
            .ToDictionary(kv => kv.Value.Name[(hull.Length + 1)..^5].ToLowerInvariant(), kv => kv.Key);
    }

    internal static FitEngine BuildEngine(SdeLite sde, DogmaData dogma, FitParser.ParsedFit parsed, long? modeType,
        Func<long, int> skillLevel, IEnumerable<long> implants, IEnumerable<long> boosters, double[] adaptationProfile,
        bool overheat = false, long? environment = null, bool boosterSideEffects = false)
    {
        var engine = new FitEngine(dogma, sde, parsed.ShipTypeId);
        if (modeType is { } mode) engine.SetMode(mode);
        foreach (var m in parsed.Modules)
            engine.AddModule(m.TypeId, m.Flag, overheat && m.State == ModuleState.Active ? ModuleState.Overload : m.State, m.ChargeTypeId);
        if (environment is { } env) engine.AddSystemEffect(env);
        foreach (var id in boosters) engine.AddBooster(id, boosterSideEffects);
        foreach (var d in parsed.Drones) engine.AddDrone(d.TypeId, d.Quantity);
        foreach (var skill in sde.Skills.Keys.Where(s => sde.Types.GetValueOrDefault(s)?.Published == true))
            engine.AddSkill(skill, skillLevel(skill));
        foreach (var implant in implants) engine.AddImplant(implant);
        engine.Wire();
        engine.AdaptReactiveHardeners(adaptationProfile);
        return engine;
    }

    internal static string ResolveSkillMode(FitAnalysisRequest request, bool requireLogin, Func<bool> noLogins)
    {
        var mode = request.Skills?.Trim().ToLowerInvariant();
        if (mode is not (null or "mine" or "trained" or "all5"))
            throw new ArgumentException("Use mine, trained, or all5.", "skills");
        return mode ?? (!requireLogin && request.Character is null
            && !request.Fit.Trim().Equals("current", StringComparison.OrdinalIgnoreCase)
            && request.CompareWith?.Trim().Equals("current", StringComparison.OrdinalIgnoreCase) != true
            && noLogins() ? "all5" : "mine");
    }

    /// <summary>The ship being flown with the character's active skills (and implants).</summary>
    public async Task<FitVariant> CurrentShipAsync(string? character, double[]? profile, CancellationToken ct)
        => (await AnalyzeAsync(new FitAnalysisRequest("current", "mine", profile, Character: character), ct)).Fit;
}
