using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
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
    private const string AttributeOrder = "charisma, intelligence, memory, perception, willpower";
    private static readonly TrainingAttributes DefaultAttributes = new(19, 20, 20, 20, 20);
    private static readonly TrainingAttributes NoImplants = new(0, 0, 0, 0, 0);

    [McpServerTool(Name = "eve_skill_plan"), Description("Plan prerequisites and Alpha or Omega training for a linked or fresh pilot.")]
    public static Task<string> SkillPlan(
        SdeService sdeService,
        CharacterDataService me,
        [Description("Comma-separated exact type names or IDs. Append a level to a skill name, e.g. 'Drones IV'. Unspecified skill levels default to V.")] string targets,
        [Description("'character', 'fresh_alpha', or 'fresh_omega'. Use a fresh baseline for a hypothetical pilot. Defaults to character with a login, fresh_omega without one.")] string? baseline = null,
        [Description("Logged-in character name or ID for the character baseline. Required when several are logged in.")] string? character = null,
        [Description("Fresh pilot's starting empire: Amarr (default), Caldari, Gallente, or Minmatar.")] string? empire = null,
        [Description("Fresh pilot's base attributes as a comma-separated string in this order: " + AttributeOrder + ". Also accepts an object with those keys. Each value is 17–27, totaling 99. Default: 19,20,20,20,20.")] JsonElement? attributes = null,
        [Description("Fresh pilot's implant bonuses as a comma-separated string in this order: " + AttributeOrder + ". Also accepts an object with those keys. Each value is 0–5. Default: 0,0,0,0,0.")] JsonElement? implants = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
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

            var implantBonuses = ParseAttributes(implants, nameof(implants));
            var effective = WithImplants(ParseAttributes(attributes, nameof(attributes)) ?? DefaultAttributes, implantBonuses ?? NoImplants);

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
            string? pilot = null;
            long? pilotId = null;
            string clone;
            if (baseline == Character)
            {
                var who = me.ResolveCharacter(character);
                if (!who.Scopes.Contains(SkillScope))
                    throw new ToolUserException($"{who.Name}'s login lacks {SkillScope}. Grant skill access or choose a fresh baseline.");
                (levels, effective) = await SkillService.LoadSkillsAsync(me, who, ct, requireComplete: true);
                pilot = who.Name;
                pilotId = who.CharacterId;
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
            }

            var steps = planner.Plan(needed, levels, effective);
            var sp = steps.Sum(s => s.Sp);
            var omega = steps.Sum(s => s.OmegaMinutes);
            var freeSp = Math.Max(0, SkillLevels.AlphaFreeTrainingLimit - levels.TotalSp);
            var alphaStatus = needed.Any(kv => planner.AlphaCap(kv.Key) < kv.Value)
                ? "omega_required" : sp > freeSp ? "free_sp_limit" : "available";
            var page = new ReferencePage(new { tool = "eve_skill_plan", names, baseline, pilotId, empire,
                attributes, implants, detail }, limit, cursor, ct);
            return ToolProjection.Decision(new
            {
                baseline,
                character = pilot,
                empire,
                clone,
                sde_build = sde.Build,
                starting_sp = levels.Sp.Values.Sum(),
                attributes = effective,
                implant_bonuses = implantBonuses,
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
            }, page, detail, "steps", 20, preview: ["/targets"]);
        }, cancellationToken: ct);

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

    private static TrainingAttributes? ParseAttributes(JsonElement? input, string parameter)
    {
        if (input is not { } value || value.ValueKind == JsonValueKind.Null)
            return null;

        ToolUserException Invalid() => new($"Enter {parameter} as five comma-separated integers in this order: {AttributeOrder}. A JSON object with those keys also works.");
        var values = new int[5];
        if (value.ValueKind == JsonValueKind.String)
        {
            var parts = value.GetString()!.Split(',');
            if (parts.Length != values.Length)
                throw Invalid();
            for (var i = 0; i < values.Length; i++)
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
                    throw Invalid();
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            var fields = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
                if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var number)
                    || !fields.TryAdd(property.Name, number))
                    throw Invalid();
            if (fields.Count != values.Length)
                throw Invalid();
            for (var i = 0; i < values.Length; i++)
                if (!fields.TryGetValue(TrainingAttributes.Name(164 + i), out values[i]))
                    throw Invalid();
        }
        else
        {
            throw Invalid();
        }
        return new(values[0], values[1], values[2], values[3], values[4]);
    }

    private static TrainingAttributes WithImplants(TrainingAttributes attributes, TrainingAttributes implants)
    {
        var ids = Enumerable.Range(164, 5);
        if (ids.Any(id => attributes.Get(id) is < TrainingAttributes.MinBase or > TrainingAttributes.MaxBase)
            || ids.Sum(attributes.Get) != TrainingAttributes.BaseTotal)
            throw new ToolUserException("Base attributes must each be 17–27 and total 99.");
        if (ids.Any(id => implants.Get(id) is < 0 or > 5))
            throw new ToolUserException("Implant bonuses must each be 0–5.");
        return attributes.WithBonuses(implants);
    }
}
