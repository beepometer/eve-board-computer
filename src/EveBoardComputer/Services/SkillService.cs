using EveBoardComputer.Auth;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>The character's skills as levels and their training attributes, from ESI.</summary>
public static class SkillService
{
    public static async Task<(SkillLevels Levels, TrainingAttributes Attrs)> LoadSkillsAsync(
        CharacterDataService me, StoredCharacter who, CancellationToken ct)
    {
        var skills = await me.GetAsync<CharSkills>(who, "skills", ct) ?? new CharSkills();
        var a = await me.GetAsync<CharAttributes>(who, "attributes", ct) ?? new CharAttributes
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
