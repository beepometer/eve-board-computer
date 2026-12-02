using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssModule(string Slot, double Cycle, double Cap, int Clip = 0, double Reload = 0,
    long? Charge = null, int? Loaded = null, int ChargesPerCycle = 1, double CrystalWear = 0, bool Crystal = false,
    AbyssWeapon? Weapon = null, int RepairLayer = -1, double Repair = 0, double LoadedRepair = 0,
    double Inject = 0, bool Prop = false, bool Hardener = false, double? UnchargedCap = null, double HeatDamage = 0,
    double ModuleHp = 40, double Web = 0, double WebRange = 0, double[]? AreaVolley = null, double AreaRange = 0, double Reactivation = 0, bool Assault = false, double WebFalloff = 0);

internal sealed record AbyssFit(double[] Hp, double[][] Resonance, double[][] PassiveResonance,
    double ShieldRecharge, double Cap, double CapRecharge, double NeutResonance, double WebResonance,
    double Speed, double PropSpeed, double Signature, double PropSignature, bool Mwd,
    double LockRange, double Scan, AbyssModule[] Modules, IReadOnlyDictionary<long, long> Cargo, string[] Gaps)
{
    public DroneWeaponReport[] Drones { get; init; } = [];
    public double DroneControl { get; init; }
    public string? Mode { get; init; }

    // Indexed by mode name. Each projection is evaluated with the same fit, skills and weather.
    public IReadOnlyDictionary<string, AbyssFit> Modes { get; init; } = new Dictionary<string, AbyssFit>();
    public IReadOnlyDictionary<string, AbyssModule> Hot { get; init; } = new Dictionary<string, AbyssModule>();
    public IReadOnlyDictionary<string, AbyssModule[]> Ammo { get; init; } = new Dictionary<string, AbyssModule[]>();
    public double? HotPropSpeed { get; init; }
    public double DampResonance { get; init; } = 1;
    public double DisruptionResonance { get; init; } = 1;
    public double VelocityTime { get; init; } = 1;
    public double PropVelocityTime { get; init; } = 1;
    public int LockSlots { get; init; } = 1;
    public string[] TankSlots { get; init; } = [];
    public Func<int, double[][]>? TankResonance { get; init; }

    internal double[][] Defenses(Func<string, bool> active)
    {
        if (TankSlots.Length == 0) return Resonance;
        var mask = 0;
        for (var i = 0; i < TankSlots.Length; i++)
            if (active(TankSlots[i])) mask |= 1 << i;
        return TankResonance!(mask);
    }

    internal AbyssModule? Module(string slot) => Modules.FirstOrDefault(m => m.Slot == slot);

    internal static AbyssFit Project(FitAnalysisService.PreparedFit prepared, FitEngine chosen, FitParser.ParsedFit parsed,
        AbyssWeather weather, IReadOnlyDictionary<long, int>? supplies)
    {
        var cargo = CargoFor(parsed, supplies);
        var initial = chosen.Modules.Where(m => m.State >= ModuleState.Active && m.Charge is null && FitCharges.UsesCharges(chosen, m))
            .Select(m => (m.Flag, Charge: cargo.Keys.Where(id => cargo[id] > 0 && prepared.Sde.Types.GetValueOrDefault(id) is { } t &&
                    prepared.Sde.Groups.GetValueOrDefault(t.GroupId)?.CategoryId == 8)
                .Select(id => chosen.Make(id, ItemKind.Charge)).FirstOrDefault(c => FitCharges.Compatible(chosen, m, c))?.TypeId))
            .Where(x => x.Charge.HasValue).ToDictionary(x => x.Flag, x => x.Charge);
        if (initial.Count > 0)
        {
            parsed = parsed with { Modules = parsed.Modules.Select(m => initial.TryGetValue(m.Flag, out var id)
                ? m with { ChargeTypeId = id, LoadedQuantity = 0 } : m).ToList() };
            chosen = prepared.Build(parsed, chosen.Mode?.TypeId);
        }
        var selected = Profile(chosen, prepared.Modes.FirstOrDefault(m => m.Value == chosen.Mode?.TypeId).Key);
        if (prepared.Modes.Count == 0) return selected;
        var modes = prepared.Modes.ToDictionary(m => m.Key,
            m => m.Value == chosen.Mode?.TypeId ? selected : Profile(prepared.Build(parsed, m.Value), m.Key));
        return selected with { Modes = modes };

        AbyssFit Profile(FitEngine engine, string? mode)
        {
            var cold = Read(engine, parsed, weather, supplies);
            var alternate = new Dictionary<string, List<AbyssModule>>();
            var weapons = cold.Modules.Where(m => m.Weapon is not null).ToDictionary(m => m.Slot);
            var candidates = cargo.Where(c => c.Value > 0 && prepared.Sde.Types.TryGetValue(c.Key, out var type)
                && prepared.Sde.Groups.GetValueOrDefault(type.GroupId)?.CategoryId == 8).Select(c => c.Key)
                .Concat(weapons.Values.Select(w => w.Charge).OfType<long>()).Distinct().Take(12);
            foreach (var id in candidates)
            {
                var charge = engine.Make(id, ItemKind.Charge);
                var selectedSlots = engine.Modules.Where(m => weapons.TryGetValue(m.Flag, out var weapon)
                    && weapon.Charge != id && FitCharges.Compatible(engine, m, charge)).Select(m => m.Flag).ToHashSet();
                if (selectedSlots.Count == 0) continue;
                var changed = parsed with
                {
                    Modules = parsed.Modules.Select(m => selectedSlots.Contains(m.Flag)
                        ? m with { ChargeTypeId = id, LoadedQuantity = null } : m).ToList()
                };
                var projection = Read(prepared.Build(changed, engine.Mode?.TypeId), changed, weather, supplies);
                foreach (var m in projection.Modules.Where(m => selectedSlots.Contains(m.Slot) && m.Weapon is not null && m.Clip > 0))
                {
                    if (!alternate.TryGetValue(m.Slot, out var list)) alternate[m.Slot] = list = [];
                    list.Add(m);
                }
            }

            var heated = engine.Modules.Where(m => m.State == ModuleState.Active &&
                engine.Get(m, 1211) > 0 && cold.Module(m.Flag) is { } spec &&
                (spec.Weapon is not null || spec.RepairLayer >= 0 || spec.Prop || spec.Web != 0)).ToArray();
            foreach (var m in heated) m.State = ModuleState.Overload;
            if (heated.Length > 0) engine.Wire();
            var hot = heated.Length > 0 ? Read(engine, parsed, weather, supplies) : cold;
            foreach (var m in heated) m.State = ModuleState.Active;
            if (heated.Length > 0) engine.Wire();
            return cold with
            {
                Mode = mode, HotPropSpeed = hot.PropSpeed,
                Hot = hot.Modules.Where(m => heated.Any(h => h.Flag == m.Slot)).ToDictionary(m => m.Slot),
                Ammo = alternate.ToDictionary(a => a.Key, a => a.Value.ToArray())
            };
        }
    }

    private static Func<int, double[][]> ResistanceStates(FitEngine engine, AbyssWeather weather, AbyssFit fit)
    {
        var switches = fit.Modules.Where(m => m.Hardener).Select(m => engine.Modules.Single(e => e.Flag == m.Slot)).ToArray();
        var states = switches.Select(m => m.State).ToArray();
        var cache = new Dictionary<int, double[][]> { [0] = fit.PassiveResonance };
        cache[(1 << switches.Length) - 1] = fit.Resonance;
        return mask =>
        {
            lock (engine)
            {
                if (cache.TryGetValue(mask, out var known)) return known;
                for (var i = 0; i < switches.Length; i++)
                    switches[i].State = (mask & (1 << i)) != 0 ? states[i] : ModuleState.Online;
                try
                {
                    engine.Wire();
                    return cache[mask] = FitStats.Layers.Select(l =>
                        l.Res.Select(a => weather.Apply(a, engine.Get(engine.Ship, a))).ToArray()).ToArray();
                }
                finally
                {
                    for (var i = 0; i < switches.Length; i++) switches[i].State = states[i];
                    engine.Wire();
                }
            }
        };
    }

    internal static AbyssModule Overloaded(AbyssModule selected, AbyssModule cold, AbyssModule hot)
    {
        if (selected.Charge == hot.Charge) return hot;
        if (selected.Weapon is not { } active || cold.Weapon is not { } baseWeapon || hot.Weapon is not { } hotWeapon)
            return selected;
        // Charge multipliers are already in the selected weapon. Apply the module's heat ratios to it.
        var cycle = ApplyRatio(selected.Cycle, baseWeapon.Cycle, hotWeapon.Cycle);
        var app = active.Application;
        var normal = baseWeapon.Application;
        var heated = hotWeapon.Application;
        return selected with
        {
            Cycle = cycle, HeatDamage = hot.HeatDamage,
            Weapon = active with
            {
                Cycle = cycle,
                Volley = active.Volley.Select(d => ApplyRatio(d, baseWeapon.Volley.Sum(), hotWeapon.Volley.Sum())).ToArray(),
                Application = app with
                {
                    OptimalM = ApplyRatio(app.OptimalM, normal.OptimalM, heated.OptimalM),
                    FalloffM = ApplyRatio(app.FalloffM, normal.FalloffM, heated.FalloffM),
                    Tracking = ApplyRatio(app.Tracking, normal.Tracking, heated.Tracking)
                }
            }
        };

        static double ApplyRatio(double value, double normal, double heated) => normal > 0 ? value * heated / normal : value;
    }

    private static readonly int[] FitGroups =
        [1298, 1299, 1300, 1301, 1872, 1879, 1880, 1881, 2065, 2396, 2476, 2477, 2478, 2479, 2480, 2481, 2482, 2483, 2484, 2485];
    private static readonly int[] FitTypes =
        [1302, 1303, 1304, 1305, 1944, 2103, 2463, 2486, 2487, 2488, 2758, 5948];

    internal static void Validate(FitAnalysisService.PreparedFit prepared, FitEngine engine, FitParser.ParsedFit fit,
        IReadOnlyDictionary<long, int>? supplies = null)
    {
        var hull = engine.Ship;
        double H(int attr) => engine.Get(hull, attr);
        double M(DogmaItem m, int attr) => engine.Get(m, attr);
        var all = engine.Modules;
        var online = all.Where(m => m.State >= ModuleState.Online).ToArray();
        void Check(bool legal, string constraint)
        {
            if (!legal) throw new AbyssInputException("illegal_fit", "fit", constraint);
        }
        Check(online.Sum(m => M(m, 50)) <= H(48) + 1e-6, "cpu");
        Check(online.Sum(m => M(m, 30)) <= H(11) + 1e-6, "powergrid");
        Check(all.Where(m => m.Flag.StartsWith("RigSlot")).Sum(m => M(m, 1153)) <= H(1132), "calibration");
        Check(all.Count(m => m.Flag.StartsWith("HiSlot")) <= H(14), "high_slots");
        Check(all.Count(m => m.Flag.StartsWith("MedSlot")) <= H(13), "mid_slots");
        Check(all.Count(m => m.Flag.StartsWith("LoSlot")) <= H(12), "low_slots");
        Check(all.Count(m => m.Flag.StartsWith("RigSlot")) <= H(1137), "rig_slots");
        Check(all.Count(m => engine.HasEffect(m, "turretFitted")) <= H(102), "turret_hardpoints");
        Check(all.Count(m => engine.HasEffect(m, "launcherFitted")) <= H(101), "launcher_hardpoints");
        Check(!all.Any(m => m.Flag.StartsWith("RigSlot") && M(m, 1547) > 0 && M(m, 1547) != H(1547)), "rig_size");
        foreach (var m in all)
        {
            if (m.Charge is { } charge && !FitCharges.Compatible(engine, m, charge))
                throw new AbyssInputException("illegal_fit", "fit", $"{charge.Name} / {m.Name}");
            var groups = FitGroups.Where(m.Base.ContainsKey).Select(a => M(m, a)).Where(g => g > 0).ToArray();
            var types = FitTypes.Where(m.Base.ContainsKey).Select(a => M(m, a)).Where(t => t > 0).ToArray();
            if (groups.Length > 0 || types.Length > 0)
                Check(groups.Contains(hull.GroupId) || types.Contains(hull.TypeId), m.Name);
            if (M(m, 1544) is > 0 and var limit)
                Check(all.Count(other => other.GroupId == m.GroupId) <= limit, m.Name);
        }
        var cargo = CargoFor(fit, supplies);
        double Volume(long id) => prepared.Sde.Types.GetValueOrDefault(id)?.Volume ?? 0;
        Check(cargo.Sum(stack => stack.Value * Volume(stack.Key)) <= H(38) + 1e-6, "cargo_volume");
        Check(fit.Drones.Sum(d => d.Quantity * Volume(d.TypeId)) <= H(283) + 1e-6, "drone_bay");

        var skills = engine.Skills.ToDictionary(s => s.TypeId, s => (int)M(s, 280));
        var planner = new SkillPlanner(prepared.Sde);
        var levels = new SkillLevels(skills, skills, []);
        foreach (var id in fit.Modules.SelectMany(m => m.ChargeTypeId is { } c ? new[] { m.TypeId, c } : [m.TypeId])
            .Concat(fit.Drones.Select(d => d.TypeId)).Concat(engine.Implants.Select(i => i.TypeId))
            .Append(fit.ShipTypeId).Distinct())
            if (planner.MissingFor(id, levels).Count > 0)
                throw new AbyssInputException("missing_skills", "fit", prepared.Sde.TypeName(id));
    }

    internal static AbyssFit Read(FitEngine engine, FitParser.ParsedFit parsed, AbyssWeather weather,
        IReadOnlyDictionary<long, int>? supplies)
    {
        var ship = engine.Ship;
        double G(DogmaItem item, int attr) => engine.Get(item, attr);
        double S(int attr) => weather.Apply(attr, G(ship, attr));
        var cargo = CargoFor(parsed, supplies);

        var stats = FitStats.Compute(engine, null, simulateCap: false);
        var weapons = stats.Damage.Weapons.ToDictionary(w => w.Slot);
        var modules = new List<AbyssModule>();
        var gaps = new HashSet<string>();
        if (engine.Boosters.Count > 0) gaps.Add("drug_duration");
        if (engine.Drones.Count > 0)
        {
            if (stats.Damage.DroneWeapons.Count == 0) gaps.Add("drone_weapon_unassessed");
            else gaps.Add("drone_aggro_and_losses");
            if (stats.Damage.DroneWeapons.Any(d => d.TravelSpeed <= 0 || d.OrbitM <= 0))
                gaps.Add("drone_movement_dogma");
        }
        foreach (var m in engine.Modules.Where(m => m.State >= ModuleState.Active))
        {
            double M(int attr) => G(m, attr);
            bool Has(string effect) => engine.HasEffect(m, effect);
            if (Has("energyNosferatuFalloff"))
            {
                // NPC capacitor available to drain is unknown. Grant no energy without that state.
                gaps.Add("nosferatu_npc_capacitor");
                continue;
            }
            double C(int attr) => m.Charge is { } charge ? G(charge, attr) : 0;
            var p = parsed.Modules.First(item => item.Flag == m.Flag);
            var chargeId = m.Charge?.TypeId;
            var cycle = M(73) / 1000;
            var cap = Math.Max(0, M(6));
            double? unchargedCap = null;
            int clip = 0;
            var reload = M(1795) / 1000;
            var perCycle = Math.Max(1, (int)M(56));
            var volume = C(161);
            double wear = 0;
            var crystal = m.Charge?.GroupId is 86 or 374 or 375;
            double repair = 0, loadedRepair = 0, inject = 0;
            int repairLayer = -1;
            bool prop = Has("moduleBonusAfterburner") || Has("moduleBonusMicrowarpdrive");
            var assault = Has("moduleBonusAssaultDamageControl");
            var hardener = assault || Has("modifyActiveShieldResonancePostPercent") ||
                Has("modifyActiveArmorResonancePostPercent") || Has("adaptiveArmorHardener");
            if (Has("adaptiveArmorHardener")) gaps.Add("reactive_adaptation");
            if (m.Charge is not null)
            {
                clip = volume > 0 ? (int)Math.Floor(M(38) / volume + 1e-8) : 0;
                if (Has("powerBooster")) inject = C(67);
                if (crystal)
                {
                    clip = 1;
                    perCycle = 1;
                    wear = C(786) > 0 ? C(783) * C(784) : 0;
                    if (wear > 0) gaps.Add("crystal_wear_variance");
                }
            }
            if (Has("powerBooster") && (inject <= 0 || clip == 0 ||
                p.LoadedQuantity is <= 0 && cargo.GetValueOrDefault(chargeId!.Value) <= 0))
            {
                gaps.Add("injector_unloaded");
                continue;
            }

            AbyssWeapon? weapon = null;
            if (weapons.TryGetValue(m.Flag, out var w) && w.Application is { } app)
            {
                cycle = w.CycleSeconds;
                if (!app.Missile) app = app with
                {
                    OptimalM = app.OptimalM * weather.TurretRange,
                    FalloffM = app.FalloffM * weather.TurretRange
                };
                weapon = new(w.DamageByType, cycle, app, app.Missile && w.ChainTargets == 0 ? C(37) : 0,
                    w.Spool, w.ChainRangeM, w.ChainTargets);
                if (w.ChainTargets > 0) gaps.Add("vorton_chain_geometry");
                if (chargeId is not null && clip == 0) gaps.Add("magazine_dogma");
            }
            else if (Has("turretFitted") || Has("launcherFitted") || Has("ChainLightning"))
            {
                gaps.Add("weapon_unassessed");
                continue;
            }

            if (Has("armorRepair") || Has("fueledArmorRepair"))
            {
                (repairLayer, repair) = (1, M(84));
                if (Has("fueledArmorRepair") && chargeId == 28668) loadedRepair = repair * M(1886);
            }
            if (Has("shieldBoosting") || Has("fueledShieldBoosting"))
            {
                (repairLayer, repair) = (0, M(68));
                if (Has("fueledShieldBoosting") && m.Charge is { } boosterCharge)
                {
                    loadedRepair = repair;
                    m.Charge = null;
                    try
                    {
                        engine.Wire();
                        unchargedCap = Math.Max(0, M(6));
                    }
                    finally
                    {
                        m.Charge = boosterCharge;
                        engine.Wire();
                    }
                }
            }
            if (Has("structureRepair")) (repairLayer, repair) = (2, M(83));

            var web = Has("remoteWebifierFalloff") ? M(20) : 0;
            double[]? area = Has("empWave") ? [M(114), M(118), M(117), M(116)] : null;
            var targeted = engine.HasActiveTargetEffect(m);
            var supportedTarget = weapon is not null || web != 0;
            if (targeted && !supportedTarget) gaps.Add("targeted_module_unassessed");
            if (cycle > 0 && (supportedTarget || area is not null || repair > 0 || inject > 0 || prop || hardener))
                modules.Add(new(m.Flag, cycle, cap, clip, reload, chargeId,
                    p.LoadedQuantity is { } loaded ? (int)Math.Min(loaded, clip) : clip,
                    perCycle, wear, crystal, weapon, repairLayer, repair, loadedRepair, inject, prop, hardener, unchargedCap, M(1211), M(9),
                    web, web != 0 ? M(54) : 0, area, area is not null ? M(99) : 0,
                    Math.Max(0, M(669) / 1000), assault, web != 0 ? M(158) : 0));
        }

        var hp = FitStats.Layers.Select(l => S(l.Hp)).ToArray();
        double[][] Resonance() => FitStats.Layers.Select(l => l.Res.Select(S).ToArray()).ToArray();
        var resonance = Resonance();
        // Fit a separate online state before evaluating any cap-dependent tank dropout.
        var hardeners = engine.Modules.Where(m => modules.Any(a => a.Slot == m.Flag && a.Hardener)).ToArray();
        var states = hardeners.Select(m => m.State).ToArray();
        foreach (var m in hardeners) m.State = ModuleState.Online;
        if (hardeners.Length > 0) engine.Wire();
        var passive = Resonance();
        for (var i = 0; i < hardeners.Length; i++) hardeners[i].State = states[i];
        if (hardeners.Length > 0) engine.Wire();

        var speed = S(37);
        double ResonanceOrUnity(int attribute) => ship.Base.ContainsKey(attribute) || G(ship, attribute) > 0
            ? G(ship, attribute) : 1;
        var velocityTime = Math.Max(.25, stats.Navigation.AlignTimeSeconds / -Math.Log(.25));
        var propVelocityTime = Math.Max(.25, (stats.Navigation.AlignWithPropSeconds ?? stats.Navigation.AlignTimeSeconds) / -Math.Log(.25));
        var projection = new AbyssFit(hp, resonance, passive, G(ship, 479) / 1000, G(ship, 482), S(55) / 1000,
            G(ship, 2045), G(ship, 2115), speed, weather.Apply(37, stats.Navigation.Speed()),
            G(ship, 552), stats.Navigation.SignatureWithPropM ?? G(ship, 552),
            stats.Navigation.PropModule?.Contains("Microwarpdrive", StringComparison.OrdinalIgnoreCase) == true,
            G(ship, 76), S(564), [.. modules], cargo, [.. gaps.Order()])
        {
            DampResonance = ResonanceOrUnity(2112), DisruptionResonance = ResonanceOrUnity(2113),
            VelocityTime = velocityTime, PropVelocityTime = propVelocityTime,
            LockSlots = Math.Max(1, (int)stats.Targeting.MaxTargets),
            DroneControl = G(engine.Character, 458),
            Drones = stats.Damage.DroneWeapons.Select(d => d with
            {
                // The velocity beacon modifies maxVelocity (37). Drone cruise speed is a separate attribute (508).
                TravelSpeed = weather.Apply(37, d.TravelSpeed),
                Application = d.Application with { OptimalM = d.Application.OptimalM * weather.TurretRange,
                    FalloffM = d.Application.FalloffM * weather.TurretRange }
            }).ToArray()
        };
        return projection with
        {
            TankSlots = hardeners.Select(m => m.Flag).ToArray(),
            TankResonance = hardeners.Length > 0 ? ResistanceStates(engine, weather, projection) : null
        };
    }

    internal static Dictionary<long, long> CargoFor(FitParser.ParsedFit parsed, IReadOnlyDictionary<long, int>? supplies)
    {
        var cargo = new Dictionary<long, long>(parsed.Cargo);
        if (supplies is not null)
            foreach (var (id, count) in supplies)
                cargo[id] = count;
        return cargo;
    }
}

internal sealed class AbyssInputException(string code, string? argument = null, string? item = null, object? allowed = null)
    : ToolUserException(code)
{
    public object Payload => new { verdict = "error", code = Message, field = argument, item, allowed };
}
