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
    private const int SpeedFactor = 20, SpeedBoostFactor = 567, MassAddition = 796, SignatureBonus = 554;
    private const int DroneBandwidth = 1271, DroneBandwidthUsed = 1272, MaxActiveDrones = 352;
    private const int ArmorRepairAmount = 84, ShieldBoostAmount = 68, HullRepairAmount = 83;

    private static readonly (string Layer, int Hp, int[] Res)[] Layers =
    [
        ("shield", ShieldHp, [271, 274, 273, 272]), // em, thermal, kinetic, explosive resonance
        ("armor", ArmorHp, [267, 270, 269, 268]),
        ("hull", HullHp, [113, 110, 109, 111]),
    ];

    /// <summary>Damage profile weights in the order em, thermal, kinetic, explosive.</summary>
    public static object Compute(FitEngine e, double[]? profile = null)
    {
        // (tactical mode effects are applied by the engine like any other modifier source)
        var ship = e.Ship;
        var online = e.Modules.Where(m => m.State >= ModuleState.Online).ToList();
        var active = e.Modules.Where(m => m.State >= ModuleState.Active).ToList();
        double G(DogmaItem i, int a) => e.Get(i, a);
        var weights = Normalize(profile ?? [0.25, 0.25, 0.25, 0.25]);

        // --- fitting ---
        var fitting = new
        {
            cpu = $"{online.Sum(m => G(m, Cpu)):0.#} / {G(ship, CpuOutput):0.#}",
            powergrid = $"{online.Sum(m => G(m, Power)):0.#} / {G(ship, PowerOutput):0.#}",
            calibration = $"{e.Modules.Where(m => m.Flag.StartsWith("RigSlot")).Sum(m => G(m, Calibration)):0} / {G(ship, CalibrationOutput):0}",
            cpu_ok = online.Sum(m => G(m, Cpu)) <= G(ship, CpuOutput) + 1e-6,
            powergrid_ok = online.Sum(m => G(m, Power)) <= G(ship, PowerOutput) + 1e-6,
            slots = new
            {
                high = $"{e.Modules.Count(m => m.Flag.StartsWith("HiSlot"))} / {G(ship, HiSlots):0}",
                mid = $"{e.Modules.Count(m => m.Flag.StartsWith("MedSlot"))} / {G(ship, MedSlots):0}",
                low = $"{e.Modules.Count(m => m.Flag.StartsWith("LoSlot"))} / {G(ship, LowSlots):0}",
                rig = $"{e.Modules.Count(m => m.Flag.StartsWith("RigSlot"))} / {G(ship, RigSlots):0}",
                turrets = $"{e.Modules.Count(m => e.HasEffect(m, "turretFitted"))} / {G(ship, Turrets):0}",
                launchers = $"{e.Modules.Count(m => e.HasEffect(m, "launcherFitted"))} / {G(ship, Launchers):0}"
            }
        };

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
            return new
            {
                layer = l.Layer,
                hp = Math.Round(hp),
                resists_pct = new { em = Pct(res[0]), thermal = Pct(res[1]), kinetic = Pct(res[2]), explosive = Pct(res[3]) },
                ehp = Math.Round(ehp)
            };
        }).ToList();

        double Factor(string layer) => layers.First(x => x.layer == layer) is var l && l.hp > 0 ? l.ehp / l.hp : 1;
        var armorRep = active.Where(m => e.HasEffect(m, "armorRepair") || e.HasEffect(m, "fueledArmorRepair"))
            .Sum(m => G(m, ArmorRepairAmount) / Seconds(e, m, Duration));
        var shieldRep = active.Where(m => e.HasEffect(m, "shieldBoosting") || e.HasEffect(m, "fueledShieldBoosting"))
            .Sum(m => G(m, ShieldBoostAmount) / Seconds(e, m, Duration));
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
        var sim = CapSim.Run(capacity, tau, capModules);
        object cap = sim.Stable
            ? new { capacity = Math.Round(capacity), recharge_s = Math.Round(tau, 1), peak_regen_per_s = Math.Round(peak, 1), usage_per_s = Math.Round(usage, 1), booster_per_s = boosters > 0 ? Math.Round(boosters, 1) : (double?)null, stable = true, stable_at_pct = sim.StablePct, lasts = (string?)null }
            : new { capacity = Math.Round(capacity), recharge_s = Math.Round(tau, 1), peak_regen_per_s = Math.Round(peak, 1), usage_per_s = Math.Round(usage, 1), booster_per_s = boosters > 0 ? Math.Round(boosters, 1) : (double?)null, stable = false, stable_at_pct = 0.0, lasts = (string?)Clock(sim.LastsSeconds) };

        // --- damage ---
        var weaponsOut = new List<object>();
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
            weaponsOut.Add(new
            {
                weapon = m.Name,
                charge = c.Name,
                dps = Math.Round(v / cycle, 1),
                volley = Math.Round(v),
                range = turret
                    ? $"{G(m, Optimal) / 1000:0.#} km + {G(m, Falloff) / 1000:0.#} km falloff, tracking {G(m, Tracking):0.###}"
                    : $"{G(c, Velocity) * G(c, ExplosionDelay) / 1000 / 1000:0.#} km"
            });
        }

        // Drones: as many as bandwidth and the character's drone control allow
        var bandwidth = G(ship, DroneBandwidth);
        var slots = (int)Math.Max(0, G(e.Character, MaxActiveDrones));
        double droneDps = 0, droneVolley = 0;
        var launched = new List<string>();
        foreach (var d in e.Drones.OrderByDescending(d => G(d, Em) + G(d, Thermal) + G(d, Kinetic) + G(d, Explosive)))
            for (var q = 0; q < d.Quantity && slots > 0 && bandwidth >= G(d, DroneBandwidthUsed); q++)
            {
                var cycle = G(d, RateOfFire) / 1000;
                var mult = G(d, DamageMultiplier);
                double[] dmg = [G(d, Em) * mult, G(d, Thermal) * mult, G(d, Kinetic) * mult, G(d, Explosive) * mult];
                droneVolley += dmg.Sum();
                if (cycle > 0)
                {
                    droneDps += dmg.Sum() / cycle;
                    for (var i = 0; i < 4; i++) byType[i] += dmg[i] / cycle;
                }
                bandwidth -= G(d, DroneBandwidthUsed);
                slots--;
                launched.Add(d.Name);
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

        return new
        {
            ship = ship.Name,
            fitting,
            tank = new
            {
                ehp = Math.Round(totalEhp),
                hp = Math.Round(totalHp),
                profile = profile is null ? "omni (equal damage)" : $"em {weights[0]:P0} / th {weights[1]:P0} / kin {weights[2]:P0} / exp {weights[3]:P0}",
                layers,
                // Where the Reactive Armor Hardener settles against this damage
                reactive_hardener = e.Modules.Where(m => m.State >= ModuleState.Active && e.HasEffect(m, "adaptiveArmorHardener"))
                    .Select(m => new { em = Math.Round((1 - G(m, 267)) * 100, 1), thermal = Math.Round((1 - G(m, 270)) * 100, 1), kinetic = Math.Round((1 - G(m, 269)) * 100, 1), explosive = Math.Round((1 - G(m, 268)) * 100, 1) })
                    .FirstOrDefault(),
                active_rep_ehp_per_s = Math.Round(armorRep * Factor("armor") + shieldRep * Factor("shield") + hullRep * Factor("hull"), 1),
                armor_rep_hp_per_s = armorRep > 0 ? Math.Round(armorRep, 1) : (double?)null,
                shield_boost_hp_per_s = shieldRep > 0 ? Math.Round(shieldRep, 1) : (double?)null,
                passive_shield_regen_ehp_per_s = Math.Round(passive * Factor("shield"), 1)
            },
            capacitor = cap,
            damage = new
            {
                dps = Math.Round(dps + droneDps, 1),
                weapon_dps = Math.Round(dps, 1),
                drone_dps = droneDps > 0 ? Math.Round(droneDps, 1) : (double?)null,
                volley = Math.Round(volley + droneVolley), // weapons + launched drones, as Pyfa counts it
                weapon_volley = droneVolley > 0 ? Math.Round(volley) : (double?)null,
                by_type_dps = new { em = Math.Round(byType[0], 1), thermal = Math.Round(byType[1], 1), kinetic = Math.Round(byType[2], 1), explosive = Math.Round(byType[3], 1) },
                weapons = weaponsOut,
                drones_launched = launched.Count > 0 ? launched.GroupBy(n => n).Select(g => $"{g.Key} x{g.Count()}").ToList() : null
            },
            navigation = new
            {
                max_velocity = Math.Round(velocity),
                velocity_with_prop = propVelocity is { } pv ? Math.Round(pv) : (double?)null,
                prop_module = prop?.Name,
                align_time_s = Math.Round(align, 2),
                // The server enters warp on whole-second ticks: what you actually get after "align"
                warps_in_s = Math.Ceiling((prop is not null ? -Math.Log(0.25) * mass * G(ship, Agility) / 1_000_000 : align) - 1e-9),
                // The prop module adds mass while it runs (what Pyfa shows with the module active)
                align_with_prop_s = prop is not null ? Math.Round(-Math.Log(0.25) * mass * G(ship, Agility) / 1_000_000, 2) : (double?)null,
                mass_kg = Math.Round(G(ship, Mass)),
                signature_m = Math.Round(G(ship, Signature)),
                signature_with_prop_m = prop is not null ? Math.Round(signature) : (double?)null,
                warp_speed_au_s = Math.Round(G(ship, WarpBase) * G(ship, WarpMultiplier), 2)
            },
            targeting = new
            {
                lock_range_km = Math.Round(G(ship, LockRange) / 1000, 1),
                scan_resolution_mm = Math.Round(G(ship, ScanRes)),
                max_targets = Math.Round(G(ship, MaxTargets))
            }
        };
    }

    private static double Seconds(FitEngine e, DogmaItem m, int attr)
    {
        var v = e.Get(m, attr) / 1000;
        return v > 0 ? v : 1;
    }

    private static double Pct(double resonance) => Math.Round((1 - resonance) * 100, 1);

    private static double[] Normalize(double[] p)
    {
        var sum = p.Sum();
        return sum > 0 ? p.Select(x => x / sum).ToArray() : [0.25, 0.25, 0.25, 0.25];
    }

    private static string Clock(double seconds) => seconds >= 3600 ? "1h+" : $"{(int)seconds / 60}m {(int)seconds % 60:00}s";
}
