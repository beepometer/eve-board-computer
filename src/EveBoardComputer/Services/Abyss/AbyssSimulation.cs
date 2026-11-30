using EveBoardComputer.Dogma;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssEncounter(AbyssRoom Room, (AbyssNpc Npc, AbyssMember Member)[] Members)
{
    public double[] Paper => AbyssNpc.Paper(Members.Select(m => (m.Npc, m.Member.Count)));
    public double Neut => Members.Sum(m => m.Member.Count * m.Npc.NeutCeiling);
}

internal static class AbyssSimulation
{
    public const int Budget = 1200, Reserve = 120;
    private const double Tick = 0.5;
    internal sealed record Policy(double EntryM, double GateM, double Transversal, double GateSeconds, bool Adverse);
    internal static readonly Policy[] Policies = [new(35_000, 35_000, .1, 4, false), new(70_000, 70_000, .6, 8, true)];

    internal sealed record TargetTime(long TypeId, double Seconds);
    internal sealed record RoomResult(AbyssEncounter Encounter, string Outcome, double Elapsed, double? Combat,
        double MinCap, double? FirstMissedRep, int Boosters, double[] EndHp, long AmmoSpent, double DeliveredRepair,
        double[] Incoming, string Layer, double RepUncapped, string[] Threats, List<TargetTime> Kills, double EndCap,
        long BoosterChargesLeft, double AppliedDamage, double DamageReceived, double RangeLowM, double RangeHighM,
        double MinBuffer, double LargestHit, long[] DryCharges, double? FirstCapEmpty, double? FirstArmorGone);
    internal sealed record RunResult(string Outcome, double Elapsed, List<RoomResult> Rooms, bool Adverse)
    {
        public double Margin => Budget - Elapsed;
        public string Verdict => Outcome == "cleared" ? Margin >= Reserve && Rooms.All(r => r.MinBuffer > r.LargestHit) ? "pass" : "risky" : "fail";
    }

    private sealed class Target(AbyssNpc npc, AbyssMember member, double entry)
    {
        public AbyssNpc Npc { get; } = npc;
        public bool Blocks { get; } = !member.NonBlocking;
        public double[] Hp { get; } = npc.Hp.Select((hp, i) => hp * (member.Start?[i] ?? 1)).ToArray();
        public bool Alive => Hp[2] > 0;
        public double Range = entry;
        public double Speed;
        public double? LockedAt;
        public double[] NextShot { get; } = new double[npc.Weapons.Length];
        public int[] Shots { get; } = new int[npc.Weapons.Length];
        public double[] NextEffect { get; } = new double[npc.Effects.Length];
        public double Priority => Npc.NeutCeiling > 0 ? 4 : Npc.Effects.Any(e => e.Kind.StartsWith("remote_")) ? 3
            : Npc.Effects.Any(e => e.Kind is "web" or "damp" or "tracking_disrupt" or "guidance_disrupt") ? 2 : 1;
    }

    private sealed class Module(AbyssModule spec)
    {
        public AbyssModule Spec { get; } = spec;
        public double Ready;
        public int Loaded = spec.Loaded ?? 0;
        public double Wear;
        public int Spool;
        public Target? LastTarget;
        public double ActiveUntil;
    }

    private sealed class Drone(DroneWeaponReport model)
    {
        public DroneWeaponReport Model { get; } = model;
        public double Position;
        public double Ready;
        public bool Deployed;
    }

    internal static RunResult Run(AbyssFit fit, IReadOnlyList<AbyssEncounter> rooms, Policy policy, CancellationToken ct = default)
    {
        var hp = (double[])fit.Hp.Clone();
        var cargo = new Dictionary<long, long>(fit.Cargo);
        var modules = fit.Modules.Select(m => new Module(m)).OrderBy(m => m.Spec.Inject > 0 ? 0 :
            m.Spec.RepairLayer >= 0 ? 1 : m.Spec.Hardener ? 2 : m.Spec.Prop ? 3 : 4).ToArray();
        var drones = fit.Drones.Select(d => new Drone(d)).ToArray();
        var hostiles = new PriorityQueue<(double[] Damage, Target? Target), double>();
        var repairs = new PriorityQueue<(int Layer, double Amount), double>();
        var results = new List<RoomResult>(rooms.Count);
        double now = 0, cap = fit.Cap;
        foreach (var room in rooms)
        {
            ct.ThrowIfCancellationRequested();
            var result = RunRoom(room);
            results.Add(result);
            if (result.Outcome != "cleared")
                return new(result.Outcome, now, results, policy.Adverse);
        }
        return new("cleared", now, results, policy.Adverse);

        RoomResult RunRoom(AbyssEncounter encounter)
        {
            var targets = encounter.Members.SelectMany(m =>
                Enumerable.Range(0, m.Member.Count).Select(_ => new Target(m.Npc, m.Member, policy.EntryM))).ToArray();
            var threats = encounter.Members.SelectMany(m => m.Npc.Gaps.Concat(m.Npc.Effects.Select(e => e.Kind))).ToHashSet();
            var kills = new List<TargetTime>();
            var start = now;
            var gate = policy.GateM;
            double? exitAt = null, combat = null, missedRep = null;
            double minCap = cap, repaired = 0, previousKill = start, appliedDamage = 0;
            double rangeLow = policy.EntryM, rangeHigh = policy.EntryM, damageReceived = 0;
            int boosters = 0;
            long ammo = 0;
            var incoming = new double[4];
            double minBuffer = hp.Sum(), largestHit = 0;
            var dryCharges = new HashSet<long>();
            double? firstCapEmpty = null, firstArmorGone = null;
            var primaryLayer = fit.Modules.Any(m => m.RepairLayer == 1) ? 1 : 0;
            var repUncapped = fit.Modules.Where(m => m.RepairLayer == primaryLayer).Sum(m => m.Repair / m.Cycle);
            var outcome = "timeout";
            var armament = modules.Where(m => m.Spec.Weapon is not null).ToArray();
            var ideal = armament.Select(m => m.Spec.Weapon!.Application)
                .Select(w => w.Missile ? w.FlightRangeM * .65 : w.OptimalM + .2 * w.FalloffM).DefaultIfEmpty(6000).Max();
            var heldRange = Math.Clamp(ideal, 1800, 65_000);
            foreach (var drone in drones)
            {
                drone.Position = 0;
                drone.Ready = start;
                drone.Deployed = false;
            }
            Target? target = null;
            double? lockedAt = null;
            while (true)
            {
                if (!BeforeDeadline(now))
                    break;
                if (exitAt <= now)
                {
                    outcome = "cleared";
                    break;
                }
                if ((int)now % 30 == 0) ct.ThrowIfCancellationRequested();
                var anyBlocks = targets.Any(t => t.Alive && t.Blocks);
                if (!anyBlocks) combat ??= now - start;
                if (!anyBlocks && gate <= 0 && drones.All(d => !d.Deployed))
                    exitAt ??= now + policy.GateSeconds;

                cap = Recharge(cap, fit.Cap, fit.CapRecharge, Tick);
                hp[0] = Recharge(hp[0], fit.Hp[0], fit.ShieldRecharge, Tick);
                foreach (var t in targets)
                    if (t.Alive)
                        t.Hp[0] = Recharge(t.Hp[0], t.Npc.Hp[0], t.Npc.Recharge, Tick);
                while (repairs.TryPeek(out var rep, out var due) && due <= now)
                {
                    repairs.Dequeue();
                    repaired += Repair(hp, fit.Hp, rep.Layer, rep.Amount);
                }

                var effects = targets.Where(t => t.Alive).SelectMany(t => t.Npc.Effects
                    .Select(e => (Effect: e, Factor: EffectFactor(e, t.Range, policy.Adverse))))
                    .Where(x => x.Factor > 0).ToArray();
                double Modifier(string kind, Func<AbyssEffect, double> attr, double resistance = 1) =>
                    effects.Where(x => x.Effect.Kind == kind).OrderByDescending(x => Math.Abs(attr(x.Effect) * x.Factor))
                        .Select((x, i) => Math.Max(.01, 1 + attr(x.Effect) / 100 * x.Factor * resistance *
                            (kind == "web" ? 1 : Math.Exp(-Math.Pow(i / 2.67, 2)))))
                        .Aggregate(1.0, (a, b) => a * b);

                var scrammed = fit.Mwd && effects.Any(x => x.Effect.Kind == "scram");
                var prop = !scrammed && modules.Any(m => m.Spec.Prop && m.ActiveUntil > now);
                double speed = (prop ? fit.PropSpeed : fit.Speed) * Modifier("web", e => e.Amount, fit.WebResonance);
                double sig = (prop ? fit.PropSignature : fit.Signature) * Modifier("paint", e => e.Amount);
                double lockRange = fit.LockRange * Modifier("damp", e => e.Amount);
                double scan = fit.Scan * Modifier("damp", e => e.Secondary);
                gate = Math.Max(0, gate - speed * Tick);
                foreach (var t in targets.Where(t => t.Alive))
                {
                    var orbit = Math.Max(500, t.Npc.Orbit);
                    t.Speed = t.Range > orbit ? t.Npc.Chase : t.Npc.Cruise;
                    if (t.Range > orbit)
                        t.Range = Math.Max(orbit, t.Range - (t.Speed + (t.Range > heldRange ? speed : 0)) * Tick);
                    else if (t.Range < heldRange && speed > t.Speed)
                        t.Range = Math.Min(heldRange, t.Range + (speed - t.Speed) * Tick);
                    if (t.Range <= t.Npc.LockRange)
                        t.LockedAt ??= now + LockSeconds(t.Npc.Scan, sig);
                    else
                        t.LockedAt = null;
                }

                if (target is null || !target.Alive || target.Range > lockRange)
                {
                    target = targets.Where(t => t.Alive && t.Blocks && t.Range <= lockRange)
                        .OrderByDescending(t => t.Priority).ThenBy(t => t.Range).FirstOrDefault();
                    lockedAt = target is null ? null : now + LockSeconds(scan, target.Npc.Signature);
                }

                foreach (var t in targets.Where(t => t.Alive))
                {
                    for (var i = 0; i < t.Npc.Effects.Length; i++)
                    {
                        var e = t.Npc.Effects[i];
                        if (e.Cycle <= 0 || t.NextEffect[i] > now) continue;
                        if (e.Kind == "neut" && t.LockedAt <= now && EffectFactor(e, t.Range, policy.Adverse) is > 0 and var factor)
                        {
                            t.NextEffect[i] = now + e.Cycle;
                            cap = Math.Max(0, cap - e.Amount * factor * fit.NeutResonance);
                        }
                        else if (e.Kind is "armor_rep" or "shield_rep" or "remote_armor" or "remote_shield")
                        {
                            var layer = e.Kind.EndsWith("armor") || e.Kind == "armor_rep" ? 1 : 0;
                            var receiver = e.Kind.StartsWith("remote_") ? targets.Where(other =>
                                    other != t && other.Alive && Math.Abs(other.Range - t.Range) <= e.Range
                                    && other.Hp[layer] < other.Npc.Hp[layer])
                                .MaxBy(other => other.Npc.Hp[layer] - other.Hp[layer]) : t;
                            if (receiver is not null && receiver.Hp[layer] < receiver.Npc.Hp[layer])
                            {
                                Repair(receiver.Hp, receiver.Npc.Hp, layer, e.Amount);
                                t.NextEffect[i] = now + e.Cycle;
                            }
                        }
                    }
                    if (!(t.LockedAt <= now)) continue;
                    for (var i = 0; i < t.Npc.Weapons.Length; i++)
                    {
                        var weapon = t.Npc.Weapons[i];
                        if (t.NextShot[i] > now) continue;
                        var factor = Apply(weapon.Application, t.Range, t.Speed, speed, sig, policy.Transversal);
                        if (factor < 1e-9)
                        {
                            t.Shots[i] = 0;
                            continue;
                        }
                        var damage = Scale(weapon.Volley, factor * weapon.Spool.Multiplier(t.Shots[i]++));
                        var flight = weapon.FlightSpeed > 0 ? t.Range / weapon.FlightSpeed : 0;
                        hostiles.Enqueue((damage, null), now + flight);
                        t.NextShot[i] = Next(t.NextShot[i], now, weapon.Cycle);
                    }
                }
                minCap = Math.Min(minCap, cap);
                if (cap <= 1e-6) firstCapEmpty ??= now - start;

                foreach (var module in modules)
                {
                    var m = module.Spec;
                    if (module.Ready > now) continue;
                    if (m.Prop && scrammed) continue;
                    if (m.Inject > 0 && fit.Cap - cap < Math.Min(m.Inject, fit.Cap * .6)) continue;
                    if (m.RepairLayer >= 0 && hp[m.RepairLayer] >= fit.Hp[m.RepairLayer] - Math.Max(1, m.Repair * .5)) continue;
                    if (m.Weapon is not null && (target is null || !(lockedAt <= now))) continue;
                    var consumes = m.Charge is not null && (m.Weapon is not null || m.Inject > 0 || m.LoadedRepair > 0);
                    if (consumes && module.Loaded < m.ChargesPerCycle && m.Charge is { } id && cargo.GetValueOrDefault(id) >= m.ChargesPerCycle)
                    {
                        module.Loaded = (int)Math.Min(m.Clip, cargo[id]);
                        cargo[id] -= module.Loaded;
                        module.Ready = now + Math.Max(Tick, m.Reload);
                        module.Spool = 0;
                        continue;
                    }
                    var loaded = consumes && module.Loaded >= m.ChargesPerCycle;
                    if (consumes && !loaded && m.LoadedRepair <= 0)
                    {
                        if (m.Weapon is not null && m.Charge is { } empty)
                        {
                            threats.Add("ammo_depleted");
                            dryCharges.Add(empty);
                        }
                        continue;
                    }
                    var need = loaded && m.ChargeReplacesCap ? 0 : m.Cap;
                    if (need > cap)
                    {
                        if (m.RepairLayer >= 0) missedRep ??= now - start;
                        threats.Add(m.RepairLayer >= 0 ? "repair_gap" : "capacitor_dropout");
                        module.Spool = 0;
                        continue;
                    }

                    cap -= need;
                    if (m.Inject > 0)
                    {
                        cap = Math.Min(fit.Cap, cap + m.Inject);
                        boosters += m.ChargesPerCycle;
                    }
                    if (loaded)
                    {
                        if (m.Weapon is not null && m.Crystal)
                        {
                            module.Wear += m.CrystalWear;
                            if (module.Wear >= 1) { module.Wear = 0; module.Loaded--; ammo++; }
                        }
                        else { module.Loaded -= m.ChargesPerCycle; if (m.Weapon is not null) ammo += m.ChargesPerCycle; }
                    }
                    module.ActiveUntil = now + m.Cycle;
                    module.Ready = Next(module.Ready, now, m.Cycle);
                    if (m.RepairLayer == 0) repaired += Repair(hp, fit.Hp, 0, loaded ? m.LoadedRepair > 0 ? m.LoadedRepair : m.Repair : m.Repair);
                    if (m.RepairLayer > 0) repairs.Enqueue((m.RepairLayer, loaded && m.LoadedRepair > 0 ? m.LoadedRepair : m.Repair), module.Ready);
                    if (m.Weapon is not { } gun || target is null) continue;
                    if (module.LastTarget != target) { module.LastTarget = target; module.Spool = 0; }

                    var app = gun.Application;
                    app = gun.ChainTargets > 0 ? app : app.Missile
                        ? app with { FlightRangeM = app.FlightRangeM * Modifier("guidance_disrupt", e => e.Amount),
                            ExplosionVelocity = app.ExplosionVelocity * Modifier("guidance_disrupt", e => e.Secondary),
                            ExplosionRadiusM = app.ExplosionRadiusM * Modifier("guidance_disrupt", e => e.Tertiary) }
                        : app with { OptimalM = app.OptimalM * Modifier("tracking_disrupt", e => e.Amount),
                            FalloffM = app.FalloffM * Modifier("tracking_disrupt", e => e.Secondary),
                            Tracking = app.Tracking * Modifier("tracking_disrupt", e => e.Tertiary) };
                    var application = Apply(app, target.Range, speed, target.Speed, target.Npc.Signature, policy.Transversal);
                    var payload = Scale(gun.Volley, application * gun.Spool.Multiplier(module.Spool++));
                    var flightTime = gun.FlightSpeed > 0 ? target.Range / gun.FlightSpeed : 0;
                    hostiles.Enqueue((payload, target), now + flightTime);
                    // Relative ranges bound the nominal chain. The adverse case uses primary only.
                    if (!policy.Adverse && gun.ChainTargets > 0 && application > 0)
                        foreach (var chained in targets.Where(t => t != target && t.Alive &&
                            Math.Abs(t.Range - target.Range) <= gun.ChainRangeM)
                            .OrderBy(t => Math.Abs(t.Range - target.Range)).Take(gun.ChainTargets))
                        {
                            var factor = DuelModel.Missile(app, 0, chained.Npc.Signature, chained.Speed);
                            hostiles.Enqueue((Scale(gun.Volley, factor), chained), now);
                        }
                    rangeLow = Math.Min(rangeLow, target.Range);
                    rangeHigh = Math.Max(rangeHigh, target.Range);
                }

                foreach (var drone in drones)
                {
                    var model = drone.Model;
                    var reach = target is { Alive: true } && lockedAt <= now && target.Range <= fit.DroneControl;
                    var destination = reach ? Math.Max(0, target!.Range - model.OrbitM) : 0;
                    var distance = destination - drone.Position;
                    drone.Position += Math.Clamp(distance, -model.TravelSpeed * Tick, model.TravelSpeed * Tick);
                    drone.Deployed = reach || drone.Position > 0;
                    if (!reach || drone.Ready > now || Math.Abs(destination - drone.Position) > 1) continue;
                    var factor = Apply(model.Application, Math.Max(500, model.OrbitM), model.OrbitSpeed,
                        target!.Speed, target.Npc.Signature, policy.Transversal);
                    hostiles.Enqueue((Scale(model.Volley, factor * model.Count), target), now);
                    drone.Ready = Next(drone.Ready, now, model.Cycle);
                }

                var resonance = modules.Any(m => m.Spec.Hardener && m.ActiveUntil <= now) ? fit.PassiveResonance : fit.Resonance;
                while (hostiles.TryPeek(out var hit, out var impact) && impact <= now)
                {
                    hostiles.Dequeue();
                    if (hit.Target is null)
                    {
                        for (var d = 0; d < 4; d++) incoming[d] += hit.Damage[d] * resonance[primaryLayer][d];
                        var actual = Damage(hp, resonance, hit.Damage);
                        damageReceived += actual;
                        if (fit.Hp[1] > 0 && hp[1] <= 1e-6) firstArmorGone ??= now - start;
                        largestHit = Math.Max(largestHit, actual);
                        minBuffer = Math.Min(minBuffer, hp.Sum());
                    }
                    else if (hit.Target.Alive)
                    {
                        appliedDamage += Damage(hit.Target.Hp, hit.Target.Npc.Resonance, hit.Damage);
                        if (!hit.Target.Alive)
                        {
                            kills.Add(new(hit.Target.Npc.Id, now - previousKill));
                            previousKill = now;
                        }
                    }
                }
                minCap = Math.Min(minCap, cap);
                if (cap <= 1e-6) firstCapEmpty ??= now - start;
                if (hp[2] <= 0) { outcome = "ship_lost"; break; }
                now += Tick;
            }
            if (outcome == "timeout" && target is { Alive: true } && armament.Length > 0
                && !threats.Contains("ammo_depleted") && !threats.Contains("capacitor_dropout")
                && target.Npc.Effects.Any(e => e.Kind.EndsWith("_rep") || e.Kind.StartsWith("remote_")))
                threats.Add("repair_stall_possible");
            // Gate transitions remove projectiles and target locks; module cooldowns and repair cycles carry.
            hostiles.Clear();
            foreach (var m in modules) { m.LastTarget = null; m.Spool = 0; }
            var injectorTypes = modules.Where(m => m.Spec.Inject > 0 && m.Spec.Charge.HasValue)
                .Select(m => m.Spec.Charge!.Value).Distinct();
            var boosterLeft = injectorTypes.Sum(id => (double)cargo.GetValueOrDefault(id)) +
                modules.Where(m => m.Spec.Inject > 0).Sum(m => (double)m.Loaded);
            return new(encounter, outcome, now - start, combat, fit.Cap > 0 ? minCap / fit.Cap : 0, missedRep, boosters,
                (double[])hp.Clone(), ammo, repaired, incoming, FitStats.Layers[primaryLayer].Layer, repUncapped, [.. threats.Order()], kills,
                cap, (long)Math.Min(boosterLeft, long.MaxValue / 2), appliedDamage, damageReceived, rangeLow, rangeHigh, minBuffer, largestHit, [.. dryCharges.Order()], firstCapEmpty, firstArmorGone);
        }
    }

    internal static bool BeforeDeadline(double seconds) => seconds < Budget;

    internal static double Recharge(double current, double capacity, double seconds, double elapsed)
    {
        if (seconds <= 0 || capacity <= 0 || current >= capacity) return current;
        var level = 1 + (Math.Sqrt(Math.Max(0, current) / capacity) - 1) * Math.Exp(-5 * elapsed / seconds);
        return level * level * capacity;
    }

    private static double Next(double previous, double now, double cycle) => (now - previous < Tick ? previous : now) + Math.Max(cycle, Tick);
    private static double[] Scale(double[] vector, double factor) => vector.Select(x => x * factor).ToArray();
    private static double LockSeconds(double scan, double signature) => 40_000 / Math.Max(1, scan) / Math.Pow(Math.Asinh(Math.Max(1, signature)), 2);

    private static double EffectFactor(AbyssEffect effect, double range, bool adverse) => range <= effect.Range ? 1 :
        effect.Falloff > 0 && adverse ? Math.Pow(.5, Math.Pow((range - effect.Range) / effect.Falloff, 2)) : 0;

    private static double Apply(WeaponApplication w, double range, double sourceSpeed, double targetSpeed, double sig, double transversal)
        => w.Missile ? DuelModel.Missile(w, range, sig, targetSpeed)
            : DuelModel.Turret(w, range, transversal * Math.Max(sourceSpeed, targetSpeed) / Math.Max(500, range), sig);

    private static double Repair(double[] hp, double[] max, int layer, double amount)
    {
        var actual = Math.Min(amount, Math.Max(0, max[layer] - hp[layer]));
        hp[layer] += actual;
        return actual;
    }

    internal static double Damage(double[] hp, double[][] resonance, double[] volley)
    {
        double remaining = 1, total = 0;
        for (var i = 0; i < hp.Length && remaining > 0; i++)
        {
            if (hp[i] <= 0) continue;
            var damage = volley.Zip(resonance[i], (d, r) => d * r).Sum() * remaining;
            if (damage <= 0) break;
            var taken = Math.Min(damage, hp[i]);
            hp[i] -= taken;
            total += taken;
            remaining *= 1 - taken / damage;
        }
        return total;
    }
}
