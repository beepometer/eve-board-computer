namespace EveBoardComputer.Dogma;

/// <summary>
/// Effects the game client implements in code, so CCP's static data has no modifiers for them.
/// Found by cross-checking the engine against Pyfa (2026-11-29): without these, drone and
/// missile damage came out ~27% low (the size skill ×1.25 and the specialization ×1.10 were
/// missing). Each is a percentage boost to the items that require the skill; the bonus
/// attributes are already scaled by skill level by CCP's own data (effects 146, 152, 163).
/// </summary>
public static class ClientEffects
{
    private const int Speed = 51;               // rate of fire (cycle time)
    private const int DamageMultiplier = 64;
    private const int EmDamage = 114, ExplosiveDamage = 116, KineticDamage = 117, ThermalDamage = 118;
    private const int DamageMultiplierBonus = 292;
    private const int RofBonus = 293;
    private const int PostPercent = 6;

    private static DogmaModifier Owned(int modified, int modifying)
        => new("OwnerRequiredSkillModifier", "charID", modified, modifying, PostPercent, null, -1);

    private static readonly Dictionary<string, List<DogmaModifier>> Patches = new()
    {
        // Light/Medium/Heavy Drone Operation, racial Drone Specializations…: drones requiring the skill
        ["droneDmgBonus"] = [Owned(DamageMultiplier, DamageMultiplierBonus)],
        // Rockets, Light Missiles, Heavy Missiles…: each damage type of missiles requiring the skill
        ["missileEMDmgBonus"] = [Owned(EmDamage, DamageMultiplierBonus)],
        ["missileExplosiveDmgBonus"] = [Owned(ExplosiveDamage, DamageMultiplierBonus)],
        ["missileThermalDmgBonus"] = [Owned(ThermalDamage, DamageMultiplierBonus)],
        ["missileKineticDmgBonus2"] = [Owned(KineticDamage, DamageMultiplierBonus)],
        // Reactive Armor Hardener: its (adapting) resonances multiply the ship's armor resonances,
        // pre-multiplied (as Pyfa and refine do), penalized within that group. The adaptation itself is in FitEngine.AdaptReactiveHardeners.
        ["adaptiveArmorHardener"] =
        [
            new("ItemModifier", "shipID", 267, 267, 0, null, null),
            new("ItemModifier", "shipID", 268, 268, 0, null, null),
            new("ItemModifier", "shipID", 269, 269, 0, null, null),
            new("ItemModifier", "shipID", 270, 270, 0, null, null),
        ],
        // Rocket/Light Missile/… Specialization: rate of fire of launchers requiring the skill
        ["selfRof"] = [new("LocationRequiredSkillModifier", "shipID", Speed, RofBonus, PostPercent, null, -1)],
    };

    /// <summary>Fill in the client-implemented effects (only where the data has no modifiers).</summary>
    public static DogmaData Patch(DogmaData data)
    {
        foreach (var (id, effect) in data.Effects.ToList())
            if (effect.Modifiers.Count == 0 && Patches.TryGetValue(effect.Name, out var mods))
                data.Effects[id] = effect with { Modifiers = mods };
        return data;
    }
}
