using EveBoardComputer.Sde;

namespace EveBoardComputer.Tools;

internal static class SkillTarget
{
    internal static (long Id, string Name, int? Level)? Resolve(SdeLite sde, string raw, bool fuzzy = true)
    {
        if (sde.TryResolveType(raw) is { } exact)
            return (exact.Id, exact.Name, sde.Skills.ContainsKey(exact.Id) ? 5 : null);

        var (baseName, level) = StrategyTools.SplitLevel(raw);
        if (level is not null && sde.TryResolveType(baseName, fuzzy) is { } skill && sde.Skills.ContainsKey(skill.Id))
            return (skill.Id, skill.Name, level);

        if (fuzzy && sde.TryResolveType(raw, fuzzy: true) is { } match)
            return (match.Id, match.Name, sde.Skills.ContainsKey(match.Id) ? 5 : null);
        return null;
    }
}
