using System.ComponentModel;
using System.Globalization;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Fit simulation: DPS, tank, capacitor, speed and targeting from the SDE's dogma data.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class FitTools
{
    [McpServerTool(Name = "eve_fit_stats"), Description("Simulate an EFT or current fit for damage, tank, capacitor, mobility and fitting limits.")]
    public static Task<string> FitStatsTool(
        DogmaService dogmaService,
        SdeService sdeService,
        CharacterDataService me,
        [Description("EFT fit text, or 'current' for the ship being flown")] string fit,
        [Description("'mine', 'trained', or 'all5'. If omitted, use active skills with a login, or all V for EFT without a login.")] string? skills = null,
        [Description("Optional: enemy faction for EHP (e.g. 'Guristas', 'Blood Raiders') or weights 'em,th,kin,exp' like '0,0.4,0.6,0'")] string? enemy = null,
        [Description("Optional: a second EFT fit to compare against")] string? compareWith = null,
        [Description("Tactical destroyers: 'defense', 'sharpshooter' or 'propulsion'. Default: full stats in Defense plus a per-mode summary.")] string? tacticalMode = null,
        [Description("Optional: character name or ID")] string? character = null,
        [Description("Overheat every active module (damage, rep, hardener, prop bonuses while heated)")] bool overheat = false,
        [Description("Optional environment: a wormhole effect like 'Wolf-Rayet C4' or 'Pulsar C2', a J-system name (its effect is looked up), or a system effect name like 'Triglavian Invasion Strong System Effects'")] string? environment = null,
        [Description("Optional: comma-separated boosters, e.g. 'Synth Drop Booster, Standard Exile Booster'")] string? boosters = null,
        [Description("Include booster side effects (they happen by chance in game; off by default)")] bool boosterSideEffects = false,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var request = new FitAnalysisRequest(fit, skills, ParseProfile(enemy), compareWith, tacticalMode, character, overheat, environment,
                (boosters ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), boosterSideEffects);
            object Read(object result, long? pilotId = null)
            {
                var page = new ReferencePage(new { tool = "eve_fit_stats", request, pilotId, detail }, limit, cursor, ct);
                return ToolProjection.Decision(result, page, detail, preview: ["/unknown"], completeWhenSmall: true);
            }

            FitAnalysis r;
            try
            {
                r = await new FitAnalysisService(dogmaService, sdeService, me).AnalyzeAsync(request, ct);
            }
            catch (FitParser.UnknownHull ex)
            {
                return Read(new { warning = FitInput.Warning(ex.Input.Unknown, "the fit could not be simulated"), unknown = ex.Input.Unknown,
                    resolutions = FitInput.Notes(ex.Input.Resolutions) });
            }
            const string limitations = "Heat damage and fleet boosts are omitted. Reactive hardeners use settled resistances.";
            if (r.CompareWith is null)
                return Read(new { warning = FitInput.Warning(r.Fit.Unknown, "stats exclude them"),
                    unknown = r.Fit.Unknown.Count > 0 ? r.Fit.Unknown : null, skills = r.SkillNote, fit = Project(r.Fit), limitations }, r.CharacterId);
            var unknown = r.Fit.Unknown.Concat(r.CompareWith.Unknown).ToList();
            return Read(new { warning = FitInput.Warning(unknown, "stats exclude them"), unknown = unknown.Count > 0 ? unknown : null,
                skills = r.SkillNote, a = Project(r.Fit), b = Project(r.CompareWith), limitations }, r.CharacterId);
        }, cancellationToken: ct);

    /// <summary>One fit as eve_fit_stats shows it: name, unknown lines, tactical modes in brief, full stats.</summary>
    private static object Project(FitVariant v)
    {
        var unknown = v.Unknown.Count > 0 ? v.Unknown : null;
        var resolutions = FitInput.Notes(v.Resolutions);
        var options = new
        {
            overheat = v.Options.Overheat,
            environment = v.Options.Environment,
            boosters = v.Options.Boosters.Count > 0 ? v.Options.Boosters : null,
            booster_side_effects = v.Options.BoosterSideEffects,
            reactive_hardener_adaptation = v.Options.ReactiveHardenerAdaptation
        };
        if (v.Modes is null)
            return new { name = v.Name, unknown, resolutions, stats = v.Stats, options };
        return new
        {
            name = v.Name,
            unknown,
            resolutions,
            mode = v.Mode,
            modes = v.Modes.ToDictionary(m => m.Key, m => (object)new
            {
                dps = m.Value.Dps,
                weapon_range = m.Value.WeaponRange,
                ehp = m.Value.Ehp,
                speed_with_prop = m.Value.SpeedWithProp,
                align_s = m.Value.AlignSeconds,
                signature_m = m.Value.SignatureM,
                lock_range_km = m.Value.LockRangeKm
            }),
            stats = v.Stats,
            options
        };
    }

    internal static double[]? ParseProfile(string? enemy)
    {
        if (string.IsNullOrWhiteSpace(enemy)) return null;
        const string invalidWeights = "Provide four finite nonnegative weights (em,th,kin,exp) with a finite positive sum.";
        var parts = enemy.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length > 1)
        {
            var weights = new double[4];
            if (parts.Length != weights.Length) throw new ArgumentException(invalidWeights, nameof(enemy));
            for (var i = 0; i < parts.Length; i++)
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out weights[i]) ||
                    !double.IsFinite(weights[i]) || weights[i] < 0)
                    throw new ArgumentException(invalidWeights, nameof(enemy));
            var sum = weights.Sum();
            if (!double.IsFinite(sum) || sum <= 0) throw new ArgumentException(invalidWeights, nameof(enemy));
            return weights.Select(weight => weight / sum).ToArray();
        }
        var deals = AdvisorTools.DamageDealtBy(enemy.Trim());
        if (deals is null) throw new ArgumentException($"Unknown enemy '{enemy}'. Use a faction name or weights 'em,th,kin,exp'.", nameof(enemy));
        // "Kinetic > Thermal" → 60% / 40%
        var names = deals.Split('>', StringSplitOptions.TrimEntries);
        var w = new double[4];
        int Index(string n) => n.ToLowerInvariant() switch { "em" => 0, "thermal" => 1, "kinetic" => 2, _ => 3 };
        w[Index(names[0])] += names.Length > 1 ? 0.6 : 1;
        if (names.Length > 1) w[Index(names[1])] += 0.4;
        return w;
    }
}
