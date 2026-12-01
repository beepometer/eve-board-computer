using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssWeapon(double[] Volley, double Cycle, WeaponApplication Application,
    double FlightSpeed = 0, WeaponSpool Spool = default, double ChainRangeM = 0, int ChainTargets = 0);

internal sealed record AbyssEffect(string Kind, double Amount, double Range, double Falloff = 0, double Cycle = 0,
    double Secondary = 0, double Tertiary = 0);

internal sealed record AbyssNpc(long Id, string Name, double[] Hp, double[][] Resonance, double Recharge,
    double Signature, double Chase, double Cruise, double Orbit, double LockRange, double Scan,
    AbyssWeapon[] Weapons, AbyssEffect[] Effects, string[] Gaps, double VelocityTime = 1)
{
    private static readonly int[] DamageAttrs = [114, 118, 117, 116];
    private const double UnknownOrbit = 15_000;
    public double[]? StartingHp { get; init; }

    public static AbyssNpc Read(long id, SdeLite sde, DogmaData data, AbyssWeather weather)
    {
        if (sde.Types.GetValueOrDefault(id) is not { GroupId: 1982 or 1997 }
            || !data.TypeAttributes.TryGetValue(id, out var raw) || !data.TypeEffects.TryGetValue(id, out var effectIds))
            throw new InvalidDataException($"Abyss NPC {id} is missing.");
        double A(int key, double fallback = 0) => raw.GetValueOrDefault(key, fallback);
        double W(int key) => weather.Apply(key, A(key));
        var weapons = new List<AbyssWeapon>();
        var effects = new List<AbyssEffect>();
        var gaps = new List<string>();
        var emptyWeapons = 0;
        foreach (var effect in effectIds.Select(e => data.Effects.GetValueOrDefault(e)?.Name ?? $"effect_{e}"))
        {
            switch (effect)
            {
                case "targetAttack":
                case "targetDisintegratorAttack":
                    AddWeapon(new(DamageAttrs.Select(k => A(k) * A(64, 1)).ToArray(), A(51) / 1000,
                        new(false, A(54) * weather.TurretRange, A(158) * weather.TurretRange, A(160), A(620), 0, 0, 0, 0),
                        Spool: effect == "targetDisintegratorAttack" ? WeaponSpool.Read(k => A(k)) : default));
                    break;
                case "missileLaunchingForEntity":
                    if (!data.TypeAttributes.TryGetValue((long)A(507), out var missile))
                    {
                        gaps.Add("missile_dogma");
                        break;
                    }
                    double M(int attr) => missile.GetValueOrDefault(attr);
                    var speed = M(37) * A(645, 1);
                    AddWeapon(new(DamageAttrs.Select(k => M(k) * A(212, 1)).ToArray(), A(506) / 1000,
                        new(true, 0, 0, 0, 0, speed * M(281) * A(646, 1) / 1000,
                            M(654) * A(858, 1), M(653) * A(859, 1), M(1353)), speed));
                    break;
                case "EntityChainLightning":
                    AddWeapon(new(DamageAttrs.Select(k => A(k) * A(64, 1)).ToArray(), A(51) / 1000,
                        new(true, 0, 0, 0, 0, A(54), A(654), A(653), A(1353)), ChainRangeM: A(3036), ChainTargets: (int)A(3037)));

                    break;
                case "npcBehaviorEnergyNeutralizer": Add("neut", 97, 2520, 2521, 2519); break;
                case "npcBehaviorWebifier": Add("web", 20, 2500, 2501, 2499); break;
                case "behaviorWarpScramble": Add("scram", 2509, 2507, cycle: 2506); break;
                case "npcBehaviorTrackingDisruptor": Add("tracking_disrupt", 351, 2516, 2517, 2515, secondary: 349, tertiary: 767); break;
                case "npcBehaviorGuidanceDisruptor": Add("guidance_disrupt", 547, 2512, 2513, 2511, secondary: 847, tertiary: 848); break;
                case "behaviorSensorDampener": Add("damp", 309, 2528, 2529, 2527, secondary: 566); break;
                case "behaviorTargetPainter": Add("paint", 554, 2524, 2525, 2523); break;
                case "npcBehaviorArmorRepairer": Add("armor_rep", 2635, cycle: 2633); break;
                case "npcBehaviorShieldBooster": Add("shield_rep", 2723, cycle: 2725); break;
                case "npcBehaviorRemoteArmorRepairer": Add("remote_armor", 84, 2492, 2493, 2491); break;
                case "npcBehaviorRemoteShieldBooster": Add("remote_shield", 68, 2496, 2497, 2495); break;
                default: gaps.Add(effect); break;
            }
        }
        // Missile hulls carry a turret effect with no turret attributes. Only an unarmed result is a gap.
        if (emptyWeapons > 0 && weapons.Count == 0) gaps.Add("npc_weapon_dogma");
        if (sde.TypeName(id).Contains(" Vila ", StringComparison.Ordinal))
            gaps.Add("summon_timing");
        var hp = FitStats.Layers.Select(l => W(l.Hp)).ToArray();
        // Shield charge is current HP; subtract absolute armor and hull damage once from weather-scaled maxima.
        double[] startingHp = [Math.Clamp(A(264, hp[0]), 0, hp[0]),
            Math.Clamp(hp[1] - A(266), 0, hp[1]), Math.Clamp(hp[2] - A(3), 0, hp[2])];
        if (hp.Sum() <= 0 || A(552) <= 0) gaps.Add("npc_defense_dogma");
        // Dogma supplies an orbit ceiling. Use the turret envelope to choose a working radius.
        var attackRange = A(54);
        double orbit;
        if (raw.ContainsKey(2786) || raw.ContainsKey(665))
        {
            var orbitLimit = A(2786, A(665));
            orbit = Math.Min(orbitLimit, attackRange > 0 ? attackRange : orbitLimit * .8);
        }
        else
        {
            // Without an orbit attribute the weapon range is no working radius: the NPC would back away
            // to its maximum range. Hold the radius the same faction's hulls with the attribute use.
            orbit = Math.Min(attackRange > 0 ? attackRange : UnknownOrbit, UnknownOrbit);
            gaps.Add("npc_orbit_dogma");
        }
        var motionTime = A(4) * A(70) / 1_000_000;
        return new(id, sde.TypeName(id), hp, FitStats.Layers.Select(l =>
                l.Res.Select(r => weather.Apply(r, A(r, 1))).ToArray()).ToArray(), A(479) / 1000,
            A(552), W(37), A(508, A(37)), orbit,
            A(76), W(564), [.. weapons], [.. effects], [.. gaps], motionTime > 0 ? motionTime : 1)
        { StartingHp = startingHp };

        void AddWeapon(AbyssWeapon weapon)
        {
            if (weapon.Cycle > 0 && weapon.Volley.Sum() > 0) weapons.Add(weapon);
            else emptyWeapons++;
        }
        void Add(string kind, int amount, int range = 0, int falloff = 0, int cycle = 0, int secondary = 0, int tertiary = 0)
        {
            // A local repairer with a zero amount repairs nothing: there is no effect to model.
            if (kind is "armor_rep" or "shield_rep" && A(amount) == 0) return;
            if (A(amount) == 0 || range != 0 && A(range) <= 0 || cycle != 0 && A(cycle) <= 0)
                gaps.Add(kind + "_dogma");
            else effects.Add(new(kind, A(amount), A(range), A(falloff), A(cycle) / 1000, A(secondary), A(tertiary)));
        }
    }

    public static double[] Paper(IEnumerable<(AbyssNpc Npc, int Count)> members)
    {
        var result = new double[4];
        foreach (var (npc, count) in members)
            foreach (var weapon in npc.Weapons)
                for (var d = 0; d < result.Length; d++)
                    result[d] += count * weapon.Volley[d] / weapon.Cycle;
        return result;
    }

    public double NeutCeiling => Effects.Where(e => e.Kind == "neut").Sum(e => e.Amount / e.Cycle);
}
