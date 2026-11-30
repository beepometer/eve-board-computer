using EveBoardComputer.Sde;

namespace EveBoardComputer.Dogma;

public enum ItemKind { Character, Ship, Module, Charge, Drone, Skill, Implant, Mode, Booster, SystemEffect }

/// <summary>Module state: fitted drawbacks persist offline. Online modules also apply passive bonuses, and active modules apply activation effects.</summary>
public enum ModuleState { Offline = 0, Online = 1, Active = 2, Overload = 3 }

public sealed class DogmaItem
{
    public required long TypeId { get; init; }
    public required ItemKind Kind { get; init; }
    public long GroupId { get; init; }
    public long CategoryId { get; init; }
    public string Name { get; init; } = "";
    public string Flag { get; init; } = "";
    public ModuleState State { get; set; } = ModuleState.Active;
    /// <summary>Boosters only: apply the chance-based side effects too.</summary>
    public bool SideEffects { get; set; }
    public int Quantity { get; init; } = 1;
    public DogmaItem? Charge { get; set; }
    public DogmaItem? Module { get; set; }
    public Dictionary<int, double> Base { get; init; } = [];
    internal readonly Dictionary<int, double> Cache = [];
    internal readonly HashSet<int> Evaluating = [];
}

/// <summary>
/// A data-driven dogma engine: applies the SDE's effect modifiers between the
/// character, skills, implants, ship, modules, charges and drones, with CCP's
/// operation order and stacking penalties. A few effects that are hard-coded
/// in the client (propulsion modules) are handled in <see cref="FitStats"/>.
/// </summary>
public sealed class FitEngine
{
    // Operation order used by the game's dogma
    private static readonly int[] OperationOrder = [-1, 0, 1, 2, 3, 4, 5, 6, 7];
    private static readonly int[] PenalizedOperations = [0, 1, 4, 5, 6];
    // Categories whose bonuses are never stacking-penalized: ship, charge?no — ship, skill, implant, subsystem
    private static readonly HashSet<long> PenaltyExempt = [6, 16, 20, 32];
    private static readonly int[] RequiredSkillAttributes = [182, 183, 184, 1285, 1289, 1290];
    private const int SkillLevelAttribute = 280;
    private const int ResistanceShiftAmount = 1849;
    private const int ExpandedCargoholdGroup = 765;
    private const int Velocity = 37, VelocityMultiplier = 306, HullHp = 9, HullHpMultiplier = 150;

    private readonly DogmaData _dogma;
    private readonly SdeLite _sde;
    private readonly Dictionary<(DogmaItem Item, int Attr), List<(DogmaItem Source, DogmaModifier Mod)>> _modifiers = [];

    public DogmaItem Character { get; }
    public DogmaItem Ship { get; }
    public List<DogmaItem> Modules { get; } = [];
    public List<DogmaItem> Drones { get; } = [];
    public List<DogmaItem> Skills { get; } = [];
    public List<DogmaItem> Implants { get; } = [];
    /// <summary>Tactical destroyer mode (Defense/Sharpshooter/Propulsion), if any.</summary>
    public DogmaItem? Mode { get; private set; }

    public void SetMode(long typeId) => Mode = Make(typeId, ItemKind.Mode);

    public FitEngine(DogmaData dogma, SdeLite sde, long shipTypeId)
    {
        _dogma = dogma;
        _sde = sde;
        Character = Make(DogmaData.CharacterTypeId, ItemKind.Character);
        Ship = Make(shipTypeId, ItemKind.Ship);
    }

    public DogmaItem Make(long typeId, ItemKind kind, string flag = "", int quantity = 1)
    {
        var t = _sde.Types.GetValueOrDefault(typeId);
        var g = t is null ? null : _sde.Groups.GetValueOrDefault(t.GroupId);
        return new DogmaItem
        {
            TypeId = typeId,
            Kind = kind,
            GroupId = t?.GroupId ?? 0,
            CategoryId = g?.CategoryId ?? 0,
            Name = t?.Name ?? typeId.ToString(),
            Flag = flag,
            Quantity = quantity,
            Base = new Dictionary<int, double>(_dogma.TypeAttributes.GetValueOrDefault(typeId) ?? [])
        };
    }

    public DogmaItem AddModule(long typeId, string flag, ModuleState state, long? chargeTypeId)
    {
        var m = Make(typeId, ItemKind.Module, flag);
        m.State = state;
        if (chargeTypeId is { } c)
        {
            m.Charge = Make(c, ItemKind.Charge, flag);
            m.Charge.Module = m;
        }
        Modules.Add(m);
        return m;
    }

    public void AddDrone(long typeId, int quantity) => Drones.Add(Make(typeId, ItemKind.Drone, "DroneBay", quantity));

    public void AddSkill(long typeId, int level)
    {
        if (level <= 0) return;
        var s = Make(typeId, ItemKind.Skill);
        s.Base[SkillLevelAttribute] = level;
        Skills.Add(s);
    }

    public void AddImplant(long typeId) => Implants.Add(Make(typeId, ItemKind.Implant));

    // ---- Reactive Armor Hardener ----

    // Armor resonance attributes in EM, thermal, kinetic, explosive order
    private static readonly int[] ArmorResonances = [267, 270, 269, 268];
    // When two damage types took equal damage, the game picks donors in attribute-ID order: EM, explosive, kinetic, thermal
    private static readonly int[] DonorTieOrder = [0, 3, 2, 1];

    /// <summary>
    /// Let Reactive Armor Hardeners adapt to incoming damage (em, thermal, kinetic, explosive weights), as in
    /// game: every cycle the two damage types the ship took least of each give up the shift amount (6%), shared
    /// among the others, until the pattern repeats; the result is the average over that loop.
    /// </summary>
    public void AdaptReactiveHardeners(double[] incoming)
    {
        var rahs = Modules.Where(m => m.State >= ModuleState.Active && HasEffect(m, "adaptiveArmorHardener")).ToList();
        if (rahs.Count == 0 || incoming.Length != 4 || incoming.Sum() <= 0) return;

        double[] Read(DogmaItem rah) => ArmorResonances.Select(a => Base(rah, a)).ToArray();
        void Write(DogmaItem rah, double[] resos)
        {
            for (var i = 0; i < 4; i++) rah.Base[ArmorResonances[i]] = resos[i];
        }
        void Invalidate()
        {
            foreach (var item in All()) item.Cache.Clear();
        }
        string Key(IEnumerable<double[]> states) => string.Join("|", states.Select(r => string.Join(",", r.Select(v => Math.Round(v, 10)))));

        var history = new List<(string Key, double[][] States)>();
        var current = rahs.Select(Read).ToArray();
        history.Add((Key(current), current.Select(r => r.ToArray()).ToArray()));
        for (var cycle = 0; cycle < 200; cycle++)
        {
            Invalidate();
            var ship = ArmorResonances.Select(a => Get(Ship, a)).ToArray();
            var taken = Enumerable.Range(0, 4).Select(i => incoming[i] * ship[i]).ToArray();
            for (var r = 0; r < rahs.Count; r++)
            {
                var shift = Get(rahs[r], ResistanceShiftAmount) / 100;
                current[r] = NextResonances(current[r], taken, shift);
                Write(rahs[r], current[r]);
            }
            var key = Key(current);
            var seen = history.FindIndex(h => h.Key == key);
            if (seen >= 0)
            {
                Average(history.Skip(seen).Select(h => h.States).ToList());
                return;
            }
            history.Add((key, current.Select(r => r.ToArray()).ToArray()));
        }
        Average(history.Skip(history.Count / 2).Select(h => h.States).ToList()); // no loop: steady state over the second half

        void Average(List<double[][]> states)
        {
            for (var r = 0; r < rahs.Count; r++)
                Write(rahs[r], Enumerable.Range(0, 4).Select(i => states.Average(s => s[r][i])).ToArray());
            Invalidate();
        }
    }

    internal static double[] NextResonances(double[] resos, double[] taken, double shift)
    {
        var next = resos.ToArray();
        var donors = Math.Max(2, taken.Count(t => t <= 0));
        var recipients = 4 - donors;
        if (recipients == 0) return next;
        var order = DonorTieOrder.OrderBy(i => taken[i]).ToArray(); // stable: ties keep the game's order
        double transferred = 0;
        foreach (var i in order.Take(donors))
        {
            var give = Math.Round(Math.Min(shift, 1 - next[i]), 10);
            transferred += give;
            next[i] = Math.Round(next[i] + give, 10);
        }
        var limit = Math.Round(transferred / recipients, 10);
        var left = transferred;
        foreach (var i in order.Reverse())
        {
            var take = Math.Min(limit, Math.Min(next[i], left));
            left -= take;
            next[i] = Math.Round(next[i] - take, 10);
            if (left <= 0) break;
        }
        return next;
    }

    /// <summary>A booster: its main effect applies; side effects only when <paramref name="sideEffects"/>.</summary>
    public void AddBooster(long typeId, bool sideEffects = false)
    {
        var b = Make(typeId, ItemKind.Booster);
        b.SideEffects = sideEffects;
        Boosters.Add(b);
    }

    /// <summary>A system-wide effect (wormhole class effect, incursion, metaliminal storm…).</summary>
    public void AddSystemEffect(long typeId) => SystemEffects.Add(Make(typeId, ItemKind.SystemEffect));

    public List<DogmaItem> Boosters { get; } = [];
    public List<DogmaItem> SystemEffects { get; } = [];

    // ---- modifier wiring ----

    private IEnumerable<DogmaItem> All()
    {
        yield return Character;
        yield return Ship;
        foreach (var s in Skills) yield return s;
        foreach (var i in Implants) yield return i;
        foreach (var b in Boosters) yield return b;
        foreach (var x in SystemEffects) yield return x;
        if (Mode is not null) yield return Mode;
        foreach (var m in Modules)
        {
            yield return m;
            if (m.Charge is not null) yield return m.Charge;
        }
        foreach (var d in Drones) yield return d;
    }

    private IEnumerable<DogmaItem> LocatedIn(DogmaItem location) => location.Kind switch
    {
        ItemKind.Ship => Modules.Concat(Modules.Where(m => m.Charge is not null).Select(m => m.Charge!)),
        ItemKind.Character => Skills.Concat(Implants).Concat(Boosters),
        _ => []
    };

    private IEnumerable<DogmaItem> Owned() => Modules
        .Concat(Modules.Where(m => m.Charge is not null).Select(m => m.Charge!))
        .Concat(Drones);

    private bool Requires(DogmaItem item, long skill)
        => RequiredSkillAttributes.Any(a => item.Base.TryGetValue(a, out var v) && (long)v == skill);

    private bool EffectApplies(DogmaItem source, DogmaEffect effect) => effect.Category switch
    {
        _ when effect.Chance && !(source.Kind == ItemKind.Booster && source.SideEffects) => false, // booster side effects: opt-in
        0 => source.Kind != ItemKind.Module || source.State >= ModuleState.Online, // passive
        5 => source.Kind == ItemKind.Module && source.State == ModuleState.Overload, // overheated
        7 => source.Kind == ItemKind.SystemEffect,                                   // system-wide (wormholes…)
        4 => source.Kind == ItemKind.Module && source.State >= ModuleState.Online,  // online
        1 => source.Kind == ItemKind.Module && source.State >= ModuleState.Active,  // active
        _ => false // target, area, overload, dungeon, system: not applied to own fit
    };

    // Cargo expanders keep their ship velocity and structure drawbacks while fitted.
    private static bool PersistsWhileFitted(DogmaItem source, DogmaModifier mod)
        => source is { Kind: ItemKind.Module, GroupId: ExpandedCargoholdGroup }
            && mod.Domain == "shipID"
            && (mod.Modified, mod.Modifying) is (Velocity, VelocityMultiplier) or (HullHp, HullHpMultiplier);

    /// <summary>Resolve every modifier to its target items. Call after adding all items.</summary>
    public void Wire()
    {
        _modifiers.Clear();
        foreach (var item in All()) { item.Cache.Clear(); }
        foreach (var source in All())
        {
            if (source.Kind == ItemKind.Charge && source.Module?.State == ModuleState.Offline)
                continue;
            foreach (var effectId in _dogma.TypeEffects.GetValueOrDefault(source.TypeId) ?? [])
            {
                if (!_dogma.Effects.TryGetValue(effectId, out var effect)) continue;
                var applies = EffectApplies(source, effect);
                foreach (var mod in effect.Modifiers)
                {
                    if (!applies && !(source.State == ModuleState.Offline && PersistsWhileFitted(source, mod)))
                        continue;
                    // The skill's own level is set directly; skip the level bookkeeping effect
                    if (source.Kind == ItemKind.Skill && mod.Modified == SkillLevelAttribute)
                        continue;
                    var domain = mod.Domain switch
                    {
                        "itemID" => source,
                        "shipID" => Ship,
                        "charID" => Character,
                        "otherID" => source.Kind == ItemKind.Charge ? source.Module : source.Charge,
                        _ => null
                    };
                    if (domain is null)
                        continue;
                    var skill = mod.SkillTypeId == -1 ? source.TypeId : mod.SkillTypeId;
                    IEnumerable<DogmaItem> targets = mod.Func switch
                    {
                        "ItemModifier" => [domain],
                        "LocationModifier" => LocatedIn(domain),
                        "LocationGroupModifier" => LocatedIn(domain).Where(i => i.GroupId == mod.GroupId),
                        "LocationRequiredSkillModifier" => LocatedIn(domain).Where(i => skill is { } s && Requires(i, s)),
                        "OwnerRequiredSkillModifier" => Owned().Where(i => skill is { } s && Requires(i, s)),
                        _ => []
                    };
                    foreach (var target in targets)
                    {
                        var key = (target, mod.Modified);
                        if (!_modifiers.TryGetValue(key, out var list))
                            _modifiers[key] = list = [];
                        list.Add((source, mod));
                    }
                }
            }
        }
    }

    // ---- attribute evaluation ----

    public double Base(DogmaItem item, int attr)
        => item.Base.TryGetValue(attr, out var v) ? v : _dogma.Attributes.GetValueOrDefault(attr)?.Default ?? 0;

    /// <summary>Modified value of an attribute on an item.</summary>
    public double Get(DogmaItem item, int attr)
    {
        if (item.Cache.TryGetValue(attr, out var cached))
            return cached;
        if (!item.Evaluating.Add(attr))
            return Base(item, attr); // cycle guard
        try
        {
            var value = Base(item, attr);
            if (_modifiers.TryGetValue((item, attr), out var mods))
            {
                var stackable = _dogma.Attributes.GetValueOrDefault(attr)?.Stackable ?? true;
                foreach (var op in OperationOrder)
                {
                    var ofOp = mods.Where(m => m.Mod.Operation == op).ToList();
                    if (ofOp.Count == 0) continue;
                    var values = ofOp.Select(m => (m.Source, Value: Get(m.Source, m.Mod.Modifying))).ToList();
                    switch (op)
                    {
                        case -1:
                        case 7:
                            value = values[^1].Value;
                            break;
                        case 2:
                            value += values.Sum(v => v.Value);
                            break;
                        case 3:
                            value -= values.Sum(v => v.Value);
                            break;
                        default:
                            var factors = values.Select(v => (v.Source, Factor: op switch
                            {
                                1 or 5 => v.Value == 0 ? 1 : 1 / v.Value,
                                6 => 1 + v.Value / 100,
                                _ => v.Value
                            })).ToList();
                            value *= Combine(factors, penalize: !stackable && PenalizedOperations.Contains(op));
                            break;
                    }
                }
            }
            // CCP caps some attributes at another attribute of the item (resonances at 1.0: no negative resists)
            if (_dogma.Attributes.GetValueOrDefault(attr)?.MaxAttributeId is { } capAttr && capAttr != attr)
                value = Math.Min(value, Get(item, capAttr));
            item.Cache[attr] = value;
            return value;
        }
        finally
        {
            item.Evaluating.Remove(attr);
        }
    }

    /// <summary>Multiply factors; non-exempt ones diminish: the n-th strongest counts e^-((n/2.67)^2).</summary>
    private static double Combine(List<(DogmaItem Source, double Factor)> factors, bool penalize)
    {
        var result = 1.0;
        var penalized = new List<double>();
        foreach (var (source, f) in factors)
        {
            // Ship hulls, skills, implants, subsystems and tactical modes are never stacking-penalized
            if (penalize && source.Kind != ItemKind.Mode && !PenaltyExempt.Contains(source.CategoryId))
                penalized.Add(f);
            else
                result *= f;
        }
        foreach (var group in new[] { penalized.Where(f => f > 1).OrderByDescending(f => f), penalized.Where(f => f < 1).OrderBy(f => f) })
        {
            var i = 0;
            foreach (var f in group)
            {
                result *= 1 + (f - 1) * Math.Exp(-Math.Pow(i / 2.67, 2));
                i++;
            }
        }
        return result;
    }

    internal bool HasActiveTargetEffect(DogmaItem item)
        => (_dogma.TypeEffects.GetValueOrDefault(item.TypeId) ?? []).Any(e => _dogma.Effects.GetValueOrDefault(e)?.Category == 2);

    public bool HasEffect(DogmaItem item, string effectName)
        => (_dogma.TypeEffects.GetValueOrDefault(item.TypeId) ?? []).Any(e => _dogma.Effects.TryGetValue(e, out var ef) && ef.Name == effectName);
}
