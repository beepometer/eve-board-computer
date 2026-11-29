using System.Runtime.CompilerServices;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>
/// The phase C estimators on top of the fight state: enemy counts from fire cadence, the "shield gone"
/// anchor from hit sizes, range from hit quality, and the crystal choice from the targets' resists.
/// Every number here is an estimate; it is shown or spoken only when its confidence says so.
/// </summary>
public sealed partial class FightState
{
    private static readonly TimeSpan EstimatorMemory = TimeSpan.FromSeconds(60);

    /// <summary>Reference hits per NPC weapon, taken at the start while the shield is surely up.</summary>
    private const int ReferenceHits = 6;

    // Incoming shots (hits and misses) per NPC name and weapon, for the cadence
    private readonly List<(DateTime Time, string Who, string Weapon)> _fire = [];
    // Your shots: target, weapon, hit word (null = a miss), for the range estimate
    private readonly List<(DateTime Time, string Target, string Weapon, string? Quality)> _shotLog = [];
    // Hit sizes per NPC name and weapon: while the shield was surely up, and since it may have broken
    private readonly Dictionary<string, List<double>> _shieldHits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(DateTime Time, double Amount)>> _laterHits = new(StringComparer.Ordinal);
    private bool _shieldPinned;
    private readonly HashSet<string> _crystalSaid = [];

    /// <summary>When the hit sizes said the shield broke (this fight), or null.</summary>
    public DateTime? ShieldGoneAt { get; private set; }

    private void ResetEstimators()
    {
        _playerFire.Clear();
        _fire.Clear(); _shotLog.Clear(); _shieldHits.Clear(); _laterHits.Clear(); _crystalSaid.Clear();
        _shieldPinned = false;
        ShieldGoneAt = null;
    }

    private void TrimEstimators(DateTime time)
    {
        var cut = time - EstimatorMemory;
        _fire.RemoveAll(x => x.Time < cut);
        _shotLog.RemoveAll(x => x.Time < cut);
    }

    /// <summary>A pilot or measured value with a shield above zero: the shield is back, look again.</summary>
    private void ShieldBack()
    {
        _shieldPinned = false;
        _laterHits.Clear();
        ShieldGoneAt = null;
    }

    /// <summary>
    /// An NPC's shot at you, before its damage is booked: kept for the cadence, and its size for the
    /// layer fingerprint. Returns the "shield gone" call when the sizes say so.
    /// </summary>
    private Call? RecordIncoming(DateTime time, string who, bool player, string weapon, string quality, long amount, bool miss)
    {
        if (player)
        {
            NotePlayerFire(who, weapon, amount, miss);
            return null;
        }
        _fire.Add((time, who, weapon));
        if (miss || amount <= 0 || _shieldPinned || quality.Equals("Wrecks", StringComparison.OrdinalIgnoreCase)) return null;
        if (Ship is not { Resonance: { Length: 3 } reso } ship || ship.Shield <= 0 || Npcs?.Invoke(who) is not { } npc) return null;
        var mix = npc.StreamDamage(npc.IsMissile(weapon));
        if (mix.Sum() <= 0) mix = npc.Damage;
        if (mix.Sum() <= 0) return null;

        var key = $"{who}|{weapon}";
        var est = Estimate(time);
        var reference = _shieldHits.TryGetValue(key, out var l) ? l : _shieldHits[key] = [];
        if (reference.Count < ReferenceHits && est.ShieldLow > 0)
        {
            // The first hits of this weapon while the estimate has the shield surely up (no repairs at all): the reference
            reference.Add(amount);
            return null;
        }
        // The estimate already has the shield gone even at its optimistic edge: nothing to learn
        if (est.ShieldHigh <= 0) return null;
        var later = _laterHits.TryGetValue(key, out var lh) ? lh : _laterHits[key] = [];
        later.Add((time, amount));
        if (later.Count > 5) later.RemoveAt(0);
        if (LayerFingerprint.ShieldGone(reference, later.Select(x => x.Amount).ToList(), mix, reso[0], reso[1]) is not { } result) return null;

        // Pin: shield 0, armor less what landed since the first armor-sized hit
        var baseline = LayerFingerprint.Median(reference);
        var mid = (1 + result.Expected) / 2;
        var since = later.FirstOrDefault(x => result.Expected < 1 ? x.Amount / baseline < mid : x.Amount / baseline > mid).Time;
        var onArmor = _in.Where(e => e.Time >= since).Sum(e => e.Amount);
        var armor = Math.Clamp(Math.Min(est.ArmorHigh, ship.Armor - onArmor), 0, ship.Armor);
        var why = $"Hits from {who} shrank to {result.Observed:P0} of their size while your shield was surely up; your armor resists against its damage predict {result.Expected:P0}. "
                  + $"So the shield is likely gone (an estimate from {result.Baseline} and {result.Recent} hits).";
        _anchorShield = 0;
        _anchorArmor = armor;
        _anchorHull = est.HullMid;
        _anchorTime = time;
        _anchorSource = "shield likely gone (hit sizes, estimate)";
        _damageSinceAnchor = _remoteRepsSinceAnchor = 0;
        if (_repRunning == true) _repOnSince = time;
        _shieldPinned = true;
        ShieldGoneAt = time;
        return new Call(0, $"Shield likely gone: armor about {armor / ship.Armor:P0}. {why}", "Shield down.", why) { Rule = "fight.shield_gone" };
    }

    /// <summary>One of your shots (quality null = a miss), for the range estimate.</summary>
    private void RecordShot(DateTime time, string target, string weapon, string? quality)
        => _shotLog.Add((time, target, weapon, quality));

    /// <summary>How many of each NPC name are shooting you now, from their fire cadence (estimates with confidence).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<EnemyCounter.EnemyCount> EnemyCounts(DateTime now)
    {
        var list = new List<EnemyCounter.EnemyCount>();
        foreach (var name in _fire.Select(f => f.Who).Distinct())
            if (EnemyCountOf(name, now) is { } c) list.Add(c);
        return list.OrderByDescending(c => c.Count).ThenBy(c => c.Name).ToList();
    }

    /// <summary>One name's count (null: unknown cadence, or not shooting you now).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public EnemyCounter.EnemyCount? EnemyCountOf(string name, DateTime now)
    {
        if (Npcs?.Invoke(name) is not { } npc) return null;
        return EnemyCounter.Combine(_fire.Where(f => f.Who == name).GroupBy(f => f.Weapon)
            .Select(g => npc.CycleFor(g.Key) is { } cycle ? EnemyCounter.Count(name, g.Select(x => x.Time).ToList(), cycle, now) : null));
    }

    /// <summary>A confident count of this name (1 when unknown or unsure).</summary>
    private int CountOrOne(string name, DateTime now) => EnemyCountOf(name, now) is { Confident: true } c ? c.Count : 1;

    /// <summary>The distance to what you are shooting, from your hit quality (null: no turret data or too few shots).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public RangeInverter.RangeEstimate? RangeEstimate(DateTime now)
    {
        if (Ship?.Turret is not { } turret || CurrentTarget is not { } target) return null;
        var shots = _shotLog.Where(s => s.Target == target && (s.Weapon.Length == 0 || s.Weapon.Contains(turret.Weapon, StringComparison.OrdinalIgnoreCase)
                                                               || turret.Weapon.Contains(s.Weapon, StringComparison.OrdinalIgnoreCase)))
            .TakeLast(20).Select(s => s.Quality).ToList();
        return RangeInverter.Estimate(shots, turret, Npcs?.Invoke(target));
    }

    /// <summary>The crystal family for the NPCs on you (lasers only; null when the difference does not matter).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public CrystalAdvisor.Advice? CrystalChoice(DateTime now)
    {
        var targets = Attackers(now).Where(a => !a.Player).Select(a => (Info: Npcs?.Invoke(a.Name), Count: CountOrOne(a.Name, now)))
            .Where(x => x.Info is not null).Select(x => (x.Info!, x.Count)).ToList();
        return CrystalAdvisor.Advise(Ship?.DamageMix, targets);
    }

    /// <summary>
    /// The ammunition for the NPCs on you with projectiles, hybrids or missiles (from the loaded charge of your
    /// main weapon; null for lasers, an unknown charge, or when no other charge kills them clearly faster).
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public AmmoAdvisor.Advice? AmmoChoice(DateTime now)
    {
        if (Ship is not { Charge: { } charge } ship) return null;
        var targets = Attackers(now).Where(a => !a.Player).Select(a => (Info: Npcs?.Invoke(a.Name), Count: CountOrOne(a.Name, now)))
            .Where(x => x.Info is not null).Select(x => (x.Info!, x.Count)).ToList();
        return AmmoAdvisor.Advise(charge, ship.Weapon, targets);
    }

    /// <summary>The crystal or ammunition call, once per family per fight, after a few of your own shots.</summary>
    private Call? CrystalCall(DateTime now)
    {
        if (_shotLog.Count < 6) return null;
        if (CrystalChoice(now) is { } advice)
            return _crystalSaid.Add(advice.Family) ? new Call(1, advice.Text, advice.Speech, advice.Why) { Rule = "fight.crystal" } : null;
        if (AmmoChoice(now) is { } ammo && _crystalSaid.Add(ammo.Family))
            return new Call(1, ammo.Text, ammo.Speech, ammo.Why) { Rule = "fight.ammo" };
        return null;
    }

    /// <summary>The grazing call's range part: only a confident estimate is spoken.</summary>
    private (string Text, string Speech) RangeWords(DateTime now)
    {
        if (RangeEstimate(now) is not { Confident: true, Km: { } km } r) return ("", "");
        var where = r.Regime == "falloff" ? "in your falloff" : r.Regime == "tracking" ? "close, a tracking problem" : "inside optimal";
        return ($" Estimated range about {km:0} km{(r.LowKm is { } lo && r.HighKm is { } hi ? $" ({lo:0}–{hi:0})" : "")}, {where}.",
            $" About {km:0} kilometres, estimated.");
    }
}
