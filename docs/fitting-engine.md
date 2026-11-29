# How the fitting simulator works

`eve_fit_stats` computes a fit's numbers from CCP's own static data, the same "dogma" rules the game uses.

## Data
On first use the app builds `sde-dogma.json.gz` from CCP's static data export: every ship, module, charge, drone, skill, implant, subsystem and tactical mode with its attributes and effects, plus each effect's modifiers and each attribute's default value and stacking flag. Mass, capacity, volume and radius come from the type records (they are not dogma attributes).

## Engine
1. Items: character, ship, tactical mode (if any), skills at their levels, implants, modules (offline / online / active), loaded charges, drones.
2. Every effect that applies to an item's state (passive, online, active) contributes modifiers. Modifier functions: item, location (everything fitted), location group, location required-skill, owner required-skill. Domains: item, ship, character, the module↔charge link.
3. An attribute's value is its base value with the modifiers applied in the game's operation order: pre-assign, pre-multiply, pre-divide, add, subtract, post-multiply, post-divide, post-percent, post-assign.
4. **Stacking penalties**: for attributes CCP marks non-stackable, multiplicative bonuses from modules diminish: the n-th strongest counts `e^-((n/2.67)^2)`. Ship hulls, skills, implants, subsystems and tactical modes are exempt.
5. Skill levels and hull bonuses need no special code: CCP's data scales them (a skill's bonus is pre-multiplied by its level, a hull's bonus attribute by the matching ship skill).

Hard-coded in the client, so implemented by hand: afterburner and microwarpdrive speed (`speed × (1 + speedFactor × thrust / mass)`), microwarpdrive signature bloom and mass (align is reported with and without the prop module running), repairer amounts per cycle, and the skill effects CCP's data leaves empty: drone damage (Light/Medium/Heavy Drone Operation, racial Drone Specializations), missile damage per type (Rockets, Light Missiles, Heavy Missiles…) and missile specialization rate of fire.

Capacitor: an event simulation with every active module cycling from undock, EVE's recharge curve between activations, and capacitor boosters with their real clip and reload, held back while they would overflow and used to top up when a module needs more than is left. Stability is reported like Pyfa (average of the lowest level before and after activations).

EFT import places each module in the slot its type uses, so empty sections or modules pasted in the wrong block still land correctly.

## Verified

Against Pyfa 2.70.1 on 20 fits (all skills V; see `tools/pyfa-crosscheck`): DPS, volley, EHP, resists, speed, align, signature, lock range, capacitor and fitting all within 1%. The cross-check found and fixed four bugs: missing drone and missile skill damage (client-implemented effects, ~27% low), capacitor boosters ignored, and EFT sections shifting modules into the wrong slots.

Against the game client on a Confessor: 337.1 DPS, 8,107 EHP and 312.5 m/s matched exactly, and Sharpshooter mode's 449 DPS and 108 km lock range after tactical modes were added. Unit tests pin published skill bonuses (Shield Management V = +25% shield, etc.) and the stacking curve.

## Not modelled (yet)
Reactive Armor Hardener adaptation (shown at its base resists), overheating, boosters, fleet boosts, Strategic Cruiser subsystem specifics, damage application (tracking/explosion vs. a target), and module names CCP has renamed (old names from guides are reported as unknown; Pyfa maps them).
