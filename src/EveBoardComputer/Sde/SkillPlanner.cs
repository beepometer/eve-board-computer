namespace EveBoardComputer.Sde;

/// <summary>A character's skills as levels: trained (what they own) and active (what their clone state allows).</summary>
public sealed record SkillLevels(Dictionary<long, int> Trained, Dictionary<long, int> Active, Dictionary<long, long> Sp, long TotalSp = 0)
{
    /// <summary>Alpha clones get free training only until the character has this many SP in total (unallocated included).</summary>
    public const long AlphaFreeTrainingLimit = 5_000_000;
}

/// <summary>The five training attributes, by dogma attribute ID (164 charisma … 168 willpower).</summary>
public sealed record TrainingAttributes(int Charisma, int Intelligence, int Memory, int Perception, int Willpower)
{
    internal const int MinBase = 17;
    internal const int MaxBase = 27;
    internal const int BaseTotal = 99;

    internal TrainingAttributes WithBonuses(TrainingAttributes bonuses)
        => new(Charisma + bonuses.Charisma, Intelligence + bonuses.Intelligence, Memory + bonuses.Memory,
            Perception + bonuses.Perception, Willpower + bonuses.Willpower);

    public int Get(int attributeId) => attributeId switch
    {
        164 => Charisma,
        165 => Intelligence,
        166 => Memory,
        167 => Perception,
        168 => Willpower,
        _ => 17
    };

    public static string Name(int attributeId) => attributeId switch
    {
        164 => "charisma",
        165 => "intelligence",
        166 => "memory",
        167 => "perception",
        168 => "willpower",
        _ => "?"
    };
}

/// <summary>
/// Skill requirement math from the SDE: prerequisite trees, SP per level,
/// training time (Alpha trains at half speed), and Alpha clone caps.
/// </summary>
public sealed class SkillPlanner
{
    private readonly SdeLite _sde;

    public SkillPlanner(SdeLite sde) => _sde = sde;

    /// <summary>Total SP to reach a level: 250 × rank × √32^(level−1), rounded up as the game does.</summary>
    public static long SpForLevel(int rank, int level)
        => level <= 0 ? 0 : (long)Math.Ceiling(250.0 * rank * Math.Pow(Math.Sqrt(32), level - 1) - 1e-9);

    /// <summary>Omega SP per minute: primary + secondary / 2. Alpha is half that.</summary>
    public static double SpPerMinute(TrainingAttributes a, SdeSkill s, bool alpha)
        => (a.Get(s.Primary) + a.Get(s.Secondary) / 2.0) * (alpha ? 0.5 : 1.0);

    public int AlphaCap(long skillId) => _sde.AlphaCaps.GetValueOrDefault(skillId);

    public string Name(long typeId) => _sde.Types.TryGetValue(typeId, out var t) ? t.Name : typeId.ToString();

    /// <summary>Every (skill, level) needed for a type, prerequisites included, max level per skill.</summary>
    public Dictionary<long, int> RequiredSkills(long typeId, int? skillLevel = null)
    {
        var needed = new Dictionary<long, int>();
        void Need(long skill, int level, int depth)
        {
            if (depth > 20)
                return;
            if (needed.GetValueOrDefault(skill) >= level)
                return;
            needed[skill] = level;
            foreach (var r in _sde.Requirements.GetValueOrDefault(skill) ?? [])
                Need(r.SkillId, r.Level, depth + 1);
        }

        if (_sde.Skills.ContainsKey(typeId))
            Need(typeId, skillLevel ?? 5, 0);
        else
            foreach (var r in _sde.Requirements.GetValueOrDefault(typeId) ?? [])
                Need(r.SkillId, r.Level, 0);
        return needed;
    }

    public sealed record Missing(long SkillId, string Skill, int Need, int Trained, int Active, int AlphaCap);

    /// <summary>What blocks using a type right now, and whether Omega or training fixes it.</summary>
    public List<Missing> MissingFor(long typeId, SkillLevels me)
        => RequiredSkills(typeId)
            .Where(kv => me.Active.GetValueOrDefault(kv.Key) < kv.Value)
            .Select(kv => new Missing(kv.Key, Name(kv.Key), kv.Value, me.Trained.GetValueOrDefault(kv.Key),
                me.Active.GetValueOrDefault(kv.Key), AlphaCap(kv.Key)))
            .ToList();

    public sealed record Step(long SkillId, string Skill, int Level, long Sp, double OmegaMinutes, double? AlphaMinutes,
        bool OmegaOnly, string Attributes);

    /// <summary>
    /// Training steps (prerequisites first) to reach every needed level, timed
    /// with the character's attributes. Levels already trained are skipped.
    /// </summary>
    public List<Step> Plan(Dictionary<long, int> needed, SkillLevels me, TrainingAttributes attrs)
    {
        // Prerequisite order: a skill comes after the skills it requires
        var order = new List<long>();
        var seen = new HashSet<long>();
        void Visit(long skill, int depth)
        {
            if (depth > 20 || !seen.Add(skill))
                return;
            foreach (var r in _sde.Requirements.GetValueOrDefault(skill) ?? [])
                if (needed.ContainsKey(r.SkillId))
                    Visit(r.SkillId, depth + 1);
            order.Add(skill);
        }
        foreach (var skill in needed.Keys.OrderBy(k => needed[k]))
            Visit(skill, 0);

        var steps = new List<Step>();
        foreach (var skill in order)
        {
            if (!_sde.Skills.TryGetValue(skill, out var info))
                continue;
            var trained = me.Trained.GetValueOrDefault(skill);
            var sp = me.Sp.GetValueOrDefault(skill);
            for (var level = trained + 1; level <= needed[skill]; level++)
            {
                var from = Math.Max(sp, SpForLevel(info.Rank, level - 1));
                var cost = Math.Max(0, SpForLevel(info.Rank, level) - from);
                var omegaOnly = level > AlphaCap(skill);
                steps.Add(new Step(skill, Name(skill), level, cost,
                    cost / SpPerMinute(attrs, info, alpha: false),
                    omegaOnly ? null : cost / SpPerMinute(attrs, info, alpha: true),
                    omegaOnly,
                    $"{TrainingAttributes.Name(info.Primary)}/{TrainingAttributes.Name(info.Secondary)}"));
                sp = SpForLevel(info.Rank, level);
            }
        }
        return steps;
    }

    /// <summary>Resolve a type by exact name, else the shortest published name containing the text.</summary>
    public (long Id, string Name)? FindType(string text)
    {
        var t = text.Trim();
        if (long.TryParse(t, out var id) && _sde.Types.ContainsKey(id))
            return (id, Name(id));
        if (_sde.TypeByName.TryGetValue(t, out id))
            return (id, Name(id));
        var hit = _sde.Types.Where(kv => kv.Value.Published && kv.Value.Name.Contains(t, StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Value.Name.Length).ThenBy(kv => kv.Key)
            .Select(kv => (kv.Key, kv.Value.Name))
            .FirstOrDefault();
        return hit.Key == 0 ? null : hit;
    }
}
