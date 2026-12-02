using System.Numerics;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssEncounter(AbyssRoom Room, (AbyssNpc Npc, AbyssMember Member)[] Members)
{
    public double[] Paper => AbyssNpc.Paper(Members.Select(m => (m.Npc, m.Member.Count)));
    public double Neut => Members.Sum(m => m.Member.Count * m.Npc.NeutCeiling);

    internal static AbyssEncounter? Read(AbyssRoom room, string weather, SdeLite sde, DogmaData dogma,
        AbyssWeather model, Dictionary<long, AbyssNpc?> cache)
    {
        var members = new List<(AbyssNpc, AbyssMember)>(room.Members.Length);
        foreach (var member in room.Members)
        {
            if (!cache.TryGetValue(member.TypeId, out var npc))
            {
                try { npc = AbyssNpc.Read(member.TypeId, sde, dogma, model); }
                catch (InvalidDataException) { npc = null; }
                cache[member.TypeId] = npc;
            }
            if (npc is not null) members.Add((npc, member.InWeather(weather)));
        }
        return members.Count == room.Members.Length ? new(room, [.. members]) : null;
    }
}

internal static class AbyssSimulation
{
    public const int Budget = 1200, Reserve = 120;
    private const double Tick = 0.5;
    // Look far enough ahead to start turning before a short EWAR pulse can land.
    private const double ManeuverLookahead = 5;
    // Rescore during a weapon cycle. Use the reload policy’s 20% margin before interrupting spool.
    private const double AssessmentInterval = 2, SwitchMargin = 1.2;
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
        public Dictionary<(long Target, string Drone), DroneFire> DroneFireByTarget { get; init; } = [];
    }
    internal sealed class DroneFire(double firstShot)
    {
        public double FirstShot { get; } = firstShot;
        public double LastShot { get; set; } = firstShot;
        public int Shots { get; set; }
        public double ExpectedHits { get; set; }
        public double AppliedDamage { get; set; }
        public double AngleSum { get; set; }
        public double RangeSum { get; set; }
        public double SpeedSum { get; set; }
    }
    internal sealed record PocketEntry(double[] Hp, double Cap, long Boosters, long Ammo, string? Mode, int Drones = 0);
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
        public double StaticPriority => Npc.NeutCeiling > 0 ? 4 : Npc.Effects.Any(e => e.Kind is "web" or "scram") ? 3
            : Npc.Effects.Any(e => e.Kind.StartsWith("remote_")) ? 2 : 1;
    }

    private readonly record struct Impact(double[] Damage, Target? Target, WeaponApplication? Missile = null, long? Source = null,
        DroneFire? Drone = null);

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
        public Vector2 Location, Velocity;
        public Target? AssignedTarget;
        public bool Orbiting;
    }

    internal static RunResult Run(AbyssFit fit, IReadOnlyList<AbyssEncounter> rooms, Policy policy,
        CancellationToken ct = default, bool recordDroneFire = false)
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
                ChargesLeft(ammoTypes, m => m.Spec.Weapon is not null), profile.Mode,
                drones.Where(d => !d.Abandoned).Sum(d => d.Model.Count));
            var gate = policy.GateM;
            double? exitAt = null, combat = null, missedRep = null;
            double minCap = cap, repaired = 0, combatRepair = 0, combatDamage = 0, previousKill = start, appliedDamage = 0;
            double rangeLow = policy.EntryM, rangeHigh = policy.EntryM, damageReceived = 0;
            int boosters = 0, heatedCycles = 0, abandonedDrones = 0;
            long ammo = 0;
            var damageByLayer = new double[3];
            var damageByNpc = new Dictionary<long, double>();
            var droneFireByTarget = recordDroneFire ? new Dictionary<(long Target, string Drone), DroneFire>() : null;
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
                drone.AssignedTarget = null;
                drone.Orbiting = false;
                drone.Velocity = Vector2.Zero;
            }
            Target? target = null;
            var targetScores = new Dictionary<Target, (double Relief, double Seconds)>();
            double nextAssessment = start;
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

                var aim = target is { Alive: true } ? target : targets.Where(t => t.Alive && t.Blocks).MinBy(t => t.Range);
                var weapons = policy.Maneuver && anyBlocks ? armament.Where(HasAmmo).Select(CurrentModule).ToArray() : [];
                var safeRange = heldRange;
                var navigation = aim;
                var standoff = 0.0;
                var gunReach = 0.0;
                if (policy.Maneuver && anyBlocks)
                {
                    SetNavigation();
                    if (now >= canSwitchAt && fit.Modes.Count > 0)
                    {
                        var reposition = navigation is null || navigation.Range > safeRange * 1.45 ||
                            navigation.Range < safeRange * .7 && standoff > 0;
                        var contested = hp[primaryLayer] < fit.Hp[primaryLayer] * .9 && damageReceived > 0;
                        var mode = reposition && (safeRange < 4000 || !contested || navigation is null) ? "propulsion" :
                            contested ? "defense" : "sharpshooter";
                        if (fit.Modes.TryGetValue(mode, out var next) && next.Mode != profile.Mode)
                        {
                            profile = next;
                            canSwitchAt = now + AbyssMovement.ModeCooldown;
                            modeChanges.Add(new(mode, now));
                            weapons = armament.Where(HasAmmo).Select(CurrentModule).ToArray();
                            SetNavigation();
                        }
                    }
                }
                else if (policy.Maneuver && now >= canSwitchAt && fit.Modes.TryGetValue("propulsion", out var travelMode)
                    && travelMode.Mode != profile.Mode)
                {
                    profile = travelMode;
                    canSwitchAt = now + AbyssMovement.ModeCooldown;
                    modeChanges.Add(new("propulsion", now));
                }

                void SetNavigation()
                {
                    navigation = aim;
                    safeRange = aim is null ? heldRange : PreferredRange(profile, aim.Npc, weapons, heldRange);
                    var longest = armament.SelectMany(WeaponOptions).MaxBy(m => WeaponReach(m.Weapon!.Application));
                    gunReach = longest?.Weapon is { } gun ? WeaponReach(gun.Application) : 0;
                    var reach = Math.Min(profile.LockRange, gunReach > 0 ? gunReach : drones.Any(d => !d.Abandoned) ? profile.DroneControl : 0);
                    var preferredVelocity = aim is null ? Vector2.Zero :
                        AbyssMovement.Pilot(aim.Position - ship, profile.PropSpeed, safeRange, false, true);
                    var fastSupport = targets.Any(t => t.Alive && t.Npc.Chase > profile.PropSpeed && t.Npc.Orbit < reach &&
                        t.Npc.Effects.Any(e => e.Kind is "web" or "paint" || e.Kind == "scram" && profile.Mwd));
                    var largestBreach = 0.0;
                    var guarding = false;
                    standoff = 0;
                    foreach (var threat in targets)
                    {
                        if (!threat.Alive || threat == aim && safeRange < 4000 || profile.PropSpeed <= threat.Npc.Chase) continue;
                        // Let faster application support close on its own while maintaining speed against longer-range launchers.
                        var guard = fastSupport && threat.Npc.Weapons.Any(w => w.Application.Missile && w.Application.FlightRangeM > reach &&
                            DuelModel.Missile(w.Application, 0, profile.PropSignature, profile.PropSpeed) <
                            DuelModel.Missile(w.Application, 0, profile.Signature, profile.Speed));
                        var envelope = StandoffRange(threat.Npc, reach, safeRange, profile, weapons);
                        if (guard)
                            envelope = Math.Max(envelope, PreferredRange(profile, threat.Npc, longest is null ? [] : [longest],
                                heldRange, friendlyWebs: false));
                        if (envelope <= 0) continue;
                        var offset = threat.Position - ship;
                        var forecast = offset + (threat.Velocity - preferredVelocity) * (float)ManeuverLookahead;
                        var breach = envelope - forecast.Length();
                        if ((guarding && !guard) || (guard == guarding && breach <= largestBreach)) continue;
                        largestBreach = breach;
                        guarding = guard;
                        navigation = threat;
                        standoff = envelope;
                    }
                    if (standoff > 0) safeRange = standoff;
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
                var escaping = navigation is not null && (standoff > 0 || navigation.Range < safeRange * .88);
                var traveling = !anyBlocks ? gate > AbyssMovement.GateActivationRange : navigation is not null && navigation.Range > safeRange * 1.16;
                var propMitigates = profile.PropSpeed * profile.Signature > profile.Speed * profile.PropSignature * 1.05;
                if (policy.Maneuver)
                {
                    var leaving = !anyBlocks || navigation is null;
                    var destination = leaving ? gatePosition : navigation!.Position;
                    var desiredVelocity = !leaving || gate > AbyssMovement.GateActivationRange
                        ? AbyssMovement.Pilot(destination - ship, speed, safeRange, leaving, evading) : Vector2.Zero;
                    if (!leaving && standoff > 0)
                    {
                        desiredVelocity = AbyssMovement.HoldSeparation(destination - ship, navigation!.Velocity, pilotVelocity, speed, safeRange, ManeuverLookahead);
                        if (aim is not null)
                        {
                            // Keep the primary in weapon range where possible, or in drone control while closing.
                            var reach = gunReach > 0 && aim.Range <= gunReach ? gunReach :
                                Math.Max(gunReach, drones.Any(d => !d.Abandoned) ? profile.DroneControl : 0);
                            desiredVelocity = AbyssMovement.KeepInReach(desiredVelocity, aim.Position - ship, aim.Velocity,
                                speed, Math.Min(reach, lockRange), ManeuverLookahead);
                        }
                    }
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

                if (policy.Maneuver && anyBlocks)
                {
                    if (now >= nextAssessment || target is not { Alive: true })
                    {
                        AssessTargets();
                        nextAssessment = now + AssessmentInterval;
                    }
                    var contacts = targets.Where(t => t.Alive && t.Range <= lockRange && targetScores.ContainsKey(t))
                        .OrderByDescending(t => targetScores[t].Relief).ThenBy(t => targetScores[t].Seconds)
                        .Take(profile.LockSlots).ToArray();
                    foreach (var contact in targets.Except(contacts)) contact.LockedByPlayerAt = null;
                    foreach (var contact in contacts) contact.LockedByPlayerAt ??= now + LockSeconds(scan, contact.Npc.Signature);
                    var best = contacts.FirstOrDefault(t => t.LockedByPlayerAt <= now);
                    if (target is null || !contacts.Contains(target) ||
                        best is not null && (target.LockedByPlayerAt > now || targetScores[best].Relief > targetScores[target].Relief * SwitchMargin))
                        target = best ?? contacts.FirstOrDefault();
                    lockedAt = target?.LockedByPlayerAt;
                }
                else if (policy.Maneuver)
                {
                    target = null;
                    lockedAt = null;
                }
                else if (target is null || !target.Alive || target.Range > lockRange)
                {
                    target = targets.Where(t => t.Alive && t.Blocks && t.Range <= lockRange)
                        .OrderByDescending(t => t.StaticPriority).ThenBy(t => t.Range).FirstOrDefault();
                    lockedAt = target is null ? null : now + LockSeconds(scan, target.Npc.Signature);
                }
                void AssessTargets()
                {
                    var live = targets.Where(t => t.Alive).ToArray();
                    var defensiveResonance = profile.Defenses(slot => tank[slot].ActiveUntil > now)[primaryLayer];
                    // Peak recharge follows the same curve as Recharge(), at 25% capacitor.
                    var peakRecharge = profile.CapRecharge > 0 ? 2.5 * profile.Cap / profile.CapRecharge : 0;
                    var capDemand = profile.Modules.Where(m => m.Cycle > 0).Sum(m => m.Cap / m.Cycle);
                    var repairDemand = profile.Modules.Where(m => m.RepairLayer == primaryLayer && m.Cap > 0 && m.Cycle > 0).ToArray();
                    var repCap = repairDemand.Sum(m => m.Cap / m.Cycle);
                    var repPerCap = repCap > 0 ? repairDemand.Sum(m => m.Repair / m.Cycle) / repCap : 0;
                    var neut = live.ToDictionary(t => t, t => t.Npc.Effects.Where(e => e.Kind == "neut" && e.Cycle > 0)
                        .Sum(e => e.Amount * EffectFactor(e, t.Range) * profile.NeutResonance / e.Cycle));
                    var totalNeut = neut.Values.Sum();
                    var chargeReserve = repairDemand.Sum(m => m.Cap);

                    (double Speed, double Signature) IncomingMotion(Target? without)
                    {
                        var modifiers = live.Where(t => t != without && t.Range <= t.Npc.LockRange)
                            .SelectMany(t => t.Npc.Effects.Select((e, i) =>
                                (Effect: e, Factor: Math.Max(t.AppliedEffect[i], EffectFactor(e, t.Range))))).ToArray();
                        var useProp = !profile.Mwd || !modifiers.Any(e => e.Effect.Kind == "scram" && e.Factor > 0);
                        var web = AbyssApplication.Stacked(modifiers.Where(e => e.Effect.Kind == "web")
                            .Select(e => e.Effect.Amount * e.Factor * profile.WebResonance / 100));
                        var paint = AbyssApplication.Stacked(modifiers.Where(e => e.Effect.Kind == "paint")
                            .Select(e => e.Effect.Amount * e.Factor / 100));
                        var maneuverSpeed = useProp ? profile.PropSpeed : profile.Speed;
                        var signature = useProp ? profile.PropSignature : profile.Signature;
                        return (maneuverSpeed * web, signature * paint);
                    }

                    double Incoming(Target t, (double Speed, double Signature) motion) =>
                        t.Npc.Weapons.Select((w, i) =>
                        {
                            var app = w.Application;
                            var range = Math.Min(t.Range, Math.Max(t.Npc.Orbit, t.Range - t.Npc.Chase * ManeuverLookahead));
                            if (range > t.Npc.LockRange || w.Spool.PerCycle > 0 && range > app.OptimalM + app.FalloffM) return 0;
                            var angular = t.Angular * motion.Speed / Math.Max(1, speed);
                            return Apply(app, range, t.Speed, motion.Speed, motion.Signature, policy.Transversal, angular) *
                                RawDamage(w.Volley, defensiveResonance) * w.Spool.Multiplier(t.Shots[i]) / w.Cycle;
                        }).Sum();

                    var motion = IncomingMotion(null);
                    var direct = live.ToDictionary(t => t, t => Incoming(t, motion));
                    var roomDps = direct.Values.Sum();
                    targetScores.Clear();
                    foreach (var t in live)
                    {
                        var relief = direct[t];
                        var (seconds, appliedDps) = KillTime(t);
                        if (!policy.DamageFirst)
                        {
                            if (t.Npc.Effects.Any(e => e.Kind is "web" or "paint" or "scram"))
                            {
                                var without = IncomingMotion(t);
                                relief += Math.Max(0, roomDps - direct[t] - live.Where(other => other != t).Sum(other => Incoming(other, without)));
                            }
                            // A neut only denies a repair during this engagement if regen and stored charge cannot cover the draw.
                            var capBuffer = Math.Max(0, cap - chargeReserve) / seconds;
                            var netNeut = Math.Min(neut[t], Math.Max(0, totalNeut + capDemand - peakRecharge - capBuffer));
                            relief += netNeut * repPerCap;
                            foreach (var e in t.Npc.Effects.Where(e => e.Kind.StartsWith("remote_") && e.Cycle > 0))
                            {
                                var layer = e.Kind == "remote_armor" ? 1 : 0;
                                // Value repairs by the extra time they can keep the room shooting.
                                var repairDps = live.Where(other => other != t && other.Npc.Hp[layer] > 0)
                                    .Select(other => e.Amount * EffectFactor(e, Separation(t, other)) /
                                        (e.Cycle + LockSeconds(t.Npc.Scan, other.Npc.Signature))).DefaultIfEmpty().Max();
                                if (appliedDps > 0) relief += roomDps * Math.Min(1, repairDps / appliedDps);
                            }
                        }
                        if (t.Blocks || relief > 0) targetScores[t] = (relief / seconds, seconds);
                    }
                }

                (double Seconds, double AppliedDps) KillTime(Target t)
                {
                    Span<double> dps = stackalloc double[3] { 0, 0, 0 };
                    var firstDamage = double.PositiveInfinity;
                    var layer = Array.FindIndex(t.Hp, h => h > 0);
                    if (layer < 0) return (double.PositiveInfinity, 0);
                    var lockDelay = t.LockedByPlayerAt is { } at ? Math.Max(0, at - now) : LockSeconds(scan, t.Npc.Signature);
                    var closeSpeed = Math.Max(1, profile.PropSpeed + t.Npc.Chase);
                    var web = AbyssApplication.Stacked(profile.Modules.Where(m => m.Web < 0)
                        .Select(m => m.Web * AbyssApplication.Falloff(t.Range, m.WebRange, m.WebFalloff) / 100));
                    var targetSpeed = Math.Min(t.Speed, Math.Max(t.Npc.Chase, t.Npc.Cruise) * web);
                    foreach (var module in armament)
                    {
                        AbyssModule? best = null;
                        double bestFactor = 0, bestDelay = 0, bestRate = 0;
                        foreach (var m in WeaponOptions(module))
                        {
                            var weapon = m.Weapon!;
                            var app = Disrupted(weapon);
                            var reach = WeaponReach(app);
                            var (application, flight) = WeaponUse(weapon, t, app);
                            var approach = Math.Max(0, t.Range - reach) / closeSpeed;
                            if (app.Missile && application > 0)
                                application = DuelModel.Missile(app, 0, t.Npc.Signature, targetSpeed);
                            if (application <= 1e-9 || approach > 0)
                            {
                                var range = Math.Min(t.Range, reach);
                                application = Apply(app, range, speed, targetSpeed, t.Npc.Signature, policy.Transversal, t.Angular);
                                flight = weapon.FlightSpeed > 0 ? range / weapon.FlightSpeed : 0;
                            }
                            var reload = m.Charge != module.Charge || m.Charge is not null && module.Loaded < m.ChargesPerCycle ? m.Reload : 0;
                            var delay = Math.Max(lockDelay + reload, Math.Max(0, module.Ready - now)) + approach + flight;
                            var factor = application * weapon.Spool.Multiplier(module.LastTarget == t ? module.Spool : 0) / m.Cycle;
                            var rate = RawDamage(weapon.Volley, t.Npc.Resonance[layer]) * factor;
                            var effectiveRate = rate > 0 ? t.Hp[layer] / (delay + t.Hp[layer] / rate) : 0;
                            if (effectiveRate <= bestRate) continue;
                            (best, bestFactor, bestDelay, bestRate) = (m, factor, delay, effectiveRate);
                        }
                        if (best is null) continue;
                        firstDamage = Math.Min(firstDamage, bestDelay);
                        for (var i = layer; i < 3; i++) dps[i] += RawDamage(best.Weapon!.Volley, t.Npc.Resonance[i]) * bestFactor;
                    }
                    foreach (var drone in drones.Where(d => !d.Abandoned))
                    {
                        var model = drone.Model;
                        var range = Math.Max(500, model.OrbitM);
                        var velocity = AbyssMovement.Direction(t.Velocity) * (float)targetSpeed;
                        var offset = velocity.LengthSquared() > 0 ? AbyssMovement.Direction(velocity) * (float)range
                            : new Vector2((float)range, 0);
                        if (drone.AssignedTarget == t && drone.Orbiting)
                            offset = t.Position - drone.Location;
                        var orbit = AbyssMovement.DroneOrbit(offset, velocity, model.OrbitSpeed, range, Tick);
                        var factor = Apply(model.Application, Math.Max(500, offset.Length()), model.OrbitSpeed, targetSpeed,
                            t.Npc.Signature, policy.Transversal, AbyssMovement.Angular(offset, velocity - orbit)) * model.Count / model.Cycle;
                        for (var i = layer; i < 3; i++) dps[i] += RawDamage(model.Volley, t.Npc.Resonance[i]) * factor;
                        var closing = Math.Max(0, t.Range - profile.DroneControl) / closeSpeed;
                        var flight = Math.Max(0, Vector2.Distance(t.Position, drone.Location) - range) / Math.Max(1, model.TravelSpeed);
                        if (factor > 0) firstDamage = Math.Min(firstDamage, Math.Max(lockDelay + closing + flight, drone.Ready - now));
                    }
                    foreach (var m in profile.Modules.Where(m => m.AreaVolley is not null && t.Range <= m.AreaRange))
                    {
                        for (var i = layer; i < 3; i++) dps[i] += RawDamage(m.AreaVolley!, t.Npc.Resonance[i]) / m.Cycle;
                        firstDamage = 0;
                    }
                    var seconds = firstDamage;
                    for (var i = layer; i < 3; i++)
                        if (t.Hp[i] > 0) seconds += dps[i] > 0 ? t.Hp[i] / dps[i] : double.PositiveInfinity;
                    return (Math.Max(Tick, seconds), dps[layer]);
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
                    if (consumes && module.Loaded < m.ChargesPerCycle && m.Charge is { } id &&
                        m.Clip >= m.ChargesPerCycle && cargo.GetValueOrDefault(id) >= m.ChargesPerCycle - module.Loaded)
                    {
                        var added = (int)Math.Min(m.Clip - module.Loaded, cargo[id]);
                        module.Loaded += added;
                        cargo[id] -= added;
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
                    var need = loaded ? m.Cap : m.UnchargedCap ?? m.Cap;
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

                var inControl = target is { Alive: true } && lockedAt <= now && target.Range <= profile.DroneControl;
                foreach (var drone in drones.Where(d => !d.Abandoned))
                {
                    var model = drone.Model;
                    var receiver = target;
                    double distance;
                    double? angular = null;
                    if (policy.Maneuver)
                    {
                        if (inControl && drone.AssignedTarget != target)
                        {
                            drone.AssignedTarget = target;
                            drone.Orbiting = false;
                        }
                        // Command range applies to a new order. An engaged flight can keep pursuing.
                        receiver = anyBlocks && drone.AssignedTarget is { Alive: true } ? drone.AssignedTarget : null;
                        if (!drone.Deployed)
                        {
                            drone.Location = ship;
                            drone.Velocity = Vector2.Zero;
                        }
                        var radius = receiver is not null ? Math.Max(500, model.OrbitM) : 0;
                        var offset = (receiver?.Position ?? ship) - drone.Location;
                        var previousOffset = offset - (receiver?.Velocity ?? Vector2.Zero) * (float)Tick;
                        // Approach to the orbit radius. Keep the MWD off until we drift past weapon optimal.
                        drone.Orbiting = receiver is not null && offset.Length() <= (drone.Orbiting
                            ? Math.Max(radius, model.Application.OptimalM) : radius + model.OrbitSpeed * Tick);
                        var desired = drone.Orbiting
                            ? AbyssMovement.DroneOrbit(previousOffset, receiver!.Velocity, model.OrbitSpeed, radius, Tick)
                            : AbyssMovement.Direction(offset) * (float)(receiver is not null ? model.TravelSpeed :
                                Math.Min(offset.Length() / Tick, model.TravelSpeed));
                        drone.Velocity = model.VelocityTime > 0
                            ? AbyssMovement.Accelerate(drone.Velocity, desired, Tick, model.VelocityTime) : desired;
                        drone.Location += drone.Velocity * (float)Tick;
                        distance = Vector2.Distance(drone.Location, receiver?.Position ?? ship);
                        drone.Deployed = receiver is not null || distance > 250;
                        if (receiver is null || distance > Math.Max(radius, WeaponReach(model.Application))) continue;
                        angular = AbyssMovement.Angular(receiver.Position - drone.Location, receiver.Velocity - drone.Velocity);
                    }
                    else
                    {
                        var destination = inControl ? Math.Max(0, target!.Range - model.OrbitM) : 0;
                        drone.Position += Math.Clamp(destination - drone.Position, -model.TravelSpeed * Tick, model.TravelSpeed * Tick);
                        drone.Deployed = inControl || drone.Position > 0;
                        if (!inControl || Math.Abs(destination - drone.Position) > 1) continue;
                        distance = Math.Max(500, model.OrbitM);
                    }
                    if (receiver is null || drone.Ready > now) continue;
                    var range = Math.Max(500, distance);
                    var transversal = angular ?? policy.Transversal * Math.Max(model.OrbitSpeed, receiver.Speed) / range;
                    var chance = DuelModel.TurretHitChance(model.Application, range, transversal, receiver.Npc.Signature);
                    var factor = DuelModel.TurretDamageForChance(chance);
                    DroneFire? fire = null;
                    if (droneFireByTarget is not null)
                    {
                        var key = (receiver.Npc.Id, model.Name);
                        if (!droneFireByTarget.TryGetValue(key, out fire))
                            droneFireByTarget.Add(key, fire = new(now - start));
                        fire.LastShot = now - start;
                        fire.Shots += model.Count;
                        fire.ExpectedHits += chance * model.Count;
                        fire.AngleSum += transversal * model.Count;
                        fire.RangeSum += range * model.Count;
                        fire.SpeedSum += receiver.Speed * model.Count;
                    }
                    hostiles.Enqueue(new(Scale(model.Volley, factor * model.Count), receiver, Drone: fire), now);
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
                        var actual = Damage(hit.Target.Hp, hit.Target.Npc.Resonance, damage);
                        appliedDamage += actual;
                        if (hit.Drone is { } fire) fire.AppliedDamage += actual;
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
                DamageByNpc = damageByNpc, DroneFireByTarget = droneFireByTarget ?? []
            };
        }

        bool HasAmmo(Module module) => WeaponOptions(module).Any();

        IEnumerable<AbyssModule> WeaponOptions(Module module)
        {
            var original = profile.Module(module.Spec.Slot) ?? module.Spec;
            return (profile.Ammo.GetValueOrDefault(original.Slot) ?? []).Prepend(original)
                .Where(choice => choice.Charge is not { } charge ||
                    cargo.GetValueOrDefault(charge) >= choice.ChargesPerCycle ||
                    charge == module.Charge && module.Loaded >= choice.ChargesPerCycle);
        }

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

    private static double WeaponReach(WeaponApplication weapon) =>
        weapon.Missile ? weapon.FlightRangeM : weapon.OptimalM + weapon.FalloffM;

    private static double StandoffRange(AbyssNpc npc, double reach, double preferred, AbyssFit fit, AbyssModule[] weapons)
    {
        // One kilometre of room to turn at the edge of the envelope, as in PreferredRange.
        const double turnMargin = 1000;
        // Use the existing web/neut buffer and the application cutoff at three falloffs for other EWAR.
        var ewar = npc.Effects.Where(e => e.Kind is "web" or "neut" or "paint" or "damp" ||
            e.Kind == "scram" && fit.Mwd ||
            e.Kind == "tracking_disrupt" && weapons.Any(m => !m.Weapon!.Application.Missile) ||
            e.Kind == "guidance_disrupt" && weapons.Any(m => m.Weapon!.Application.Missile))
            .Select(e => Math.Min(npc.LockRange, e.Range + (e.Kind is "web" or "neut" ? .5 : 3) * e.Falloff) + turnMargin)
            .Where(range => range <= reach).DefaultIfEmpty().Max();
        // Break spool where it fits the firing course. Ordinary turret falloff is gradual.
        var fire = npc.Weapons.Where(w => w.Application.Missile || w.Spool.PerCycle > 0)
            .Select(w => (Range: Math.Min(npc.LockRange, WeaponReach(w.Application)) + turnMargin,
                Reach: w.Application.Missile ? reach : Math.Min(reach, preferred)))
            .Where(w => w.Range <= w.Reach).Select(w => w.Range).DefaultIfEmpty().Max();
        return Math.Max(ewar, fire);
    }

    internal static double PreferredRange(AbyssFit profile, AbyssNpc npc, IEnumerable<AbyssModule> armament, double fallback, bool friendlyWebs = true)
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
            if (friendlyWebs && webRange > hostile && normal > webRange && profile.PropSpeed > npc.Cruise &&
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
