using EveBoardComputer.Auth;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>The character's skills as levels and their training attributes, from ESI.</summary>
public static class SkillService
{
    public static async Task<(SkillLevels Levels, TrainingAttributes Attrs)> LoadSkillsAsync(
        CharacterDataService me, StoredCharacter who, CancellationToken ct, bool requireComplete = false)
    {
        var skills = await me.GetAsync<CharSkills>(who, "skills", ct);
        if (requireComplete && (skills?.Skills is not { Count: > 0 } rows || skills.TotalSp <= 0 || skills.UnallocatedSp is < 0
            || rows.Any(s => s is null || s.SkillId <= 0 || s.TrainedLevel is < 0 or > 5
                || s.ActiveLevel < 0 || s.ActiveLevel > s.TrainedLevel || s.Skillpoints < 0)
            || rows.Select(s => s.SkillId).Distinct().Count() != rows.Count
            || rows.Sum(s => (decimal)s.Skillpoints) != skills.TotalSp
            || (skills.UnallocatedSp ?? 0) > long.MaxValue - skills.TotalSp))
            throw new ToolUserException($"ESI skill data for {who.Name} is missing or incomplete.");

        var a = await me.GetAsync<CharAttributes>(who, "attributes", ct);
        if (requireComplete && (a is null || a.Charisma <= 0 || a.Intelligence <= 0 || a.Memory <= 0 || a.Perception <= 0 || a.Willpower <= 0))
            throw new ToolUserException($"ESI training attributes for {who.Name} are missing or incomplete.");

        skills ??= new CharSkills();
        a ??= new CharAttributes
        {
            Charisma = 17, Intelligence = 17, Memory = 17, Perception = 17, Willpower = 17
        };
        var levels = new SkillLevels(
            skills.Skills.ToDictionary(s => s.SkillId, s => s.TrainedLevel),
            skills.Skills.ToDictionary(s => s.SkillId, s => s.ActiveLevel),
            skills.Skills.ToDictionary(s => s.SkillId, s => s.Skillpoints),
            skills.TotalSp + (skills.UnallocatedSp ?? 0));
        return (levels, new TrainingAttributes(a.Charisma, a.Intelligence, a.Memory, a.Perception, a.Willpower));
    }

    /// <summary>True when the character's active levels sit below trained ones, i.e. an Alpha clone.</summary>
    public static bool LooksAlpha(SkillLevels l) => l.Trained.Any(kv => l.Active.GetValueOrDefault(kv.Key) < kv.Value);
}
