using EveBoardComputer.Sde;

namespace EveBoardComputer.Dogma;

public enum ItemKind { Character, Ship, Module, Charge, Drone, Skill, Implant, Mode }

/// <summary>Module state: offline modules do nothing; online gives passive/online effects; active also applies active effects.</summary>
public enum ModuleState { Offline = 0, Online = 1, Active = 2 }

public sealed class DogmaItem
{
    public required long TypeId { get; init; }
    public required ItemKind Kind { get; init; }
    public long GroupId { get; init; }
    public long CategoryId { get; init; }
    public string Name { get; init; } = "";
    public string Flag { get; init; } = "";
    public ModuleState State { get; set; } = ModuleState.Active;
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

    // ---- modifier wiring ----

    private IEnumerable<DogmaItem> All()
    {
        yield return Character;
        yield return Ship;
        foreach (var s in Skills) yield return s;
        foreach (var i in Implants) yield return i;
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
        ItemKind.Character => Skills.Concat(Implants),
        _ => []
    };

    private IEnumerable<DogmaItem> Owned() => Modules
        .Concat(Modules.Where(m => m.Charge is not null).Select(m => m.Charge!))
        .Concat(Drones);

    private bool Requires(DogmaItem item, long skill)
        => RequiredSkillAttributes.Any(a => item.Base.TryGetValue(a, out var v) && (long)v == skill);

    private bool EffectApplies(DogmaItem source, DogmaEffect effect) => effect.Category switch
    {
        0 => source.Kind != ItemKind.Module || source.State >= ModuleState.Online, // passive
        4 => source.Kind == ItemKind.Module && source.State >= ModuleState.Online,  // online
        1 => source.Kind == ItemKind.Module && source.State >= ModuleState.Active,  // active
        _ => false // target, area, overload, dungeon, system: not applied to own fit
    };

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
                if (!_dogma.Effects.TryGetValue(effectId, out var effect) || !EffectApplies(source, effect))
                    continue;
                foreach (var mod in effect.Modifiers)
                {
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

    public bool HasEffect(DogmaItem item, string effectName)
        => (_dogma.TypeEffects.GetValueOrDefault(item.TypeId) ?? []).Any(e => _dogma.Effects.TryGetValue(e, out var ef) && ef.Name == effectName);
}
