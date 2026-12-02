namespace EveBoardComputer.Dogma;

/// <summary>Turns an engine-evaluated fit into the numbers players use: fitting, tank, capacitor, damage, speed, targeting.</summary>
public static class FitStats
{
    // Attribute IDs
    private const int Cpu = 50, Power = 30, CpuOutput = 48, PowerOutput = 11, Calibration = 1153, CalibrationOutput = 1132;
    private const int HiSlots = 14, MedSlots = 13, LowSlots = 12, RigSlots = 1137, Turrets = 102, Launchers = 101;
    private const int ShieldHp = 263, ArmorHp = 265, HullHp = 9, ShieldRecharge = 479;
    private const int CapCapacity = 482, CapRecharge = 55, CapNeed = 6, Duration = 73, RateOfFire = 51, CapacitorBonus = 67, ModuleCapacity = 38, ChargeVolume = 161, ReloadTime = 1795;
    private const int DamageMultiplier = 64, MissileDamageMultiplier = 212;
    private const int Em = 114, Explosive = 116, Kinetic = 117, Thermal = 118;
    private const int Velocity = 37, Mass = 4, Agility = 70, Signature = 552, WarpBase = 1281, WarpMultiplier = 600;
    private const int LockRange = 76, ScanRes = 564, MaxTargets = 192, Optimal = 54, Falloff = 158, Tracking = 160, ExplosionDelay = 281;
    private const int ExplosionVelocity = 653, ExplosionRadius = 654, DamageReductionFactor = 1353, OptimalSigRadius = 620;
    private const int SpeedFactor = 20, SpeedBoostFactor = 567, MassAddition = 796, SignatureBonus = 554;
    private const int DroneBandwidth = 1271, DroneBandwidthUsed = 1272, MaxActiveDrones = 352;
    private const int ArmorRepairAmount = 84, ShieldBoostAmount = 68, HullRepairAmount = 83;
    private const long TargetManagement = 3429, AdvancedTargetManagement = 3430;
    private const int SkillLevel = 280;
    private const int ChargesPerCycle = 56, LoadedArmorRepairMultiplier = 1886;
    private const long NaniteRepairPaste = 28668;

    internal static readonly (string Layer, int Hp, int[] Res)[] Layers =
    [
        ("shield", ShieldHp, [271, 274, 273, 272]), // em, thermal, kinetic, explosive resonance
        ("armor", ArmorHp, [267, 270, 269, 268]),
        ("hull", HullHp, [113, 110, 109, 111]),
    ];

    /// <summary>Damage profile weights in the order em, thermal, kinetic, explosive.</summary>
    public static FitReport Compute(FitEngine e, double[]? profile = null) => Compute(e, profile, simulateCap: true);

    internal static FitReport Compute(FitEngine e, double[]? profile, bool simulateCap)
    {
        // (tactical mode effects are applied by the engine like any other modifier source)
        var ship = e.Ship;
        var online = e.Modules.Where(m => m.State >= ModuleState.Online).ToList();
        var active = e.Modules.Where(m => m.State >= ModuleState.Active).ToList();
        double G(DogmaItem i, int a) => e.Get(i, a);
        var weights = Normalize(profile ?? [0.25, 0.25, 0.25, 0.25]);

        // --- fitting ---
        var fitting = new FittingReport(
            Cpu: $"{online.Sum(m => G(m, Cpu)):0.#} / {G(ship, CpuOutput):0.#}",
            Powergrid: $"{online.Sum(m => G(m, Power)):0.#} / {G(ship, PowerOutput):0.#}",
            Calibration: $"{e.Modules.Where(m => m.Flag.StartsWith("RigSlot")).Sum(m => G(m, Calibration)):0} / {G(ship, CalibrationOutput):0}",
            CpuOk: online.Sum(m => G(m, Cpu)) <= G(ship, CpuOutput) + 1e-6,
            PowergridOk: online.Sum(m => G(m, Power)) <= G(ship, PowerOutput) + 1e-6,
            Slots: new SlotsReport(
                High: $"{e.Modules.Count(m => m.Flag.StartsWith("HiSlot"))} / {G(ship, HiSlots):0}",
                Mid: $"{e.Modules.Count(m => m.Flag.StartsWith("MedSlot"))} / {G(ship, MedSlots):0}",
                Low: $"{e.Modules.Count(m => m.Flag.StartsWith("LoSlot"))} / {G(ship, LowSlots):0}",
                Rig: $"{e.Modules.Count(m => m.Flag.StartsWith("RigSlot"))} / {G(ship, RigSlots):0}",
                Turrets: $"{e.Modules.Count(m => e.HasEffect(m, "turretFitted"))} / {G(ship, Turrets):0}",
                Launchers: $"{e.Modules.Count(m => e.HasEffect(m, "launcherFitted"))} / {G(ship, Launchers):0}"));

        // --- tank ---
        double totalEhp = 0, totalHp = 0;
        var layers = Layers.Select(l =>
        {
            var hp = G(ship, l.Hp);
            var res = l.Res.Select(r => G(ship, r)).ToArray();
            var avg = res.Zip(weights, (r, w) => r * w).Sum();
            var ehp = avg > 0 ? hp / avg : hp;
            totalEhp += ehp;
            totalHp += hp;
            return new LayerReport(l.Layer, Math.Round(hp), new DamageSplit(Pct(res[0]), Pct(res[1]), Pct(res[2]), Pct(res[3])), Math.Round(ehp));
        }).ToList();

        double Factor(string layer) => layers.First(x => x.Layer == layer) is var l && l.Hp > 0 ? l.Ehp / l.Hp : 1;
        double armorRep = 0, armorBurst = 0;
        var hasLoadedArmorRepairer = false;
        foreach (var m in active)
        {
            var ancillary = e.HasEffect(m, "fueledArmorRepair");
            if (!ancillary && !e.HasEffect(m, "armorRepair")) continue;
            var cycle = Seconds(e, m, Duration);
            var amount = G(m, ArmorRepairAmount);
            if (ancillary && m.Charge is { TypeId: NaniteRepairPaste } paste && G(paste, ChargeVolume) is > 0 and var volume)
            {
                var perCycle = Math.Max(1, G(m, ChargesPerCycle));
                var clip = Math.Floor(G(m, ModuleCapacity) / (volume * perCycle) + 1e-9);
                if (clip >= 1)
                {
                    var loaded = amount * G(m, LoadedArmorRepairMultiplier);
                    var reload = G(m, ReloadTime) / 1000;
                    armorBurst += loaded / cycle;
                    armorRep += loaded * clip / (cycle * clip + reload);
                    hasLoadedArmorRepairer = true;
                    continue;
                }
            }
            armorBurst += amount / cycle;
            armorRep += amount / cycle;
        }
        double shieldRep = 0, shieldBurst = 0;
        var hasLoadedShieldBooster = false;
        foreach (var m in active)
        {
            var ancillary = e.HasEffect(m, "fueledShieldBoosting");
            if (!ancillary && !e.HasEffect(m, "shieldBoosting")) continue;
            var cycle = Seconds(e, m, Duration);
            var amount = G(m, ShieldBoostAmount);
            shieldBurst += amount / cycle;
            if (ancillary && m.Charge is { } charge && G(charge, ChargeVolume) is > 0 and var volume)
            {
                var perCycle = Math.Max(1, G(m, ChargesPerCycle));
                var clip = Math.Floor(G(m, ModuleCapacity) / (volume * perCycle) + 1e-9);
                if (clip >= 1)
                {
                    shieldRep += amount * clip / (cycle * clip + G(m, ReloadTime) / 1000);
                    hasLoadedShieldBooster = true;
                    continue;
                }
            }
            shieldRep += amount / cycle;
        }
        var hullRep = active.Where(m => e.HasEffect(m, "structureRepair")).Sum(m => G(m, HullRepairAmount) / Seconds(e, m, Duration));
        var shieldRechargeSeconds = G(ship, ShieldRecharge) / 1000;
        var passive = shieldRechargeSeconds > 0 ? 2.5 * G(ship, ShieldHp) / shieldRechargeSeconds : 0;

        // --- capacitor ---
        var capacity = G(ship, CapCapacity);
        var tau = G(ship, CapRecharge) / 1000;
        // Event simulation: every active module cycling, boosters with their clip and reload
        var capModules = new List<CapSim.Module>();
        foreach (var m in active)
        {
            var weapon = e.HasEffect(m, "turretFitted") || e.HasEffect(m, "launcherFitted");
            var cycle = weapon ? G(m, RateOfFire) / 1000 : Seconds(e, m, Duration);
            if (cycle <= 0) continue;
            if (m.Charge is not null && e.HasEffect(m, "powerBooster"))
            {
                var volume = G(m.Charge, ChargeVolume);
                var clip = volume > 0 ? (int)Math.Floor(G(m, ModuleCapacity) / volume + 1e-9) : 0;
                var reload = G(m, ReloadTime) is > 0 and var r ? r / 1000 : 10;
                capModules.Add(new CapSim.Module(cycle, -G(m.Charge, CapacitorBonus), Math.Max(clip, 1), reload));
            }
            else if (G(m, CapNeed) is > 0 and var need)
                capModules.Add(new CapSim.Module(cycle, need, 0, 0));
        }
        var usage = capModules.Where(c => !c.Injector).Sum(c => c.Need / c.Duration);
        var boosters = capModules.Where(c => c.Injector).Sum(c => -c.Need * Math.Max(c.Clip, 1) / (c.Duration * Math.Max(c.Clip, 1) + c.Reload));
        var peak = tau > 0 ? 2.5 * capacity / tau : 0;
        var sim = simulateCap ? CapSim.Run(capacity, tau, capModules) : new CapSim.Result(false, 0, 0);
        var cap = new CapacitorReport(Math.Round(capacity), Math.Round(tau, 1), Math.Round(peak, 1), Math.Round(usage, 1), boosters > 0 ? Math.Round(boosters, 1) : null,
            sim.Stable, sim.Stable ? sim.StablePct : 0.0, sim.Stable ? null : Clock(sim.LastsSeconds));

        // --- damage ---
        var weaponsOut = new List<WeaponReport>();
        double dps = 0, volley = 0;
        var byType = new double[4];
        foreach (var m in active)
        {
            var turret = e.HasEffect(m, "turretFitted");
            var launcher = e.HasEffect(m, "launcherFitted");
            if ((!turret && !launcher) || m.Charge is null) continue;
            var c = m.Charge;
            var mult = turret ? G(m, DamageMultiplier) : G(e.Character, MissileDamageMultiplier);
            double[] dmg = [G(c, Em) * mult, G(c, Thermal) * mult, G(c, Kinetic) * mult, G(c, Explosive) * mult];
            var cycle = G(m, RateOfFire) / 1000;
            if (cycle <= 0) continue;
            var v = dmg.Sum();
            volley += v;
            dps += v / cycle;
            for (var i = 0; i < 4; i++) byType[i] += dmg[i] / cycle;
            var vorton = e.HasEffect(m, "ChainLightning");
            var application = vorton
                ? new WeaponApplication(true, 0, 0, 0, 0, G(m, Optimal), G(m, ExplosionRadius), G(m, ExplosionVelocity), G(m, DamageReductionFactor))
                : turret
                    ? new WeaponApplication(false, G(m, Optimal), G(m, Falloff), G(m, Tracking), G(m, OptimalSigRadius), 0, 0, 0, 0)
                    : new WeaponApplication(true, 0, 0, 0, 0, G(c, Velocity) * G(c, ExplosionDelay) / 1000, G(c, ExplosionRadius), G(c, ExplosionVelocity), G(c, DamageReductionFactor));
            weaponsOut.Add(new WeaponReport(m.Name, c.Name, Math.Round(v / cycle, 1), Math.Round(v),
                application.Missile ? $"{application.FlightRangeM / 1000:0.#} km"
                    : $"{application.OptimalM / 1000:0.#} km + {application.FalloffM / 1000:0.#} km falloff, tracking {application.Tracking:0.###}")
            {
                DamageByType = dmg, CycleSeconds = cycle, Slot = m.Flag, Application = application,
                Spool = e.HasEffect(m, "targetDisintegratorAttack") ? WeaponSpool.Read(attr => G(m, attr)) : default,
                ChainRangeM = vorton ? G(m, 3036) : 0,
                ChainTargets = vorton ? (int)G(m, 3037) : 0
            });
        }

        // Optimize the evaluated DPS over the ship's bandwidth and the pilot's control slots.
        var drones = e.Drones.Select(d =>
        {
            var mult = G(d, DamageMultiplier);
            double[] damage = [G(d, Em) * mult, G(d, Thermal) * mult, G(d, Kinetic) * mult, G(d, Explosive) * mult];
            return new DroneCandidate(d, G(d, DroneBandwidthUsed), G(d, RateOfFire) / 1000, damage);
        });
        var flight = BestDroneFlight(drones, G(ship, DroneBandwidth), (int)Math.Max(0, G(e.Character, MaxActiveDrones)));
        double droneDps = 0, droneVolley = 0;
        var launched = new List<string>();
        var droneWeapons = new List<DroneWeaponReport>();
        foreach (var (drone, count) in flight)
        {
            droneVolley += drone.Volley * count;
            droneDps += drone.Dps * count;
            if (drone.Cycle > 0)
                for (var i = 0; i < 4; i++) byType[i] += drone.Damage[i] / drone.Cycle * count;
            launched.AddRange(Enumerable.Repeat(drone.Item.Name, count));
            var d = drone.Item;
            if (drone.Dps > 0)
                droneWeapons.Add(new(d.Name, count, drone.Damage, drone.Cycle,
                    new(false, G(d, Optimal), G(d, Falloff), G(d, Tracking), G(d, OptimalSigRadius), 0, 0, 0, 0),
                    G(d, Velocity), G(d, 508), G(d, 416), G(d, Mass) * G(d, Agility) / 1_000_000));
        }

        // --- navigation (propulsion modules are hard-coded in the client) ---
        var mass = G(ship, Mass);
        var velocity = G(ship, Velocity);
        var signature = G(ship, Signature);
        var prop = active.FirstOrDefault(m => e.HasEffect(m, "moduleBonusMicrowarpdrive") || e.HasEffect(m, "moduleBonusAfterburner"));
        double? propVelocity = null;
        if (prop is not null)
        {
            var propMass = mass + G(prop, MassAddition);
            propVelocity = velocity * (1 + G(prop, SpeedFactor) / 100 * G(prop, SpeedBoostFactor) / propMass);
            if (e.HasEffect(prop, "moduleBonusMicrowarpdrive"))
                signature *= 1 + G(prop, SignatureBonus) / 100;
            mass = propMass;
        }
        var align = -Math.Log(0.25) * G(ship, Mass) * G(ship, Agility) / 1_000_000;

        return new FitReport(
            Ship: ship.Name,
            Fitting: fitting,
            Tank: new TankReport(
                Ehp: Math.Round(totalEhp),
                Hp: Math.Round(totalHp),
                Profile: profile is null ? "omni (equal damage)" : $"em {weights[0]:P0} / th {weights[1]:P0} / kin {weights[2]:P0} / exp {weights[3]:P0}",
                Layers: layers,
                // Where the Reactive Armor Hardener settles against this damage
                ReactiveHardener: e.Modules.Where(m => m.State >= ModuleState.Active && e.HasEffect(m, "adaptiveArmorHardener"))
                    .Select(m => new DamageSplit(Math.Round((1 - G(m, 267)) * 100, 1), Math.Round((1 - G(m, 270)) * 100, 1), Math.Round((1 - G(m, 269)) * 100, 1), Math.Round((1 - G(m, 268)) * 100, 1)))
                    .FirstOrDefault(),
                ActiveRepEhpPerSecond: Math.Round(armorRep * Factor("armor") + shieldRep * Factor("shield") + hullRep * Factor("hull"), 1),
                ArmorRepHpPerSecond: armorRep > 0 ? Math.Round(armorRep, 1) : null,
                ShieldBoostHpPerSecond: shieldRep > 0 ? Math.Round(shieldRep, 1) : null,
                PassiveShieldRegenEhpPerSecond: Math.Round(passive * Factor("shield"), 1))
            {
                BurstRepEhpPerSecond = hasLoadedArmorRepairer || hasLoadedShieldBooster
                    ? Math.Round(armorBurst * Factor("armor") + shieldBurst * Factor("shield") + hullRep * Factor("hull"), 1)
                    : null,
                ArmorBurstRepHpPerSecond = hasLoadedArmorRepairer ? Math.Round(armorBurst, 1) : null,
                ShieldBurstBoostHpPerSecond = hasLoadedShieldBooster ? Math.Round(shieldBurst, 1) : null
            },
            Capacitor: cap,
            Damage: new DamageReport(
                Dps: Math.Round(dps + droneDps, 1),
                WeaponDps: Math.Round(dps, 1),
                DroneDps: droneDps > 0 ? Math.Round(droneDps, 1) : null,
                Volley: Math.Round(volley + droneVolley), // weapons + launched drones, as Pyfa counts it
                WeaponVolley: droneVolley > 0 ? Math.Round(volley) : null,
                ByTypeDps: new DamageSplit(Math.Round(byType[0], 1), Math.Round(byType[1], 1), Math.Round(byType[2], 1), Math.Round(byType[3], 1)),
                Weapons: weaponsOut,
                DronesLaunched: launched.Count > 0 ? launched.GroupBy(n => n).Select(g => $"{g.Key} x{g.Count()}").ToList() : null)
            { DroneWeapons = droneWeapons },
            Navigation: new NavigationReport(
                MaxVelocity: Math.Round(velocity),
                VelocityWithProp: propVelocity is { } pv ? Math.Round(pv) : null,
                PropModule: prop?.Name,
                AlignTimeSeconds: Math.Round(align, 2),
                // The server enters warp on whole-second ticks: what you actually get after "align"
                WarpsInSeconds: Math.Ceiling((prop is not null ? -Math.Log(0.25) * mass * G(ship, Agility) / 1_000_000 : align) - 1e-9),
                // The prop module adds mass while it runs (what Pyfa shows with the module active)
                AlignWithPropSeconds: prop is not null ? Math.Round(-Math.Log(0.25) * mass * G(ship, Agility) / 1_000_000, 2) : null,
                MassKg: Math.Round(G(ship, Mass)),
                SignatureM: Math.Round(G(ship, Signature)),
                SignatureWithPropM: prop is not null ? Math.Round(signature) : null,
                WarpSpeedAuPerSecond: Math.Round(G(ship, WarpBase) * G(ship, WarpMultiplier), 2)),
            Targeting: new TargetingReport(
                LockRangeKm: Math.Round(G(ship, LockRange) / 1000, 1),
                ScanResolutionMm: Math.Round(G(ship, ScanRes)),
                MaxTargets: Math.Round(Math.Min(G(ship, MaxTargets),
                    2 + e.Skills.Where(s => s.TypeId is TargetManagement or AdvancedTargetManagement).Sum(s => G(s, SkillLevel))))));
    }

    private sealed record DroneCandidate(DogmaItem Item, double Bandwidth, double Cycle, double[] Damage)
    {
        public double Volley { get; } = Damage.Sum();
        public double Dps => Cycle > 0 ? Volley / Cycle : 0;
    }

    private sealed record DroneFlight(DroneCandidate Drone, int Count, double Dps, DroneFlight? Previous);

    private static List<(DroneCandidate Drone, int Count)> BestDroneFlight(IEnumerable<DroneCandidate> drones, double bandwidth, int slots)
    {
        // For each resource total, only the highest-DPS way of reaching it can improve a later flight.
        var best = new Dictionary<(int Slots, double Bandwidth), DroneFlight?> { [(0, 0)] = null };
        foreach (var drone in drones)
        {
            var next = new Dictionary<(int Slots, double Bandwidth), DroneFlight?>(best);
            foreach (var (used, prior) in best)
            {
                var available = Math.Min(drone.Item.Quantity, slots - used.Slots);
                for (var count = 1; count <= available; count++)
                {
                    var usedBandwidth = used.Bandwidth + count * drone.Bandwidth;
                    if (usedBandwidth > bandwidth) break;
                    var key = (used.Slots + count, usedBandwidth);
                    var dps = (prior?.Dps ?? 0) + drone.Dps * count;
                    if (!next.TryGetValue(key, out var existing) || dps > (existing?.Dps ?? 0))
                        next[key] = new DroneFlight(drone, count, dps, prior);
                }
            }
            best = next;
        }

        var selected = new List<(DroneCandidate, int)>();
        for (var pick = best.MaxBy(kv => (kv.Value?.Dps ?? 0, kv.Key.Slots)).Value; pick is not null; pick = pick.Previous)
            selected.Add((pick.Drone, pick.Count));
        selected.Reverse();
        return selected;
    }

    internal static double Seconds(FitEngine e, DogmaItem m, int attr)
    {
        var v = e.Get(m, attr) / 1000;
        return v > 0 ? v : 1;
    }

    private static double Pct(double resonance) => Math.Round((1 - resonance) * 100, 1);

    private static double[] Normalize(double[] p)
    {
        var sum = p.Sum();
        if (Math.Abs(sum - 1) <= 1e-15) return p;
        return sum > 0 ? p.Select(x => x / sum).ToArray() : [0.25, 0.25, 0.25, 0.25];
    }

    private static string Clock(double seconds) => seconds >= 3600 ? "1h+" : $"{(int)seconds / 60}m {(int)seconds % 60:00}s";
}
