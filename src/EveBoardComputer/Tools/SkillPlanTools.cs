using System.ComponentModel;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class SkillPlanTools
{
    private const string Character = "character";
    private const string FreshAlpha = "fresh_alpha";
    private const string FreshOmega = "fresh_omega";
    private const string SkillScope = "esi-skills.read_skills.v1";
    private static readonly TrainingAttributes DefaultAttributes = new(19, 20, 20, 20, 20);
    private static readonly TrainingAttributes NoImplants = new(0, 0, 0, 0, 0);

    [McpServerTool(Name = "eve_skill_plan"), Description("Training estimate and prerequisite order for ships, modules, drones and skill levels. For a new or hypothetical pilot, explicitly use baseline fresh_alpha or fresh_omega, even if a character is logged in. Use exact in-game names, e.g. 'Paladin, Mega Pulse Laser II' or 'Drones IV'. Returns an Omega ETA and an Alpha ETA when the whole plan fits free Alpha training.")]
    public static Task<string> SkillPlan(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Comma-separated exact type names or IDs. Append a level to a skill name, e.g. 'Drones IV'. Unspecified skill levels default to V.")] string targets,
        [Description("'character', 'fresh_alpha', or 'fresh_omega'. Defaults to character with a login, fresh_omega without one.")] string? baseline = null,
        [Description("Logged-in character name or ID for the character baseline. Required when several are logged in.")] string? character = null,
        [Description("Fresh pilot's starting empire: Amarr (default), Caldari, Gallente, or Minmatar.")] string? empire = null,
        [Description("Fresh pilot's unimplanted attributes. Supply all five, 17–27 each, totaling 99. Defaults to 19 Charisma and 20 in the other four.")] TrainingAttributes? attributes = null,
        [Description("Fresh pilot's assumed active implant bonuses per attribute, 0–5 each. Defaults to zero. The estimate assumes these bonuses throughout training.")] TrainingAttributes? implants = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var names = targets?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
            if (names.Length == 0)
                throw new ToolUserException("Enter at least one ship, module, drone, or skill.");

            baseline = baseline?.Trim().ToLowerInvariant() ??
                (character is not null || me.Characters.Count > 0 ? Character : FreshOmega);
            if (baseline is not (Character or FreshAlpha or FreshOmega))
                throw new ToolUserException("Choose baseline character, fresh_alpha, or fresh_omega.");
            if (baseline == Character && (empire is not null || attributes is not null || implants is not null))
                throw new ToolUserException("Choose fresh_alpha or fresh_omega to set empire, attributes, or implants.");
            if (baseline != Character && character is not null)
                throw new ToolUserException("Remove character when using a fresh baseline.");

            SdeLite sde;
            try { sde = await sdeService.GetAsync(ct); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException || SdeService.IsInvalidArchive(ex))
            {
                throw new ToolUserException($"Skill plan needs readable CCP static data. {ex.Message}", ex);
            }

            var planner = new SkillPlanner(sde);
            var needed = new Dictionary<long, int>();
            var requirements = new List<(string Name, Dictionary<long, int> Skills)>();
            foreach (var raw in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (SkillTarget.Resolve(sde, raw, fuzzy: false) is not { } target || !sde.Types[target.Id].Published)
                    throw new NotFoundException("skill plan target", raw, SdeNames.Suggest(sde.TypeByName.Keys, raw));

                var req = planner.RequiredSkills(target.Id, target.Level);
                var category = sde.Groups.GetValueOrDefault(sde.Types[target.Id].GroupId)?.CategoryId;
                if (category == 16 && target.Level is null)
                    throw new ToolUserException($"CCP static data is missing training details for {target.Name}.");
                if (target.Level is null && !sde.Requirements.ContainsKey(target.Id))
                    throw new ToolUserException($"No skill requirement data for {target.Name}.");
                foreach (var r in req.Keys.Prepend(target.Id).SelectMany(id => sde.Requirements.GetValueOrDefault(id) ?? []))
                    if (r.Level is < 1 or > 5 || req.GetValueOrDefault(r.SkillId) < r.Level)
                        throw new ToolUserException($"CCP static data has incomplete prerequisites for {target.Name}.");

                foreach (var (id, level) in req)
                {
                    CheckSkill(sde, id);
                    needed[id] = Math.Max(level, needed.GetValueOrDefault(id));
                }
                requirements.Add((target.Level is { } targetLevel ? $"{target.Name} {Format.Roman(targetLevel)}" : target.Name, req));
            }
            if (needed.Count > 0 && sde.AlphaCaps.Count == 0)
                throw new ToolUserException("CCP static data is missing Alpha skill limits.");

            SkillLevels levels;
            TrainingAttributes effective;
            string? pilot = null;
            string clone;
            if (baseline == Character)
            {
                var who = me.ResolveCharacter(character);
                if (!who.Scopes.Contains(SkillScope))
                    throw new ToolUserException($"{who.Name}'s login lacks {SkillScope}. Grant skill access or choose a fresh baseline.");
                (levels, effective) = await SkillService.LoadSkillsAsync(me, who, ct, requireComplete: true);
                pilot = who.Name;
                clone = SkillService.LooksAlpha(levels) ? "alpha" : "undetermined";
            }
            else
            {
                empire = (empire ?? "Amarr").Trim().ToLowerInvariant() switch
                {
                    "amarr" => "Amarr",
                    "caldari" => "Caldari",
                    "gallente" => "Gallente",
                    "minmatar" => "Minmatar",
                    _ => throw new ToolUserException("Choose empire Amarr, Caldari, Gallente, or Minmatar.")
                };
                clone = baseline == FreshAlpha ? "alpha" : "omega";
                levels = StartingLevels(sde, planner, empire, alpha: baseline == FreshAlpha);
                effective = WithImplants(attributes ?? DefaultAttributes, implants ?? NoImplants);
            }

            var steps = planner.Plan(needed, levels, effective);
            var sp = steps.Sum(s => s.Sp);
            var omega = steps.Sum(s => s.OmegaMinutes);
            var freeSp = Math.Max(0, SkillLevels.AlphaFreeTrainingLimit - levels.TotalSp);
            var alphaStatus = needed.Any(kv => planner.AlphaCap(kv.Key) < kv.Value)
                ? "omega_required" : sp > freeSp ? "free_sp_limit" : "available";
            return new
            {
                baseline,
                character = pilot,
                empire,
                clone,
                sde_build = sde.Build,
                starting_sp = levels.Sp.Values.Sum(),
                attributes = effective,
                implant_bonuses = implants,
                targets = requirements.Select(target =>
                {
                    var missing = target.Skills.Where(kv => levels.Active.GetValueOrDefault(kv.Key) < kv.Value).ToList();
                    return new
                    {
                        target = target.Name,
                        can_use_now = missing.Count == 0,
                        usable_as_alpha = target.Skills.All(kv => planner.AlphaCap(kv.Key) >= kv.Value),
                        blocked_only_by_alpha_cap = missing.Count > 0 && missing.All(kv => levels.Trained.GetValueOrDefault(kv.Key) >= kv.Value)
                            ? true : (bool?)null,
                        missing = missing.Count == 0 ? null : missing.Select(kv => new
                        {
                            skill = planner.Name(kv.Key),
                            required = kv.Value,
                            trained = levels.Trained.GetValueOrDefault(kv.Key),
                            active = levels.Active.GetValueOrDefault(kv.Key),
                            alpha_max = planner.AlphaCap(kv.Key)
                        })
                    };
                }),
                training = new
                {
                    steps = steps.Count,
                    sp,
                    omega_time = Format.Duration(omega),
                    alpha_time = alphaStatus == "available" ? Format.Duration(2 * omega) : null,
                    alpha_status = alphaStatus,
                    alpha_free_sp_remaining = freeSp,
                    omega_only_steps = steps.Count(s => s.OmegaOnly)
                },
                steps = steps.Select(s => new
                {
                    skill = $"{s.Skill} {Format.Roman(s.Level)}",
                    sp = s.Sp,
                    omega = Format.Duration(s.OmegaMinutes),
                    alpha_at_half_speed = s.AlphaMinutes is { } minutes ? Format.Duration(minutes) : null,
                    omega_only = s.OmegaOnly,
                    attributes = s.Attributes
                })
            };
        });

    private static SkillLevels StartingLevels(SdeLite sde, SkillPlanner planner, string empire, bool alpha)
    {
        if (!sde.StartingSkills.TryGetValue(empire, out var starting) || !starting.Any(s => s.Level > 0))
            throw new ToolUserException($"CCP static data is missing {empire} starting skills. Update EVE static data.");

        var trained = new Dictionary<long, int>();
        var active = new Dictionary<long, int>();
        var sp = new Dictionary<long, long>();
        foreach (var skill in starting.Where(s => s.Level != 0))
        {
            if (skill.Level is < 1 or > 5 || !trained.TryAdd(skill.SkillId, skill.Level))
                throw new ToolUserException($"CCP static data has invalid {empire} starting skills.");
            var info = CheckSkill(sde, skill.SkillId);
            active[skill.SkillId] = alpha ? Math.Min(skill.Level, planner.AlphaCap(skill.SkillId)) : skill.Level;
            sp[skill.SkillId] = SkillPlanner.SpForLevel(info.Rank, skill.Level);
        }
        return new SkillLevels(trained, active, sp, sp.Values.Sum());
    }

    private static SdeSkill CheckSkill(SdeLite sde, long id)
        => sde.Skills.TryGetValue(id, out var skill) && skill.Rank > 0 && skill.Primary is >= 164 and <= 168
           && skill.Secondary is >= 164 and <= 168 && sde.Types.ContainsKey(id)
            ? skill : throw new ToolUserException($"CCP static data is missing training details for {sde.TypeName(id)}.");

    private static TrainingAttributes WithImplants(TrainingAttributes attributes, TrainingAttributes implants)
    {
        var ids = Enumerable.Range(164, 5);
        if (ids.Any(id => attributes.Get(id) is < 17 or > 27) || ids.Sum(attributes.Get) != 99)
            throw new ToolUserException("Base attributes must each be 17–27 and total 99.");
        if (ids.Any(id => implants.Get(id) is < 0 or > 5))
            throw new ToolUserException("Implant bonuses must each be 0–5.");
        return new TrainingAttributes(attributes.Charisma + implants.Charisma, attributes.Intelligence + implants.Intelligence,
            attributes.Memory + implants.Memory, attributes.Perception + implants.Perception, attributes.Willpower + implants.Willpower);
    }
}
