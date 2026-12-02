using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>
/// The live fight, rebuilt from the combat log (flight assistant phase A). The log says exactly
/// what hit you and what you hit, already after resists, but not how much tank you have left:
/// local repairer cycles are not written to it. So your HP is a band: the low edge assumes no
/// repairs since the last known value, the high edge assumes the repairer ran the whole time.
/// The pilot can pin it ("armor sixty"), and an optional measured reading replaces it.
/// Decisions use the pessimistic edge. Pure: fed lines and times, no I/O.
/// </summary>
public sealed partial class FightState
{
    /// <summary>The ship as the fitting engine sees it (raw HP per layer, repair rates, align).</summary>
    public sealed record ShipProfile(string Ship, double Shield, double Armor, double Hull,
        double ArmorRepPerSecond, double ShieldRepPerSecond, double AlignSeconds,
        TurretGeometry? Turret = null, double[][]? Resonance = null)
    {
        internal FightCapacitorFit? Capacitor { get; init; }
        internal long? ItemId { get; init; }
        internal long? TypeId { get; init; }
    }

    /// <summary>The mission being flown (from the planner): waves in order, each with its trigger.</summary>
    public sealed record MissionWave(string Title, string? TriggerName, string Summary)
    {
        public string? Pocket { get; init; }
        public string? TriggerEffect { get; init; }
    }

    private List<MissionWave>? _mission;
    private int _missionWave;
    private long _missionRevision;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetMission(string title, List<MissionWave>? waves)
    {
        _mission = waves;
        _missionWave = 0;
        _missionRevision++;
        MissionTitle = waves is null ? null : title;
    }

    public string? MissionTitle { get; private set; }

    /// <summary>NPC stats by name (static data); null when unknown or not loaded.</summary>
    public Func<string, NpcInfo?>? Npcs { get; set; }

    public sealed record Attacker(string Name, string? Ship, bool Player, long Damage, DateTime LastHit, int Hits, int Misses);
    public sealed record Tackle(string Kind, string Source, DateTime LastSeen);
    internal sealed record MissionTrigger(string Trigger, string? Effect, string? Pocket, string Wave);
    internal sealed record MissionProgress(string Title, long Revision, MissionTrigger? Next);

    internal static MissionTrigger? NextTrigger(IReadOnlyList<MissionWave> waves, int start = 0)
        => waves.Skip(start).FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.TriggerName)) is { } wave
            ? new(wave.TriggerName!.Replace("|", " / "), wave.TriggerEffect, wave.Pocket, wave.Title) : null;

    [MethodImpl(MethodImplOptions.Synchronized)]
    internal MissionProgress? TrackedMission() => MissionTitle is { } title && _mission is { } waves
        ? new(title, _missionRevision, NextTrigger(waves, _missionWave)) : null;

    [MethodImpl(MethodImplOptions.Synchronized)]
    internal bool AdvanceMission(long revision)
    {
        if (_mission is null || _missionRevision != revision) return false;
        var index = _mission.FindIndex(_missionWave, wave => !string.IsNullOrWhiteSpace(wave.TriggerName));
        if (index < 0) return false;
        _missionWave = index + 1;
        _missionRevision++;
        return true;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    internal bool StopMission(long revision)
    {
        if (_mission is null || _missionRevision != revision) return false;
        SetMission("", null);
        return true;
    }

    public sealed record Call(int Priority, string Text, string Speech, string Why)
    {
        /// <summary>Which rule made the call ("fight.tackle", "fight.hull_soon", "fight.capacitor"…), for the event journal.</summary>
        public required string Rule { get; init; }
        internal CombatCue? Cue { get; init; }
    }

    public enum Verdict { Idle, Holding, Thinning, Leave, Tackled, Unknown }

    /// <summary>A player appeared in the fight (name, ship): the board computer looks up a duel verdict.</summary>
    public event Action<string, string?>? PlayerSeen;

    internal const int DamageWindowSeconds = 10;
    private static readonly TimeSpan FightGap = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TackleHold = TimeSpan.FromSeconds(20);
    private static readonly HashSet<string> WeakHits = new(StringComparer.OrdinalIgnoreCase) { "Glances Off", "Grazes", "Barely Scratches", "Lightly Hits" };

    private readonly List<(DateTime Time, long Amount, string Who)> _in = [];
    private readonly List<(DateTime Time, long Amount, string Who)> _out = [];
    private readonly List<(DateTime Time, bool Weak, bool Miss)> _shots = [];
    private readonly Dictionary<string, Attacker> _attackers = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Kind, string Source), DateTime> _tackle = [];
    private readonly List<double> _lagSeconds = [];
    // HP bookkeeping since the last anchor (fight start = full, or a pilot/measured value)
    private DateTime? _anchorTime;
    private double _anchorShield, _anchorArmor, _anchorHull;
    private string _anchorSource = "Assumed full at start";
    private long _fightDamage, _anchorDamage;
    private int _anchorRepair;
    private enum HpLayer { Shield, Armor, Hull }
    // Cumulative damage at each repair preserves event order even when the fit arrives late.
    private readonly List<(long Damage, HpLayer Layer, long Amount)> _remoteRepairs = [];

    private Verdict _verdict = Verdict.Idle;
    private bool _hullCalled, _capCalled;
    private CombatCue? _announcedPressure;

    private ShipProfile? _ship;

    public ShipProfile? Ship
    {
        get => _ship;
        [MethodImpl(MethodImplOptions.Synchronized)]
        set
        {
            var previous = _ship;
            _ship = value is { } profile && HasTankCapacity(profile) ? profile : null;
            var changed = previous?.ItemId != _ship?.ItemId || previous?.TypeId != _ship?.TypeId
                || previous?.Shield != _ship?.Shield || previous?.Armor != _ship?.Armor || previous?.Hull != _ship?.Hull;
            if (_ship is null || changed)
            {
                _anchorTime = null;
                _anchorDamage = 0;
                _anchorRepair = 0;
                _shieldHits.Clear();
                ShieldBack();
            }
            if (_anchorTime is null && Started is { } start && _ship is { } loaded)
            {
                AssumeFullAtStart(loaded, start);
                Recording.Ship = loaded.Ship;
            }
        }
    }
    public DateTime? Started { get; private set; }
    public DateTime LastEvent { get; private set; }
    public string? LastWhy { get; private set; }
    internal FightRecording Recording { get; private set; } = new();

    [MethodImpl(MethodImplOptions.Synchronized)]
    internal void ObserveLogCoverage(DateTime at, bool gap)
    {
        if (Active(at) || Recording.AbyssEntry is not null || Recording.LogGaps.Open is not null)
            Recording.LogGaps.Observe(at, gap);
    }

    /// <summary>Pilot's reaction time before they actually warp (learned later; default 3 s).</summary>
    public double ReactionSeconds { get; set; } = 3;

    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public bool Active(DateTime now) => Started is not null && now - LastEvent < FightGap;

    // ---- input ----

    /// <summary>One stripped game-log line ("[ 2026.11.29 10:00:00 ] (combat) …"). Returns calls to speak.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public List<Call> Feed(string line, DateTime now) => Feed(line, now, null);

    internal List<Call> Feed(string line, DateTime now, PilotFix? site)
        => EveLogService.ParseGameLine(line) is { } parsed ? Feed(parsed, now, site) : [];

    internal List<Call> Feed(LogLine line, DateTime now, PilotFix? site = null, string? listener = null,
        DateTime? abyssEntry = null)
    {
        var failure = line.Category == "notify" ? CapFailure().Match(line.Text) : null;
        if (line.Category != "combat" && failure?.Success != true) return [];
        return FeedCombat(line.Time, line.Text, now, site, listener, failure, abyssEntry);
    }

    internal List<Call> FeedCombat(DateTime time, string text, DateTime now, PilotFix? site = null, string? listener = null,
        Match? capFailure = null, DateTime? abyssEntry = null)
    {
        var effect = CombatLogEffect.Parse(text);
        // The client also logs effects between other ships in view.
        if (effect is not null && !effect.IsIncoming(listener ?? site?.Who?.Name)) return [];

        var lag = (now - time).TotalSeconds;
        if (lag is > -5 and < 120) { _lagSeconds.Add(lag); if (_lagSeconds.Count > 60) _lagSeconds.RemoveAt(0); }
        if (Started is null || Recording.AbyssEntry != abyssEntry || abyssEntry is null && time - LastEvent >= FightGap ||
            site is not null && (Recording.Site?.SystemId != site.SystemId || Recording.Site?.Who?.CharacterId != site.Who?.CharacterId))
            StartFight(time, site, abyssEntry);
        Recording.ObserveCombat(time);
        LastEvent = Recording.LastCombat;

        if (capFailure is { Success: true })
        {
            if (_capFailureAt is null || time > _capFailureAt) _capFailureAt = time;
            var available = capFailure.Groups["available"].Value;
            RecordCapEvent(new(time, Available: available.Length == 0 ? 0 : double.Parse(available, CultureInfo.InvariantCulture)));
        }
        else if (Hit().Match(text) is { Success: true } h)
        {
            var amount = long.Parse(h.Groups[1].Value, CultureInfo.InvariantCulture);
            var (who, ship, player) = Who(h.Groups[3].Value);
            var parts = h.Groups[4].Success ? h.Groups[4].Value.Split(" - ") : [];
            var quality = parts.Length > 0 ? parts[^1].Trim() : "";
            var weapon = parts.Length > 1 ? string.Join(" - ", parts[..^1]).Trim() : "";
            Recording.Hit(time, amount, incoming: h.Groups[2].Value == "from");
            if (h.Groups[2].Value == "from")
            {
                RecordIncoming(time, who, player, weapon, quality, amount, miss: false);
                _in.Add((time, amount, who));
                if (amount > 0) RecordCapEvent(new(time, Hit: true));
                _fightDamage += amount;
                Saw(who, ship, player, amount, time, miss: false);
            }
            else
            {
                _out.Add((time, amount, who));
                _shots.Add((time, WeakHits.Contains(quality), false));
                RecordShot(time, who, weapon, quality);
                RecordWeaponCycle(time, weapon);
            }
        }
        else if (MissesYou().Match(text) is { Success: true } mi)
        {
            var (who, ship, player) = Who(mi.Groups[1].Value);
            RecordIncoming(time, who, player, mi.Groups[2].Success ? mi.Groups[2].Value.Trim() : "", "", 0, miss: true);
            Saw(who, ship, player, 0, time, miss: true);
        }
        else if (YouMiss().Match(text) is { Success: true } ym)
        {
            _shots.Add((time, false, true));
            var weapon = ym.Groups[1].Value.Trim();
            RecordShot(time, Who(ym.Groups[2].Value).Name, weapon, null);
            RecordWeaponCycle(time, weapon);
        }
        else if (effect is not null)
        {
            var kind = effect.Kind;
            var (who, ship, player) = Who(effect.Source);
            _tackle[(kind, who)] = time;
            if (kind is "scram" or "point") Recording.Mark(time, FightMarker.Tackle);
            Saw(who, ship, player, 0, time, miss: false, counts: false);
        }
        else if (!RecordCapTransfer(time, text) && RemoteRep().Match(text) is { Success: true } rr)
        {
            var amount = long.Parse(rr.Groups[1].Value, CultureInfo.InvariantCulture);
            var layer = rr.Groups[2].Value.ToLowerInvariant() switch
            {
                "shield" => HpLayer.Shield,
                "armor" => HpLayer.Armor,
                _ => HpLayer.Hull
            };
            _remoteRepairs.Add((_fightDamage, layer, amount));
        }

        Trim(time);
        return EvaluateCalls(now > time ? now : time, onLogLine: true);
    }

    /// <summary>Recheck the estimates between log lines.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Call> Tick(DateTime now) => EvaluateCalls(now);

    /// <summary>The pilot (or a measured reading) says what a layer is at, as a fraction.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public void Anchor(DateTime time, double? shield, double? armor, double? hull, string source)
    {
        if (Ship is not { } s) return;
        if (_anchorTime is null) AssumeFullAtStart(s, time);
        var now = Estimate(time);
        _anchorShield = shield is { } sh ? sh * s.Shield : armor is < 0.99 ? 0 : now.ShieldLow;
        _anchorArmor = armor is { } a ? a * s.Armor : hull is < 0.99 ? 0 : now.ArmorLow;
        _anchorHull = hull is { } hu ? hu * s.Hull : now.HullLow;
        ResetHpAnchor(time, source);
        if (_anchorShield > 0) ShieldBack();
    }

    private void ResetHpAnchor(DateTime time, string source)
    {
        _anchorTime = time;
        _anchorSource = source;
        _anchorDamage = _fightDamage;
        _anchorRepair = _remoteRepairs.Count;
    }

    private void StartFight(DateTime time, PilotFix? site = null, DateTime? abyssEntry = null)
    {
        Recording = new() { Site = site, Start = time, Ship = Ship?.Ship, AbyssEntry = abyssEntry };
        _in.Clear(); _out.Clear(); _shots.Clear(); _attackers.Clear(); _tackle.Clear();
        Started = time;
        _verdict = Verdict.Idle;
        _hullCalled = _capCalled = false;
        _announcedPressure = null;
        ResetCapacitor();
        ResetEstimators();
        _anchorTime = null;
        if (Ship is { } s) AssumeFullAtStart(s, time);
        _fightDamage = _anchorDamage = 0;
        _anchorRepair = 0;
        _remoteRepairs.Clear();
    }

    internal void ResetCombat()
    {
        StartFight(default);
        Started = null;
        LastEvent = default;
    }

    private static bool HasTankCapacity(ShipProfile profile)
        => double.IsFinite(profile.Shield) && profile.Shield >= 0
            && double.IsFinite(profile.Armor) && profile.Armor >= 0
            && double.IsFinite(profile.Hull) && profile.Hull > 0;

    private void AssumeFullAtStart(ShipProfile profile, DateTime time)
    {
        (_anchorShield, _anchorArmor, _anchorHull) = (profile.Shield, profile.Armor, profile.Hull);
        _anchorTime = time;
        _anchorSource = "Assumed full at start";
    }

    private void Saw(string who, string? ship, bool player, long amount, DateTime time, bool miss, bool counts = true)
    {
        var isNew = !_attackers.TryGetValue(who, out var a);
        a ??= new Attacker(who, ship, player, 0, time, 0, 0);
        _attackers[who] = a with
        {
            Damage = a.Damage + amount, LastHit = time, Ship = a.Ship ?? ship,
            Hits = a.Hits + (counts && !miss ? 1 : 0), Misses = a.Misses + (miss ? 1 : 0)
        };
        if (isNew && player)
        {
            Recording.Mark(time, FightMarker.Contact);
            PlayerSeen?.Invoke(who, ship);
        }

    }

    private void Trim(DateTime time)
    {
        var cut = time.AddSeconds(-60);
        _in.RemoveAll(x => x.Time < cut);
        _out.RemoveAll(x => x.Time < cut);
        _shots.RemoveAll(x => x.Time < cut);
        TrimEstimators(time);
    }

    /// <summary>Who you are shooting: the target of your latest shot.</summary>
    public string? CurrentTarget
    {
        [MethodImpl(MethodImplOptions.Synchronized)] // read by the web page while the log loop adds shots
        get => _shotLog.Count == 0 ? null : _shotLog[^1].Target;
    }

    // ---- estimates ----

    public sealed record HpEstimate(double ShieldLow, double ArmorLow, double HullLow, double ShieldMid, double ArmorMid, double HullMid,
        double ShieldHigh, double ArmorHigh, double HullHigh, string Source)
    {
        public double TankLow => ShieldLow + ArmorLow;
    }

    /// <summary>The HP band now: damage since the anchor drains shield, then armor, then hull.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public HpEstimate Estimate(DateTime now)
    {
        if (Ship is not { } s)
            return new HpEstimate(0, 0, 0, 0, 0, 0, 0, 0, 0, "unknown");
        if (_anchorTime is not { } anchor)
            return new HpEstimate(s.Shield, s.Armor, s.Hull, s.Shield, s.Armor, s.Hull, s.Shield, s.Armor, s.Hull, "no fight yet");
        var elapsed = Math.Max(0, (now - anchor).TotalSeconds);
        var armorRep = elapsed * s.ArmorRepPerSecond;
        var shieldRep = elapsed * s.ShieldRepPerSecond;

        (double, double, double) Drain(double armorRep, double shieldBoost)
        {
            double sh = _anchorShield, ar = _anchorArmor, hu = _anchorHull;
            var damage = _anchorDamage;
            for (var i = _anchorRepair; i < _remoteRepairs.Count; i++)
            {
                var repair = _remoteRepairs[i];
                ApplyDamage(repair.Damage - damage);
                damage = repair.Damage;
                switch (repair.Layer)
                {
                    case HpLayer.Shield: sh = Math.Min(s.Shield, sh + repair.Amount); break;
                    case HpLayer.Armor: ar = Math.Min(s.Armor, ar + repair.Amount); break;
                    case HpLayer.Hull: hu = Math.Min(s.Hull, hu + repair.Amount); break;
                }
            }
            ApplyDamage(_fightDamage - damage);
            return (Math.Clamp(sh + shieldBoost, 0, s.Shield),
                Math.Clamp(ar + armorRep, 0, s.Armor), Math.Clamp(hu, 0, s.Hull));

            void ApplyDamage(double amount)
            {
                amount = DrainLayer(amount, ref sh, ref shieldBoost);
                amount = DrainLayer(amount, ref ar, ref armorRep);
                hu = Math.Max(0, hu - amount);
            }
        }
        var low = Drain(0, 0);
        var mid = Drain(armorRep / 2, shieldRep / 2);
        var high = Drain(armorRep, shieldRep);
        return new HpEstimate(low.Item1, low.Item2, low.Item3, mid.Item1, mid.Item2, mid.Item3, high.Item1, high.Item2, high.Item3, _anchorSource);
    }

    // The local repair allowance can absorb damage to its own layer and restore remaining HP.
    private static double DrainLayer(double damage, ref double hp, ref double repair)
    {
        var fromHp = Math.Min(hp, damage);
        hp -= fromHp;
        var fromRepair = Math.Min(repair, damage - fromHp);
        repair -= fromRepair;
        return damage - fromHp - fromRepair;
    }

    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public double IncomingDps(DateTime now) => Rate(_in, now);
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public double OutgoingDps(DateTime now) => Rate(_out, now);

    private double Rate(List<(DateTime Time, long Amount, string Who)> events, DateTime now)
    {
        var from = now.AddSeconds(-DamageWindowSeconds);
        var span = Math.Max(3, Math.Min(DamageWindowSeconds, (now - (Started ?? now)).TotalSeconds));
        return events.Where(e => e.Time > from && e.Time <= now).Sum(e => e.Amount) / span;
    }

    /// <summary>Share of your last shots that grazed/glanced or missed (null under 8 shots).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public (double Weak, double Miss)? HitQuality()
    {
        var last = _shots.TakeLast(20).ToList();
        if (last.Count < 8) return null;
        return (last.Count(s => s.Weak) / (double)last.Count, last.Count(s => s.Miss) / (double)last.Count);
    }

    /// <summary>Your last shots: how many hit, how many of those hits were weak, how many missed.</summary>
    public sealed record HitMix(int Shots, int Hits, int Weak, int Misses)
    {
        /// <summary>Weak hits (grazes, glances) as a share of the hits.</summary>
        public double WeakOfHits => Hits == 0 ? 0 : Weak / (double)Hits;
    }

    /// <summary>Counts from your last thirty shots.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public HitMix? ShotMix()
    {
        if (_shots.Count == 0) return null;
        var last = _shots.TakeLast(30).ToList();
        var misses = last.Count(s => s.Miss);
        return new HitMix(last.Count, last.Count - misses, last.Count(s => s.Weak), misses);
    }

    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public List<Tackle> TacklesOn(DateTime now)
        => _tackle.Where(t => t.Value <= now && now - t.Value < TackleHold).Select(t => new Tackle(t.Key.Kind, t.Key.Source, t.Value)).ToList();

    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public List<Attacker> Attackers(DateTime now)
        => _attackers.Values.Where(a => now - a.LastHit < TimeSpan.FromSeconds(30)).OrderByDescending(a => a.Damage).ToList();

    public double? LogDelaySeconds
    {
        [MethodImpl(MethodImplOptions.Synchronized)] // sorted while Feed may add a sample
        get => _lagSeconds.Count < 5 ? null : _lagSeconds.Order().ElementAt(_lagSeconds.Count / 2);
    }

    /// <summary>Seconds until shield and armor are gone at the current rate, pessimistic (null: holding).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public double? TimeToHull(DateTime now)
    {
        if (Ship is not { } s || _anchorTime is null) return null;
        var reps = s.ArmorRepPerSecond + s.ShieldRepPerSecond;
        var net = IncomingDps(now) - reps;
        if (net <= 1) return null;
        return Estimate(now).TankLow / net;
    }

    /// <summary>Align + reaction + a margin: how long getting out actually takes.</summary>
    public double ExitSeconds => (Ship?.AlignSeconds ?? 10) + ReactionSeconds + 2;

    // ---- decisions ----

    private Verdict Classify(DateTime now, double? ttl, out string why)
    {
        var tackled = TacklesOn(now).Any(t => t.Kind == "scram" || t.Kind == "point");
        var exit = ExitSeconds;
        var dps = IncomingDps(now);
        var tankKnown = Ship is not null && _anchorTime is not null;
        why = !tankKnown ? "Tank unknown." : ttl is not null ? "Tank thinning." : "Tank holding.";
        if (tackled)
        {
            why = "Tackle attempt logged. " + why;
            return Verdict.Tackled;
        }
        if (!tankKnown) return Verdict.Unknown;
        if (dps < 1) return Verdict.Idle;
        if (ttl is null) return Verdict.Holding;
        if (ttl < 1.5 * exit) return Verdict.Leave;
        if (ttl < 3 * exit) return Verdict.Thinning;
        return Verdict.Holding;
    }

    public Verdict Current => _verdict;

    /// <summary>Fight evidence and model estimates for tools and review.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public object Snapshot(DateTime now)
    {
        var e = Estimate(now);
        var s = Ship;
        double? Pct(double v, double max) => max > 0 ? Math.Round(v / max * 100) : null;
        return new
        {
            active = Active(now),
            started = Started,
            verdict = _verdict.ToString().ToLowerInvariant(),
            why = LastWhy,
            ship = s?.Ship,
            incoming_dps = Math.Round(IncomingDps(now)),
            outgoing_dps = Math.Round(OutgoingDps(now)),
            repairs_per_s = s is null ? (double?)null : Math.Round(s.ArmorRepPerSecond + s.ShieldRepPerSecond),
            exit_s = Math.Round(ExitSeconds),
            hp = s is null ? null : new
            {
                shield = new { low = Pct(e.ShieldLow, s.Shield), mid = Pct(e.ShieldMid, s.Shield), high = Pct(e.ShieldHigh, s.Shield) },
                armor = new { low = Pct(e.ArmorLow, s.Armor), mid = Pct(e.ArmorMid, s.Armor), high = Pct(e.ArmorHigh, s.Armor) },
                hull = new { low = Pct(e.HullLow, s.Hull), mid = Pct(e.HullMid, s.Hull), high = Pct(e.HullHigh, s.Hull) },
                source = e.Source,
                since_s = Started is not null && _anchorTime is { } anchor ? Math.Round((now - anchor).TotalSeconds) : (double?)null
            },
            tackle = TacklesOn(now).Select(t => new { t.Kind, t.Source }).ToList(),
            attackers = Attackers(now).Take(8).Select(a => (a, Count: a.Player ? null : EnemyCountOf(a.Name, now)))
                .Select(x => new
                {
                    x.a.Name, x.a.Ship, x.a.Player, x.a.Damage, x.a.Hits, x.a.Misses, Ewar = x.a.Player ? null : Npcs?.Invoke(x.a.Name)?.Ewar,
                    // "~3 Corpii Herald": a count from the fire cadence, shown only when confident
                    Count = x.Count is { Confident: true } c ? c.Count : (int?)null,
                    Label = x.Count?.Label ?? x.a.Name
                }).ToList(),
            enemy_counts = EnemyCounts(now).Select(c => new { name = c.Name, count = c.Count, confidence = c.Confidence, confident = c.Confident, label = c.Label }).ToList(),
            range_estimate = RangeEstimate(now) is { } re
                ? new { km = re.Km, low_km = re.LowKm, high_km = re.HighKm, regime = re.Regime, hit_chance = Math.Round(re.HitChance, 2), shots = re.Shots, confident = re.Confident, why = re.Why }
                : null,
            shield_gone_at = ShieldGoneAt,
            hit_quality = HitQuality() is { } q
                ? new { weak_pct = Math.Round(q.Weak * 100), miss_pct = Math.Round(q.Miss * 100), weak_of_hits_pct = ShotMix() is { Hits: > 0 } hm ? Math.Round(hm.WeakOfHits * 100) : (double?)null }
                : null,
            target = CurrentTarget,
            mission = MissionTitle is null ? null : new { title = MissionTitle, next_wave = _mission is { } m && _missionWave < m.Count ? m[_missionWave].Title : null },
            capacitor = Cap(now) is { } c ? new { pct = c.Pct, empty_in_s = c.SecondsLeft, neutralized_gj = Math.Round(c.Neutralized) } : null,
            log_delay_s = LogDelaySeconds
        };
    }

    // ---- parsing ----

    /// <summary>"Pilot Name[TICK](Comet)" → player; "Pithum Nullifier" → NPC.</summary>
    internal static (string Name, string? Ship, bool Player) Who(string raw)
    {
        var text = raw.Trim();
        var p = PlayerName().Match(text);
        if (p.Success) return (p.Groups[1].Value.Trim(), p.Groups[3].Value.Trim(), true);
        return CombatLogEffect.Player(text) is { } player ? (player.Name, player.Ship, true) : (text, null, false);
    }

    // "52 to Guristas Despoiler - Light Missile - Hits" / "34 from Pilot[TICK](Comet) - Light Ion Blaster II - Smashes"
    [GeneratedRegex(@"^(\d+)\s+(to|from)\s+(.+?)(?:\s+-\s+(.*))?$")]
    private static partial Regex Hit();

    // "Pithum Nullifier misses you completely - Scourge Heavy Missile"
    [GeneratedRegex(@"^(.+?)\s+misses you completely(?:\s+-\s+(.+))?", RegexOptions.IgnoreCase)]
    private static partial Regex MissesYou();

    // "Your Small Focused Pulse Laser II misses Pithum Nullifier completely"
    [GeneratedRegex(@"^Your (.+?) misses (.+?) completely", RegexOptions.IgnoreCase)]
    private static partial Regex YouMiss();

    // "120 remote armor repaired by Pilot[TICK](Guardian) - Large Remote Armor Repairer II"
    [GeneratedRegex(@"^(\d+)\s+remote (armor|shield|hull|structure) (?:repaired|boosted) by\s+", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteRep();

    // "Name[TICK](Ship)" or "Name [TICK] (Ship)"
    [GeneratedRegex(@"^(.+?)\s*\[([^\]]+)\]\s*\(([^)]+)\)")]
    private static partial Regex PlayerName();
}
