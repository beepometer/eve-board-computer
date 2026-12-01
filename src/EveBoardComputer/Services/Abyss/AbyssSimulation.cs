using System.Numerics;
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
    internal sealed record Policy(double EntryM, double GateM, double Transversal, double GateSeconds, bool Adverse, bool Maneuver = true, bool BurstHeat = false, bool DamageFirst = false);
    internal static readonly Policy[] Policies = [new(35_000, 35_000, .1, 4, false), new(60_000, 60_000, .6, 8, true)];

    internal sealed record TargetTime(long TypeId, double Seconds);
    internal sealed record RoomResult(AbyssEncounter Encounter, string Outcome, double Elapsed, double? Combat,
        double MinCap, double? FirstMissedRep, int Boosters, double[] EndHp, long AmmoSpent, double DeliveredRepair,
        double[] DamageByLayer, string Layer, double RepUncapped, string[] Threats, List<TargetTime> Kills, double EndCap,
        long BoosterChargesLeft, double AppliedDamage, double DamageReceived, double RangeLowM, double RangeHighM,
        double MinBuffer, double LargestHit, long[] DryCharges, double? FirstCapEmpty, double? FirstArmorGone, int HeatedCycles = 0)
    {
        public List<ModeChange> Modes { get; init; } = [];
        public PocketEntry? Entry { get; init; }
        public double? FirstIncoming { get; init; }
        public double? GateReached { get; init; }
        public double? GateActivated { get; init; }
        public int AbandonedDrones { get; init; }
        public double CombatDamage { get; init; }
        public double CombatRepair { get; init; }
        public List<double> AssaultActivations { get; init; } = [];
        public double? LastRangeM { get; init; }
        public double LastSpeed { get; init; }
        public double LastSignature { get; init; }
        public string? LastMode { get; init; }
        public Dictionary<long, double> DamageByNpc { get; init; } = [];
    }
    internal sealed record PocketEntry(double[] Hp, double Cap, long Boosters, long Ammo, string? Mode);
    internal sealed record ModeChange(string Mode, double Seconds);
    internal sealed record RunResult(string Outcome, double Elapsed, List<RoomResult> Rooms, bool Adverse);

    private sealed class Target(AbyssNpc npc, AbyssMember member, double entry)
    {
        public AbyssNpc Npc { get; } = npc;
        public bool Blocks { get; } = !member.NonBlocking;
        public double[] Hp { get; } = member.Start is { } start
            ? npc.Hp.Select((hp, i) => hp * start[i]).ToArray()
            : [.. (npc.StartingHp ?? npc.Hp)];
        public bool Alive => Hp[2] > 0;
        public double Range = entry;
        public double Speed;
        public Vector2 Position, Velocity;
        public double WakeAt, Angular;
        public int OrbitDirection;
        public double? LockedAt;
        public double? LockedByPlayerAt;
        public double[] AppliedEffect { get; } = new double[npc.Effects.Length];
        public double[] NextShot { get; } = new double[npc.Weapons.Length];
        public int[] Shots { get; } = new int[npc.Weapons.Length];
        public double[] NextEffect { get; } = new double[npc.Effects.Length];
        public double Priority => Npc.NeutCeiling > 0 ? 4 : Npc.Effects.Any(e => e.Kind is "web" or "scram") ? 3
            : Npc.Effects.Any(e => e.Kind.StartsWith("remote_")) ? 2 : 1;
    }

    private readonly record struct Impact(double[] Damage, Target? Target, WeaponApplication? Missile = null, long? Source = null);

    private sealed class Module(AbyssModule spec)
    {
        public AbyssModule Spec { get; } = spec;
        public double Ready;
        public int Loaded = spec.Loaded ?? 0;
        public double Wear;
        public int Spool;
        public Target? LastTarget;
        public double ActiveUntil;
        public long? Charge = spec.Charge;
        public double HeatDamage;
        public double PropSpeed;
        public double Web;
        public Dictionary<long, double> CrystalWear { get; } = [];
    }

    private sealed class Drone(DroneWeaponReport model)
    {
        public DroneWeaponReport Model { get; } = model;
        public double Position;
        public double Ready;
        public bool Deployed;
        public bool Abandoned;
        public Vector2 Location;
    }

    internal static RunResult Run(AbyssFit fit, IReadOnlyList<AbyssEncounter> rooms, Policy policy, CancellationToken ct = default)
    {
        var hp = (double[])fit.Hp.Clone();
        var cargo = new Dictionary<long, long>(fit.Cargo);
        var modules = fit.Modules.Select(m => new Module(m)).OrderBy(m => m.Spec.Inject > 0 ? 0 :
            m.Spec.RepairLayer >= 0 ? 1 : m.Spec.Hardener ? 2 : m.Spec.Prop ? 3 : 4).ToArray();
        var tank = modules.Where(m => m.Spec.Hardener).ToDictionary(m => m.Spec.Slot);
        var injectorTypes = modules.Where(m => m.Spec.Inject > 0).Select(m => m.Spec.Charge).OfType<long>().Distinct().ToArray();
        var ammoTypes = fit.Modes.Values.Append(fit).SelectMany(p => p.Modules.Concat(p.Ammo.Values.SelectMany(a => a)))
            .Where(m => m.Weapon is not null).Select(m => m.Charge).OfType<long>().Distinct().ToArray();
        var drones = fit.Drones.Select(d => new Drone(d)).ToArray();
        var hostiles = new PriorityQueue<Impact, double>();
        var repairs = new PriorityQueue<(int Layer, double Amount), double>();
        var results = new List<RoomResult>(rooms.Count);
        double now = 0, cap = fit.Cap, canSwitchAt = 0;
        var profile = fit;
        for (var i = 0; i < rooms.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var result = RunRoom(rooms[i], rooms.Count - i - 1);
            results.Add(result);
            if (result.Outcome != "cleared")
                return new(result.Outcome, now, results, policy.Adverse);
        }
        return new("cleared", now, results, policy.Adverse);

        RoomResult RunRoom(AbyssEncounter encounter, int remainingRooms)
        {
            var targets = encounter.Members.OrderBy(m => m.Member.TypeId).ThenBy(m => m.Member.NonBlocking)
                .ThenBy(m => string.Join(",", m.Member.Start ?? [])).SelectMany(m =>
                Enumerable.Range(0, m.Member.Count).Select(_ => new Target(m.Npc, m.Member, policy.EntryM))).ToArray();
            for (var i = 0; i < targets.Length; i++)
            {
                targets[i].Position = AbyssMovement.Spawn(policy.EntryM, i, policy.Adverse);
                targets[i].WakeAt = now + AbyssMovement.AggroDelay(i, policy.Adverse);
                targets[i].OrbitDirection = i % 2 == 0 ? 1 : -1;
            }
            var ship = Vector2.Zero;
            var pilotVelocity = Vector2.Zero;
            var npcRepairs = new PriorityQueue<(Target Source, Target Receiver, int Layer, double Amount), double>();
            var gatePosition = new Vector2((float)policy.GateM, 0);
            var threats = encounter.Members.SelectMany(m => m.Npc.Gaps.Concat(m.Npc.Effects.Select(e => e.Kind))).ToHashSet();
            var kills = new List<TargetTime>();
            var modeChanges = new List<ModeChange>();
            var assaultActivations = new List<double>();
            var start = now;
            var entry = new PocketEntry((double[])hp.Clone(), cap, ChargesLeft(injectorTypes, m => m.Spec.Inject > 0),
                ChargesLeft(ammoTypes, m => m.Spec.Weapon is not null), profile.Mode);
            var gate = policy.GateM;
            double? exitAt = null, combat = null, missedRep = null;
            double minCap = cap, repaired = 0, combatRepair = 0, combatDamage = 0, previousKill = start, appliedDamage = 0;
            double rangeLow = policy.EntryM, rangeHigh = policy.EntryM, damageReceived = 0;
            int boosters = 0, heatedCycles = 0, abandonedDrones = 0;
            long ammo = 0;
            var damageByLayer = new double[3];
            var damageByNpc = new Dictionary<long, double>();
            double? firstIncoming = null, gateReached = null, lastRange = null;
            double lastSpeed = 0, lastSignature = profile.Signature;
            var lastMode = profile.Mode;
            double minBuffer = hp.Sum(), largestHit = 0;
            var dryCharges = new HashSet<long>();
            double? firstCapEmpty = null, firstArmorGone = null;
            var primaryLayer = fit.Modules.Any(m => m.RepairLayer == 1) ? 1 :
                fit.Modules.Any(m => m.RepairLayer == 0) || fit.Hp[0] >= fit.Hp[1] ? 0 : 1;
            var repUncapped = fit.Modules.Where(m => m.RepairLayer == primaryLayer).Sum(m => m.Repair / m.Cycle);
            var outcome = "timeout";
            var armament = modules.Where(m => m.Spec.Weapon is not null).ToArray();
            var freeTracking = armament.All(m => m.Spec.Weapon!.Application.Missile);
            var ideal = armament.Select(m => m.Spec.Weapon!.Application)
                .Select(w => w.Missile ? w.FlightRangeM * .65 : w.OptimalM + .2 * w.FalloffM).DefaultIfEmpty(6000).Max();
            var heldRange = Math.Clamp(ideal, 1800, 65_000);
            foreach (var drone in drones)
            {
                drone.Position = 0;
                drone.Location = ship;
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
                var repairBeforeTick = repaired;
                var recoveryLimit = Math.Min(60, Math.Max(0, (Budget - now - remainingRooms * Reserve) * .2));
                var recovering = policy.Maneuver && remainingRooms > 0 && combat is { } clearedAt &&
                    now - start - clearedAt < recoveryLimit && (cap < profile.Cap * .58 ||
                        hp[primaryLayer] < fit.Hp[primaryLayer] * .9 && repUncapped > 0);
                if (!anyBlocks && gate <= (policy.Maneuver ? AbyssMovement.GateActivationRange : 0))
                {
                    gateReached ??= now - start;
                    foreach (var drone in drones.Where(d => policy.Maneuver && d.Deployed &&
                        (d.Location - ship).Length() / Math.Max(1, d.Model.TravelSpeed) + policy.GateSeconds >= Budget - now))
                    {
                        drone.Abandoned = true;
                        drone.Deployed = false;
                        abandonedDrones += drone.Model.Count;
                    }
                    if (!recovering && drones.All(d => !d.Deployed))
                        exitAt ??= now + policy.GateSeconds;
                }

                cap = Recharge(cap, profile.Cap, profile.CapRecharge, Tick);
                hp[0] = Recharge(hp[0], fit.Hp[0], fit.ShieldRecharge, Tick);
                foreach (var t in targets)
                    if (t.Alive)
                        t.Hp[0] = Recharge(t.Hp[0], t.Npc.Hp[0], t.Npc.Recharge, Tick);
                while (repairs.TryPeek(out var rep, out var due) && due <= now)
                {
                    repairs.Dequeue();
                    repaired += Repair(hp, fit.Hp, rep.Layer, rep.Amount);
                }

                while (npcRepairs.TryPeek(out var npcRep, out var repDue) && repDue <= now)
                {
                    npcRepairs.Dequeue();
                    if (npcRep.Source.Alive && npcRep.Receiver.Alive)
                        Repair(npcRep.Receiver.Hp, npcRep.Receiver.Npc.Hp, npcRep.Layer, npcRep.Amount);
                }

                var effects = new List<(AbyssEffect Effect, double Factor)>();
                foreach (var t in targets.Where(t => t.Alive && (!policy.Maneuver || t.LockedAt <= now)))
                {
                    for (var i = 0; i < t.Npc.Effects.Length; i++)
                    {
                        var e = t.Npc.Effects[i];
                        if (e.Kind is not ("web" or "scram" or "damp" or "paint" or "tracking_disrupt" or "guidance_disrupt")) continue;
                        if (t.NextEffect[i] <= now)
                        {
                            t.AppliedEffect[i] = EffectFactor(e, t.Range);
                            if (t.AppliedEffect[i] > 0) t.NextEffect[i] = now + Math.Max(Tick, e.Cycle);
                        }
                        if (t.AppliedEffect[i] > 0) effects.Add((e, t.AppliedEffect[i]));
                    }
                }
                double Modifier(string kind, Func<AbyssEffect, double> attr, double resistance = 1) =>
                    AbyssApplication.Stacked(effects.Where(x => x.Effect.Kind == kind)
                        .Select(x => attr(x.Effect) / 100 * x.Factor * resistance));

                var navigation = target is { Alive: true } ? target : targets.Where(t => t.Alive && t.Blocks)
                    .MinBy(t => t.Range);
                var safeRange = heldRange;
                if (policy.Maneuver)
                {
                    if (navigation is not null) safeRange = PreferredRange(profile, navigation.Npc, armament.Where(HasAmmo).Select(CurrentModule), heldRange);
                    if (now >= canSwitchAt && fit.Modes.Count > 0)
                    {
                        var reposition = navigation is null || navigation.Range > safeRange * 1.45 ||
                            navigation.Range < safeRange * .7 && navigation.Priority > 2;
                        var contested = hp[primaryLayer] < fit.Hp[primaryLayer] * .9 && damageReceived > 0;
                        var mode = reposition && (safeRange < 4000 || !contested || navigation is null) ? "propulsion" :
                            contested ? "defense" : "sharpshooter";
                        if (fit.Modes.TryGetValue(mode, out var next) && next.Mode != profile.Mode)
                        {
                            profile = next;
                            canSwitchAt = now + AbyssMovement.ModeCooldown;
                            modeChanges.Add(new(mode, now));
                            if (navigation is not null) safeRange = PreferredRange(profile, navigation.Npc, armament.Where(HasAmmo).Select(CurrentModule), heldRange);
                        }
                    }
                }
                var scrammed = profile.Mwd && effects.Any(x => x.Effect.Kind == "scram");
                var evading = policy.Maneuver && (safeRange < 4000 || targets.Any(t => t.Alive && t.LockedAt <= now && t.Npc.Weapons.Any(w =>
                    w.Application.Missile ? t.Range <= w.Application.FlightRangeM : (freeTracking || w.Spool.PerCycle > 0) &&
                    t.Range <= w.Application.OptimalM + w.Application.FalloffM)));
                var propulsion = modules.FirstOrDefault(m => m.Spec.Prop && m.ActiveUntil > now);
                var prop = !scrammed && propulsion is not null;
                double speed = (prop ? propulsion!.PropSpeed : profile.Speed) * Modifier("web", e => e.Amount, profile.WebResonance);
                double sig = (prop ? profile.PropSignature : profile.Signature) * Modifier("paint", e => e.Amount);
                double lockRange = profile.LockRange * Modifier("damp", e => e.Amount, profile.DampResonance);
                double scan = profile.Scan * Modifier("damp", e => e.Secondary, profile.DampResonance);
                var escaping = navigation is not null && navigation.Range < safeRange * .88;
                var traveling = !anyBlocks ? gate > AbyssMovement.GateActivationRange : navigation is not null && navigation.Range > safeRange * 1.16;
                var propMitigates = profile.PropSpeed * profile.Signature > profile.Speed * profile.PropSignature * 1.05;
                if (policy.Maneuver)
                {
                    var leaving = !anyBlocks || navigation is null;
                    var destination = leaving ? gatePosition : navigation!.Position;
                    var desiredVelocity = !leaving || gate > AbyssMovement.GateActivationRange
                        ? AbyssMovement.Pilot(destination - ship, speed, safeRange, leaving, evading) : Vector2.Zero;
                    pilotVelocity = AbyssMovement.Accelerate(pilotVelocity, desiredVelocity, Tick,
                        prop ? profile.PropVelocityTime : profile.VelocityTime);
                    ship += pilotVelocity * (float)Tick;
                    gate = Vector2.Distance(ship, gatePosition);
                }
                else gate = Math.Max(0, gate - speed * Tick);
                foreach (var t in targets.Where(t => t.Alive))
                {
                    if (policy.Maneuver)
                    {
                        var intended = now >= t.WakeAt ? AbyssMovement.Npc(ship - t.Position, t.Npc, t.OrbitDirection) : Vector2.Zero;
                        var web = AbyssApplication.Stacked(modules.Where(m => m.Web != 0 && m.LastTarget == t && m.ActiveUntil > now)
                            .Select(m => m.Web / 100));
                        t.Velocity = AbyssMovement.Accelerate(t.Velocity, intended * (float)web, Tick, t.Npc.VelocityTime);
                        t.Position += t.Velocity * (float)Tick;
                        t.Speed = t.Velocity.Length();
                        t.Range = Vector2.Distance(t.Position, ship);
                        t.Angular = AbyssMovement.Angular(t.Position - ship, t.Velocity - pilotVelocity);
                        if (now < t.WakeAt) continue;
                    }
                    else
                    {
                        var orbit = Math.Max(500, t.Npc.Orbit);
                        t.Speed = t.Range > orbit ? t.Npc.Chase : t.Npc.Cruise;
                        if (t.Range > orbit)
                            t.Range = Math.Max(orbit, t.Range - (t.Speed + (t.Range > heldRange ? speed : 0)) * Tick);
                        else if (t.Range < heldRange && speed > t.Speed)
                            t.Range = Math.Min(heldRange, t.Range + (speed - t.Speed) * Tick);
                    }
                    if (t.Range <= t.Npc.LockRange)
                        t.LockedAt ??= now + LockSeconds(t.Npc.Scan, sig);
                    else
                        t.LockedAt = null;
                }

                if (policy.Maneuver)
                {
                    foreach (var contact in targets.Where(t => !t.Alive || t.Range > lockRange)) contact.LockedByPlayerAt = null;
                    double Priority(Target t)
                    {
                        var pressure = t.Npc.Weapons.Sum(w => w.Volley.Sum() / w.Cycle *
                            (w.Spool.PerCycle > 0 ? 1.5 : 1));
                        var currentThreat = t.Npc.Effects.Where(e => e.Kind is "neut" or "web" or "scram")
                            .Sum(e => EffectFactor(e, t.Range));
                        var damageWeight = policy.DamageFirst ? .035 : .012;
                        var distanceWeight = t.Range / Math.Max(3000, safeRange);
                        var droneRange = drones.Any(d => !d.Abandoned) ? profile.DroneControl : 0;
                        var canEngage = t.Range <= Math.Max(safeRange * 1.3, droneRange);
                        return t.Priority + currentThreat * (cap < profile.Cap * .4 ? 4 : 2) +
                            pressure * damageWeight / (1 + distanceWeight) - (canEngage ? 0 : 4);
                    }
                    var contacts = targets.Where(t => t.Alive && t.Blocks && t.Range <= lockRange)
                        .OrderByDescending(Priority).ThenBy(t => t.Range).Take(profile.LockSlots).ToArray();
                    foreach (var contact in targets.Except(contacts)) contact.LockedByPlayerAt = null;
                    foreach (var contact in contacts) contact.LockedByPlayerAt ??= now + LockSeconds(scan, contact.Npc.Signature);
                    var best = contacts.FirstOrDefault(t => t.LockedByPlayerAt <= now);
                    if (target is null || !target.Alive || !contacts.Contains(target) ||
                        best is not null && (target.LockedByPlayerAt > now || Priority(best) > Priority(target) + 2))
                        target = best ?? contacts.FirstOrDefault();
                    lockedAt = target?.LockedByPlayerAt;
                }
                else if (target is null || !target.Alive || target.Range > lockRange)
                {
                    target = targets.Where(t => t.Alive && t.Blocks && t.Range <= lockRange)
                        .OrderByDescending(t => t.Priority).ThenBy(t => t.Range).FirstOrDefault();
                    lockedAt = target is null ? null : now + LockSeconds(scan, target.Npc.Signature);
                }
                foreach (var gun in armament)
                {
                    if (target is null || gun.LastTarget != target || !(lockedAt <= now)) gun.Spool = 0;
                }

                foreach (var t in targets.Where(t => t.Alive))
                {
                    for (var i = 0; i < t.Npc.Effects.Length; i++)
                    {
                        var e = t.Npc.Effects[i];
                        if (e.Cycle <= 0 || t.NextEffect[i] > now) continue;
                        if (e.Kind == "neut" && t.LockedAt <= now && EffectFactor(e, t.Range) is > 0 and var factor)
                        {
                            t.NextEffect[i] = now + e.Cycle;
                            cap = Math.Max(0, cap - e.Amount * factor * profile.NeutResonance);
                        }
                        else if (e.Kind is "armor_rep" or "shield_rep" or "remote_armor" or "remote_shield")
                        {
                            var layer = e.Kind.EndsWith("armor") || e.Kind == "armor_rep" ? 1 : 0;
                            var receiver = e.Kind.StartsWith("remote_") ? targets.Where(other =>
                                    other != t && other.Alive && EffectFactor(e, Separation(other, t)) > 0
                                    && other.Hp[layer] < other.Npc.Hp[layer])
                                .MaxBy(other => other.Npc.Hp[layer] - other.Hp[layer]) : t;
                            if (receiver is not null && receiver.Hp[layer] < receiver.Npc.Hp[layer])
                            {
                                var remote = receiver != t;
                                var amount = e.Amount * (remote ? EffectFactor(e, Separation(receiver, t)) : 1);
                                var lockDelay = remote ? LockSeconds(t.Npc.Scan, receiver.Npc.Signature) : 0;
                                var landing = now + lockDelay + (layer == 1 ? e.Cycle : 0);
                                npcRepairs.Enqueue((t, receiver, layer, amount), landing);
                                t.NextEffect[i] = now + e.Cycle + lockDelay;
                            }
                        }
                    }
                    if (!(t.LockedAt <= now))
                    {
                        Array.Clear(t.Shots);
                        continue;
                    }
                    for (var i = 0; i < t.Npc.Weapons.Length; i++)
                    {
                        var weapon = t.Npc.Weapons[i];
                        var missile = policy.Maneuver && weapon.FlightSpeed > 0 ? weapon.Application : null;
                        var flight = missile is not null
                            ? AbyssApplication.Intercept(ship - t.Position, pilotVelocity, weapon.FlightSpeed, missile.FlightRangeM)
                            : weapon.FlightSpeed > 0 ? t.Range / weapon.FlightSpeed : 0;
                        var factor = missile is null
                            ? Apply(weapon.Application, t.Range, t.Speed, policy.Maneuver ? pilotVelocity.Length() : speed,
                                sig, policy.Transversal, policy.Maneuver ? t.Angular : null) : 1;
                        if (flight is null || factor < 1e-9 || weapon.Spool.PerCycle > 0 && t.Range > weapon.Application.OptimalM + weapon.Application.FalloffM)
                        {
                            t.Shots[i] = 0;
                            continue;
                        }
                        if (t.NextShot[i] > now) continue;
                        var damage = Scale(weapon.Volley, factor * weapon.Spool.Multiplier(t.Shots[i]++));
                        hostiles.Enqueue(new(damage, null, missile, t.Npc.Id), now + flight.Value);
                        t.NextShot[i] = Next(t.NextShot[i], now, weapon.Cycle);
                    }
                }
                minCap = Math.Min(minCap, cap);
                if (cap <= 1e-6) firstCapEmpty ??= now - start;

                foreach (var module in modules)
                {
                    if (module.Ready > now) continue;
                    var m = profile.Module(module.Spec.Slot) ?? module.Spec;
                    if (m.Prop && (scrammed || policy.Maneuver && !traveling && !escaping && (!evading || !propMitigates || cap < profile.Cap * .16))) continue;
                    if (m.Assault && (!anyBlocks || damageReceived <= 0 ||
                        hp[primaryLayer] > fit.Hp[primaryLayer] * .55 && hp[2] >= fit.Hp[2])) continue;
                    if (m.Inject > 0 && module.Loaded >= m.ChargesPerCycle && fit.Cap - cap < Math.Min(m.Inject, fit.Cap * .6)) continue;
                    if (m.RepairLayer >= 0 && hp[m.RepairLayer] >= fit.Hp[m.RepairLayer] - Math.Max(1, m.Repair * .5) &&
                        !(m.RepairLayer == 1 && anyBlocks && largestHit > hp[0] + m.Repair * .5 && cap >= profile.Cap * .45))
                        continue;
                    if (m.Weapon is not null && (target is null || !(lockedAt <= now))) continue;
                    if (m.Web != 0 && (target is null || !(lockedAt <= now) || AbyssApplication.Falloff(target.Range, m.WebRange, m.WebFalloff) == 0)) continue;
                    if (m.AreaVolley is not null && !targets.Any(t => t.Alive && t.Range <= m.AreaRange)) continue;
                    if (policy.Maneuver && m.Weapon is not null && target is not null)
                    {
                        var alternate = profile.Ammo.GetValueOrDefault(m.Slot);
                        var current = CurrentModule(module);
                        var layer = Array.FindIndex(target.Hp, hp => hp > 0);
                        double Score(AbyssModule candidate) => candidate.Weapon is { } weapon && layer >= 0
                            ? WeaponUse(weapon, target, Disrupted(weapon)).Factor * RawDamage(weapon.Volley, target.Npc.Resonance[layer]) / candidate.Cycle : 0;
                        var best = alternate is null ? null : alternate.Append(m).Where(candidate => candidate.Charge is { } id
                            && id != module.Charge && cargo.GetValueOrDefault(id) >= candidate.ChargesPerCycle).MaxBy(Score);
                        if (best?.Charge is { } newCharge && Score(best) > Math.Max(.01,
                            module.Loaded > 0 || module.Charge is null || cargo.GetValueOrDefault(module.Charge.Value) > 0 ? Score(current) * 1.20 : 0))
                        {
                            if (module.Charge is { } oldCharge && module.Loaded > 0)
                            {
                                cargo[oldCharge] = cargo.GetValueOrDefault(oldCharge) + module.Loaded;
                                if (current.Crystal && module.Wear > 0)
                                    module.CrystalWear[oldCharge] = module.Wear;
                            }
                            module.Charge = newCharge;
                            module.Wear = module.CrystalWear.GetValueOrDefault(newCharge);
                            module.CrystalWear.Remove(newCharge);
                            module.Loaded = (int)Math.Min(best.Clip, cargo[newCharge]);
                            cargo[newCharge] -= module.Loaded;
                            module.Ready = now + Math.Max(Tick, best.Reload);
                            module.Spool = 0;
                            continue;
                        }
                        m = current;
                        if (Score(m) < .01) { module.Spool = 0; continue; }
                    }
                    var hot = policy.Maneuver && policy.BurstHeat ? profile.Hot.GetValueOrDefault(m.Slot) : null;
                    var heat = hot is { HeatDamage: > 0 } && module.HeatDamage + hot.HeatDamage <= hot.ModuleHp * .60 &&
                        (m.Prop && escaping || m.RepairLayer >= 0 && hp[m.RepairLayer] < fit.Hp[m.RepairLayer] * .55 ||
                            m.Weapon is not null && hp[primaryLayer] < fit.Hp[primaryLayer] * .85);
                    if (heat) m = AbyssFit.Overloaded(m, profile.Module(m.Slot)!, hot!);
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
                    if (m.Assault) assaultActivations.Add(now);
                    if (heat) { module.HeatDamage += m.HeatDamage; heatedCycles++; }
                    if (m.Prop) module.PropSpeed = heat ? profile.HotPropSpeed ?? profile.PropSpeed : profile.PropSpeed;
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
                    module.Ready = m.Hardener ? module.ActiveUntil + m.Reactivation :
                        Next(module.Ready, now, m.Cycle) + m.Reactivation;
                    if (m.RepairLayer == 0) repaired += Repair(hp, fit.Hp, 0, loaded ? m.LoadedRepair > 0 ? m.LoadedRepair : m.Repair : m.Repair);
                    if (m.RepairLayer > 0) repairs.Enqueue((m.RepairLayer, loaded && m.LoadedRepair > 0 ? m.LoadedRepair : m.Repair), module.ActiveUntil);
                    if (m.Web != 0) { module.LastTarget = target; module.Web = m.Web * AbyssApplication.Falloff(target!.Range, m.WebRange, m.WebFalloff); }
                    if (m.AreaVolley is { } area)
                        foreach (var nearby in targets.Where(t => t.Alive && t.Range <= m.AreaRange))
                            hostiles.Enqueue(new(area, nearby), now);
                    if (m.Weapon is not { } gun || target is null) continue;
                    if (module.LastTarget != target) { module.LastTarget = target; module.Spool = 0; }

                    var app = Disrupted(gun);
                    var (application, flight) = WeaponUse(gun, target, app);
                    if (application <= 0) { module.Spool = 0; continue; }
                    var missile = policy.Maneuver && gun.FlightSpeed > 0 ? app : null;
                    var payload = Scale(gun.Volley, (missile is null ? application : 1) * gun.Spool.Multiplier(module.Spool++));
                    hostiles.Enqueue(new(payload, target, missile), now + flight);
                    // Relative ranges bound the nominal chain. The adverse case uses primary only.
                    if (!policy.Adverse && gun.ChainTargets > 0 && application > 0)
                        foreach (var chained in targets.Where(t => t != target && t.Alive &&
                            Separation(t, target) <= gun.ChainRangeM)
                            .OrderBy(t => Separation(t, target)).Take(gun.ChainTargets))
                        {
                            var factor = DuelModel.Missile(app, 0, chained.Npc.Signature, chained.Speed);
                            hostiles.Enqueue(new(Scale(gun.Volley, factor), chained), now);
                        }
                    rangeLow = Math.Min(rangeLow, target.Range);
                    rangeHigh = Math.Max(rangeHigh, target.Range);
                }

                (double Factor, double Flight) WeaponUse(AbyssWeapon weapon, Target receiver, WeaponApplication app)
                {
                    if (policy.Maneuver && weapon.FlightSpeed > 0)
                    {
                        var flight = AbyssApplication.Intercept(receiver.Position - ship, receiver.Velocity,
                            weapon.FlightSpeed, app.FlightRangeM);
                        return flight is { } time ? (DuelModel.Missile(app, 0, receiver.Npc.Signature, receiver.Speed), time) : (0, 0);
                    }
                    if (weapon.Spool.PerCycle > 0 && receiver.Range > app.OptimalM + app.FalloffM) return (0, 0);
                    return (Apply(app, receiver.Range, speed, receiver.Speed, receiver.Npc.Signature,
                        policy.Transversal, policy.Maneuver ? receiver.Angular : null),
                        weapon.FlightSpeed > 0 ? receiver.Range / weapon.FlightSpeed : 0);
                }

                WeaponApplication Disrupted(AbyssWeapon weapon)
                {
                    var app = weapon.Application;
                    return effects.Count == 0 || weapon.ChainTargets > 0 ? app : app.Missile
                        ? app with { FlightRangeM = app.FlightRangeM * Modifier("guidance_disrupt", e => e.Amount, profile.DisruptionResonance),
                            ExplosionVelocity = app.ExplosionVelocity * Modifier("guidance_disrupt", e => e.Secondary, profile.DisruptionResonance),
                            ExplosionRadiusM = app.ExplosionRadiusM * Modifier("guidance_disrupt", e => e.Tertiary, profile.DisruptionResonance) }
                        : app with { OptimalM = app.OptimalM * Modifier("tracking_disrupt", e => e.Amount, profile.DisruptionResonance),
                            FalloffM = app.FalloffM * Modifier("tracking_disrupt", e => e.Secondary, profile.DisruptionResonance),
                            Tracking = app.Tracking * Modifier("tracking_disrupt", e => e.Tertiary, profile.DisruptionResonance) };
                }

                foreach (var drone in drones.Where(d => !d.Abandoned))
                {
                    var model = drone.Model;
                    var reach = target is { Alive: true } && lockedAt <= now && target.Range <= profile.DroneControl;
                    double distance;
                    double? angular = null;
                    if (policy.Maneuver)
                    {
                        var offset = (reach ? target!.Position : ship) - drone.Location;
                        var radius = reach ? Math.Max(500, model.OrbitM) : 0;
                        var heading = AbyssMovement.Direction(offset);
                        var closing = Math.Clamp(offset.Length() - radius, 0, model.TravelSpeed * Tick);
                        var orbiting = reach && closing < model.TravelSpeed * Tick * .25;
                        var motion = orbiting
                            ? AbyssMovement.Pilot(offset, model.OrbitSpeed, radius, false, true) + target!.Velocity
                            : heading * (float)(closing / Tick);
                        drone.Location += motion * (float)Tick;
                        distance = Vector2.Distance(drone.Location, reach ? target!.Position : ship);
                        drone.Deployed = reach || distance > 250;
                        if (reach) angular = AbyssMovement.Angular(target!.Position - drone.Location, target.Velocity - motion);
                        if (!reach || distance > radius + model.TravelSpeed * Tick) continue;
                    }
                    else
                    {
                        var destination = reach ? Math.Max(0, target!.Range - model.OrbitM) : 0;
                        drone.Position += Math.Clamp(destination - drone.Position, -model.TravelSpeed * Tick, model.TravelSpeed * Tick);
                        drone.Deployed = reach || drone.Position > 0;
                        if (!reach || Math.Abs(destination - drone.Position) > 1) continue;
                        distance = Math.Max(500, model.OrbitM);
                    }
                    if (drone.Ready > now) continue;
                    var factor = Apply(model.Application, Math.Max(500, distance), model.OrbitSpeed,
                        target!.Speed, target.Npc.Signature, policy.Transversal, angular);
                    hostiles.Enqueue(new(Scale(model.Volley, factor * model.Count), target), now);
                    drone.Ready = Next(drone.Ready, now, model.Cycle);
                }

                var resonance = profile.Defenses(slot => tank[slot].ActiveUntil > now);
                while (hostiles.TryPeek(out var hit, out var impact) && impact <= now)
                {
                    hostiles.Dequeue();
                    if (hit.Target is null)
                    {
                        var damage = hit.Missile is { } missile
                            ? Scale(hit.Damage, DuelModel.Missile(missile, 0, sig, pilotVelocity.Length())) : hit.Damage;
                        var actual = Damage(hp, resonance, damage, damageByLayer);
                        damageReceived += actual;
                        if (anyBlocks) combatDamage += actual;
                        if (actual > 0)
                        {
                            firstIncoming ??= now - start;
                            if (hit.Source is { } source)
                                damageByNpc[source] = damageByNpc.GetValueOrDefault(source) + actual;
                        }
                        if (fit.Hp[1] > 0 && hp[1] <= 1e-6) firstArmorGone ??= now - start;
                        largestHit = Math.Max(largestHit, actual);
                        minBuffer = Math.Min(minBuffer, hp.Sum());
                    }
                    else if (hit.Target.Alive)
                    {
                        var damage = hit.Missile is { } missile
                            ? Scale(hit.Damage, DuelModel.Missile(missile, 0, hit.Target.Npc.Signature, hit.Target.Speed)) : hit.Damage;
                        appliedDamage += Damage(hit.Target.Hp, hit.Target.Npc.Resonance, damage);
                        if (!hit.Target.Alive)
                        {
                            kills.Add(new(hit.Target.Npc.Id, now - previousKill));
                            previousKill = now;
                        }
                    }
                }
                if (anyBlocks) combatRepair += repaired - repairBeforeTick;
                lastSpeed = policy.Maneuver ? pilotVelocity.Length() : speed;
                lastSignature = sig;
                lastMode = profile.Mode;
                lastRange = (target ?? navigation)?.Range;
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
            return new(encounter, outcome, now - start, combat, fit.Cap > 0 ? minCap / fit.Cap : 0, missedRep, boosters,
                (double[])hp.Clone(), ammo, repaired, damageByLayer, FitStats.Layers[primaryLayer].Layer, repUncapped,
                [.. threats.Order()], kills, cap, ChargesLeft(injectorTypes, m => m.Spec.Inject > 0), appliedDamage,
                damageReceived, rangeLow, rangeHigh, minBuffer, largestHit, [.. dryCharges.Order()], firstCapEmpty, firstArmorGone,
                heatedCycles)
            {
                Entry = entry, Modes = modeChanges, FirstIncoming = firstIncoming, GateReached = gateReached,
                GateActivated = exitAt is { } end ? end - policy.GateSeconds - start : null, AbandonedDrones = abandonedDrones,
                CombatDamage = combatDamage, CombatRepair = combatRepair, AssaultActivations = assaultActivations,
                LastRangeM = lastRange, LastSpeed = lastSpeed, LastSignature = lastSignature, LastMode = lastMode,
                DamageByNpc = damageByNpc
            };
        }

        bool HasAmmo(Module module) => module.Loaded > 0 || module.Charge is not { } charge ||
            cargo.GetValueOrDefault(charge) > 0 || profile.Ammo.GetValueOrDefault(module.Spec.Slot)?
                .Any(a => a.Charge is { } alternative && cargo.GetValueOrDefault(alternative) > 0) == true;

        AbyssModule CurrentModule(Module module)
        {
            var ready = profile.Module(module.Spec.Slot) ?? module.Spec;
            return ready.Charge == module.Charge ? ready :
                profile.Ammo.GetValueOrDefault(ready.Slot)?.FirstOrDefault(m => m.Charge == module.Charge) ?? ready;
        }

        long ChargesLeft(long[] types, Func<Module, bool> matches) =>
            types.Sum(id => cargo.GetValueOrDefault(id)) + modules.Where(matches).Sum(m => (long)m.Loaded);

        double Separation(Target a, Target b) => policy.Maneuver ? Vector2.Distance(a.Position, b.Position) : Math.Abs(a.Range - b.Range);
    }

    internal static double PreferredRange(AbyssFit profile, AbyssNpc npc, IEnumerable<AbyssModule> armament, double fallback)
    {
        var weapons = armament.ToArray();
        var normal = weapons.Select(m => Reach(m.Weapon!.Application))
            .DefaultIfEmpty(profile.Drones.Length > 0 ? profile.DroneControl * .65 : fallback).Max();
        if (weapons.Length > 0)
        {
            var web = npc.Effects.Where(e => e.Kind == "web").Aggregate(1.0, (factor, e) =>
                factor * Math.Max(.05, 1 + e.Amount * profile.WebResonance / 100));
            var speed = profile.PropSpeed * web;
            const double tightOrbit = 1800;
            // Slow-tracking guns can be defeated by spiraling in, even when their optimal exceeds ours.
            var canOrbit = npc.Weapons.Length > 0 && npc.Weapons.All(w => !w.Application.Missile &&
                w.Application.OptimalM + w.Application.FalloffM >= normal &&
                DuelModel.Turret(w.Application, tightOrbit, speed * .72 / tightOrbit, profile.PropSignature) < .15);
            if (canOrbit && speed > npc.Cruise * 1.15) return tightOrbit;

            var hostile = npc.Effects.Where(e => e.Kind is "neut" or "web" or "scram")
                .Select(e => e.Range + e.Falloff * .5).DefaultIfEmpty().Max();
            var longRange = weapons.SelectMany(m => profile.Ammo.GetValueOrDefault(m.Slot) ?? [])
                .Select(m => Reach(m.Weapon!.Application)).DefaultIfEmpty(normal).Max();
            if (profile.PropSpeed > npc.Chase && hostile > 0)
            {
                if (longRange >= hostile + 1000) normal = Math.Max(normal, hostile + 1000);
                else if (hostile < normal * 1.35) normal = Math.Max(normal, hostile + 1000);
            }
            if (npc.Orbit < normal && npc.Chase > profile.PropSpeed * 1.15 && hostile == 0)
                normal = Math.Max(normal * .42, npc.Orbit);
            // Application fits can close to use their own webs when enemies would orbit beyond them.
            var webRange = profile.Modules.Where(m => m.Web < 0).Select(m => m.WebRange).DefaultIfEmpty().Min();
            if (webRange > hostile && normal > webRange && profile.PropSpeed > npc.Cruise &&
                weapons.All(m => m.Weapon!.Application.Missile))
                normal = webRange * .85;
        }
        return Math.Clamp(normal, 1800, Math.Max(1800, profile.LockRange * .9));

        static double Reach(WeaponApplication w) => w.Missile ? w.FlightRangeM * .72 : w.OptimalM + .15 * w.FalloffM;
    }

    private static double RawDamage(double[] volley, double[] resonance) =>
        volley[0] * resonance[0] + volley[1] * resonance[1] + volley[2] * resonance[2] + volley[3] * resonance[3];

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

    private static double EffectFactor(AbyssEffect effect, double range) =>
        AbyssApplication.Falloff(range, effect.Range, effect.Falloff);

    private static double Apply(WeaponApplication w, double range, double sourceSpeed, double targetSpeed, double sig, double transversal, double? angular = null)
        => w.Missile ? DuelModel.Missile(w, range, sig, targetSpeed)
            : DuelModel.Turret(w, range, angular ?? transversal * Math.Max(sourceSpeed, targetSpeed) / Math.Max(500, range), sig);

    private static double Repair(double[] hp, double[] max, int layer, double amount)
    {
        var actual = Math.Min(amount, Math.Max(0, max[layer] - hp[layer]));
        hp[layer] += actual;
        return actual;
    }

    internal static double Damage(double[] hp, double[][] resonance, double[] volley, double[]? byLayer = null)
    {
        double remaining = 1, total = 0;
        for (var i = 0; i < hp.Length && remaining > 0; i++)
        {
            if (hp[i] <= 0) continue;
            var damage = RawDamage(volley, resonance[i]) * remaining;
            if (damage <= 0) break;
            var taken = Math.Min(damage, hp[i]);
            hp[i] -= taken;
            if (byLayer is not null) byLayer[i] += taken;
            total += taken;
            remaining *= 1 - taken / damage;
        }
        return total;
    }
}
