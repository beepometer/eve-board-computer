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
        double CapCapacity = 0, double CapRechargeSeconds = 0, double CapUsagePerSecond = 0, double[]? DamageMix = null,
        TurretGeometry? Turret = null, double[][]? Resonance = null, string? Weapon = null, string? Charge = null)
    {
        internal long? ItemId { get; init; }
        internal long? TypeId { get; init; }
    }

    /// <summary>The mission being flown (from the planner): waves in order, each with its trigger.</summary>
    public sealed record MissionWave(string Title, string? TriggerName, string Summary)
    {
        public string? Pocket { get; init; }
        public string? TriggerEffect { get; init; }

        /// <summary>Expected count per NPC name in this wave (the wiki's counts, a range as its middle); null when the plan has none.</summary>
        public Dictionary<string, double>? Counts { get; init; }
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
    internal sealed record CombatCue(string Kind, string Source, string? Ship, DateTime At, DateTime Expires, bool Player);
    internal static string CueTitle(string kind) => kind switch { "scram" => "Scrambled", "point" => "Pointed", _ => "Under fire" };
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
        /// <summary>Which rule made the call ("fight.tackle", "fight.kill_order", "fight.range"…), for the event journal.</summary>
        public string Rule { get; init; } = "fight.call";
        internal CombatCue? Cue { get; init; }
    }

    public enum Verdict { Idle, Holding, Thinning, Leave, Tackled, Unknown }

    /// <summary>A player appeared in the fight (name, ship): the board computer looks up a duel verdict.</summary>
    public event Action<string, string?>? PlayerSeen;

    internal const int DamageWindowSeconds = 10;
    private static readonly TimeSpan FightGap = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TackleHold = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ContactHold = TimeSpan.FromSeconds(30);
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
    private long _damageSinceAnchor, _remoteRepsSinceAnchor;
    private long _fightDamage, _fightRemoteReps;
    private DateTime? _repStateSince;
    private bool? _repRunning;
    private (double On, double Unknown) _repairHistory;

    private Verdict _verdict = Verdict.Idle, _pending = Verdict.Idle;
    private bool _tackledLosingSaid;

    // Phase C: kills, waves, kill order, hit quality, capacitor
    private readonly Dictionary<string, long> _streak = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _kills = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenNames = new(StringComparer.Ordinal);
    private readonly List<string> _waveNames = [];
    private DateTime? _waveSince;
    private DateTime _lastNewName;
    private int _waves;
    private double _neutedGj;
    private bool _saidGrazing, _saidMissing;
    private string? _lastPrimary;
    private DateTime _lastPrimaryAt;
    private readonly HashSet<int> _capSaid = [];
    private DateTime _pendingSince;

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
                _damageSinceAnchor = _fightDamage;
                _remoteRepsSinceAnchor = _fightRemoteReps;
                if (previous is not null || _ship is null)
                {
                    _repRunning = null;
                    _repStateSince = null;
                    _repairHistory = default;
                }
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
        if (Active(at) || Recording.LogGaps.Open is not null) Recording.LogGaps.Observe(at, gap);
    }

    /// <summary>Pilot's reaction time before they actually warp (learned later; default 3 s).</summary>
    public double ReactionSeconds { get; set; } = 3;

    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public bool Active(DateTime now) => Started is not null && now - LastEvent < FightGap;

    // ---- input ----

    /// <summary>One stripped game-log line ("[ 2026.11.29 10:00:00 ] (combat) …"). Returns calls to speak.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public List<Call> Feed(string line, DateTime now) => Feed(line, now, null);

    internal List<Call> Feed(string line, DateTime now, PilotFix? site, string? listener = null)
    {
        var m = Stamp().Match(line);
        if (!m.Success || !m.Groups[2].Value.Equals("combat", StringComparison.OrdinalIgnoreCase)) return [];
        var time = DateTime.SpecifyKind(DateTime.ParseExact(m.Groups[1].Value, "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture), DateTimeKind.Utc);
        return FeedCombat(time, m.Groups[3].Value.Trim(), now, site, listener);
    }

    internal List<Call> FeedCombat(DateTime time, string text, DateTime now, PilotFix? site = null, string? listener = null)
    {
        var effect = CombatLogEffect.Parse(text);
        // The client also logs effects between other ships in view.
        if (effect is not null && !effect.IsIncoming(listener ?? site?.Who?.Name)) return [];

        var lag = (now - time).TotalSeconds;
        if (lag is > -5 and < 120) { _lagSeconds.Add(lag); if (_lagSeconds.Count > 60) _lagSeconds.RemoveAt(0); }
        var calls = new List<Call>();
        if (Started is null || time - LastEvent >= FightGap || site is not null &&
            (Recording.Site?.SystemId != site.SystemId || Recording.Site?.Who?.CharacterId != site.Who?.CharacterId))
            StartFight(time, site);
        Recording.ObserveCombat(time);
        LastEvent = Recording.LastCombat;

        if (Hit().Match(text) is { Success: true } h)
        {
            var amount = long.Parse(h.Groups[1].Value, CultureInfo.InvariantCulture);
            var (who, ship, player) = Who(h.Groups[3].Value);
            var parts = h.Groups[4].Success ? h.Groups[4].Value.Split(" - ") : [];
            var quality = parts.Length > 0 ? parts[^1].Trim() : "";
            var weapon = parts.Length > 1 ? string.Join(" - ", parts[..^1]).Trim() : "";
            Recording.Hit(time, amount, incoming: h.Groups[2].Value == "from");
            if (h.Groups[2].Value == "from")
            {
                if (RecordIncoming(time, who, player, weapon, quality, amount, miss: false) is { } shieldGone) calls.Add(shieldGone);
                _in.Add((time, amount, who));
                _damageSinceAnchor += amount;
                _fightDamage += amount;
                calls.AddRange(Saw(who, ship, player, amount, time, miss: false));
            }
            else
            {
                _out.Add((time, amount, who));
                _shots.Add((time, WeakHits.Contains(quality), false));
                RecordShot(time, who, weapon, quality);
                // A kill: your damage on that name reached its hit points (log damage is after resists, like the HP)
                _streak[who] = _streak.GetValueOrDefault(who) + amount;
                if (!player && Npcs?.Invoke(who) is { } npc && npc.Hp.Sum() > 0 && _streak[who] >= 0.85 * npc.Hp.Sum())
                {
                    _kills[who] = _kills.GetValueOrDefault(who) + 1;
                    _streak[who] = 0;
                }
            }
        }
        else if (MissesYou().Match(text) is { Success: true } mi)
        {
            var (who, ship, player) = Who(mi.Groups[1].Value);
            RecordIncoming(time, who, player, mi.Groups[2].Success ? mi.Groups[2].Value.Trim() : "", "", 0, miss: true);
            calls.AddRange(Saw(who, ship, player, 0, time, miss: true));
        }
        else if (YouMiss().Match(text) is { Success: true } ym)
        {
            _shots.Add((time, false, true));
            RecordShot(time, Who(ym.Groups[2].Value).Name, ym.Groups[1].Value.Trim(), null);
        }
        else if (effect is not null)
        {
            var kind = effect.Kind;
            var (who, ship, player) = Who(effect.Source);
            var fresh = !_tackle.TryGetValue((kind, who), out var seen) || time - seen > TackleHold;
            _tackle[(kind, who)] = time;
            if (kind is "scram" or "point") Recording.Mark(time, FightMarker.Tackle);
            calls.AddRange(Saw(who, ship, player, 0, time, miss: false, counts: false));
            if (fresh && kind is "scram" or "point")
                calls.Add(new Call(2, $"{(kind == "scram" ? "Scram" : "Warp disruption")} attempt from {who}{(ship is null ? "" : $" ({ship})")}.",
                    $"{(kind == "scram" ? "Scram" : "Warp disruption")} attempt. {Short(who)}.",
                    "Warp tackle attempt recorded in the combat log.")
                {
                    Rule = "fight.tackle",
                    Cue = new(kind, who, ship, time, time + TackleHold, player)
                });
        }
        else if (Neut().Match(text) is { Success: true } n && _attackers.ContainsKey(Who(n.Groups[2].Value).Name))
        {
            // Energy neutralized by someone already shooting you (direction is not marked once tags are stripped)
            var (who, _, _) = Who(n.Groups[2].Value);
            _neutedGj += double.Parse(n.Groups[1].Value, CultureInfo.InvariantCulture);
            var fresh = !_tackle.TryGetValue(("neut", who), out var seen) || time - seen > TackleHold;
            _tackle[("neut", who)] = time;
            if (fresh) calls.Add(new Call(1, $"Neutralized by {who} ({n.Groups[1].Value} GJ).", $"Neut on you. {Short(who)}.", "The combat log shows energy neutralized by an attacker.") { Rule = "fight.neut" });
        }
        else if (RemoteRep().Match(text) is { Success: true } rr)
        {
            var amount = long.Parse(rr.Groups[1].Value, CultureInfo.InvariantCulture);
            _remoteRepsSinceAnchor += amount;
            _fightRemoteReps += amount;
        }

        Trim(time);
        var at = now > time ? now : time;
        if (Wave(at) is { } wave) calls.Add(wave);
        var decision = Decide(at);
        if (decision is not null) calls.Add(decision);
        // Kill order, hit quality and capacitor at most 4 times a second (a busy fight writes dozens of
        // lines in one read); what is held back runs on the next line or Tick, at most one interval later
        if (AdviceDue(_lastAdviceAt, at)) calls.AddRange(RunAdvice(at));
        else _adviceOwed = true;
        return calls;
    }

    /// <summary>Advice (kill order, hit quality, capacitor) runs at most once per this interval.</summary>
    public static readonly TimeSpan AdviceInterval = TimeSpan.FromMilliseconds(250);

    internal static bool AdviceDue(DateTime? last, DateTime now) => last is not { } l || now - l >= AdviceInterval || now < l;

    private DateTime? _lastAdviceAt;
    private bool _adviceOwed;

    /// <summary>How often the advice ran (tests: the throttle).</summary>
    internal int AdviceRuns { get; private set; }

    private List<Call> RunAdvice(DateTime now)
    {
        _lastAdviceAt = now;
        _adviceOwed = false;
        AdviceRuns++;
        return Advice(now);
    }

    /// <summary>
    /// Recheck tackle expiry and a newly available HP baseline on each log poll, and run throttled advice when due.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Call> Tick(DateTime now)
    {
        if (!Active(now)) return [];
        var decision = _verdict == Verdict.Tackled || (_verdict == Verdict.Unknown && _anchorTime is not null)
            ? Decide(now) : null;
        var calls = _adviceOwed && AdviceDue(_lastAdviceAt, now) ? RunAdvice(now) : [];
        if (decision is not null) calls.Insert(0, decision);
        if (Wave(now) is { } wave) calls.Insert(0, wave);
        return calls;
    }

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

    /// <summary>"rep on" / "rep off": narrows the band.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public void Repairer(DateTime time, bool running)
    {
        // Settle what ran so far into the anchor, then follow the new state
        if (Ship is not null && _anchorTime is not null)
        {
            var e = Estimate(time);
            _anchorShield = e.ShieldMid; _anchorArmor = e.ArmorMid; _anchorHull = e.HullMid;
            ResetHpAnchor(time, running ? "Repairer reported on" : "Repairer reported off");
        }
        else if (Started is { } start)
        {
            // The fit may arrive later. Keep the observed running time and the unresolved part.
            var elapsed = Math.Max(0, (time - (_repStateSince ?? start)).TotalSeconds);
            if (_repRunning == true) _repairHistory.On += elapsed;
            if (_repRunning is null) _repairHistory.Unknown += elapsed;
        }
        _repRunning = running;
        _repStateSince = time;
    }

    private void ResetHpAnchor(DateTime time, string source)
    {
        _anchorTime = time;
        _anchorSource = source;
        _damageSinceAnchor = _remoteRepsSinceAnchor = 0;
        _repairHistory = default;
        _repStateSince = time;
    }

    private void StartFight(DateTime time, PilotFix? site = null)
    {
        Recording = new() { Site = site, Start = time, Ship = Ship?.Ship };
        _in.Clear(); _out.Clear(); _shots.Clear(); _attackers.Clear(); _tackle.Clear();
        Started = time;
        _verdict = _pending = Verdict.Idle;
        _tackledLosingSaid = false;
        _streak.Clear(); _kills.Clear(); _seenNames.Clear(); _waveNames.Clear();
        _waveSince = null; _waves = 0; _neutedGj = 0; _saidGrazing = _saidMissing = false;
        _lastPrimary = null; _capSaid.Clear();
        _lastAdviceAt = null; _adviceOwed = false;
        ResetEstimators();
        _anchorTime = null;
        if (Ship is { } s) AssumeFullAtStart(s, time);
        _damageSinceAnchor = _remoteRepsSinceAnchor = 0;
        _repRunning = null;
        _fightDamage = _fightRemoteReps = 0;
        _repStateSince = null;
        _repairHistory = default;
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

    private IEnumerable<Call> Saw(string who, string? ship, bool player, long amount, DateTime time, bool miss, bool counts = true)
    {
        var isNew = !_attackers.TryGetValue(who, out var a);
        if (!player && _seenNames.Add(who))
        {
            // New NPC names arriving together (within a few seconds, after a quiet spell) are a wave
            if (_waveSince is null && (time - _lastNewName > TimeSpan.FromSeconds(8) || _waves == 0)) _waveSince = time;
            _waveNames.Add(who);
            _lastNewName = time;
        }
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
        if (isNew && player)
            yield return new Call(2, $"Player engaging: {who}{(ship is null ? "" : $" in a {ship}")}.",
                $"Player. {(ship ?? Short(who))}.", "The combat log identifies the pilot and ship.")
            {
                Rule = "fight.player",
                Cue = counts ? new("contact", who, ship, time, time + ContactHold, true) : null
            };
    }

    private void Trim(DateTime time)
    {
        var cut = time.AddSeconds(-60);
        _in.RemoveAll(x => x.Time < cut);
        _out.RemoveAll(x => x.Time < cut);
        _shots.RemoveAll(x => x.Time < cut);
        TrimEstimators(time);
    }

    // ---- phase C: what is on you, and what to do about it ----

    /// <summary>
    /// Whether a log name is the plan's trigger: the same name, or the wiki's faction-less short name of a
    /// structure ("Starbase Stasis Tower", "Stasis Tower") for the in-game "Sansha Stasis Tower".
    /// </summary>
    internal static bool TriggerIs(string trigger, string name)
    {
        if (string.Equals(trigger, name, StringComparison.OrdinalIgnoreCase)) return true;
        var bare = Regex.Replace(trigger.Trim(), @"^(Starbase|Mission|Deadspace)\s+", "", RegexOptions.IgnoreCase);
        bare = Regex.Replace(bare, @"\bLauncher\s+Battery$", "Battery", RegexOptions.IgnoreCase);
        // Only structures and sentries: "Corpii Herald" must not match "Elder Corpii Herald"
        return bare.Contains(' ') && Regex.IsMatch(bare, @"\b(Tower|Battery|Sentry|Sentry Gun|Bunker|Outpost)$", RegexOptions.IgnoreCase)
               && name.EndsWith(" " + bare, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A wave settles 3 seconds after its first new name: say what it is and what it does.</summary>
    private Call? Wave(DateTime now)
    {
        if (_waveSince is not { } since || now - since < TimeSpan.FromSeconds(3) || _waveNames.Count == 0) return null;
        var names = _waveNames.ToList();
        _waveNames.Clear();
        _waveSince = null;
        _waves++;
        var known = names.Select(n => (Name: n, Info: Npcs?.Invoke(n))).ToList();
        var ewar = known.Where(k => k.Info is { } i && i.Ewar.Length > 0).Select(k => $"{k.Name} {k.Info!.Ewar}").ToList();
        // How many of each: the mission plan's count, else a confident count from the fire cadence, else one
        var counted = known.Where(k => k.Info is not null).Select(k => (k.Name, Info: k.Info!, Count: WaveCount(k.Name, now))).ToList();
        var dps = NpcInfo.PaperDps(counted.Select(c => (c.Info, c.Count.N)));
        var label = _waves == 1 ? "Contact" : "New wave";
        var sources = counted.GroupBy(c => c.Count.Source).OrderBy(g => g.Key switch { "plan" => 0, "cadence" => 1, _ => 2 }).Select(g => g.Key switch
        {
            "plan" => "counts from the mission plan",
            "cadence" => "counts estimated from their fire",
            _ => $"{(counted.Count == g.Count() ? "each name" : "the rest")} counted once"
        }).ToList();
        var ships = counted.Sum(c => c.Count.N);
        var text = $"{label}: {string.Join(", ", names)}." + (ewar.Count > 0 ? $" {string.Join("; ", ewar)}." : "")
                   + (dps > 0 ? $" Paper damage about {dps:0} per second from about {ships:0.#} ships ({string.Join(", ", sources)}), if all are in range and hit fully." : "");
        var speech = $"{label}. {(names.Count == 1 ? names[0] : $"{names.Count} types")}." + (ewar.Count > 0 ? $" {ewar[0]}." : "");
        return new Call(1, text, speech, "New NPC names appeared in the combat log within a few seconds of each other; their stats come from CCP's static data.") { Rule = "fight.wave" };
    }

    /// <summary>
    /// How many NPCs of a name a wave brings: the mission plan's expected count (the current wave first,
    /// then the later ones, then the earlier ones), else a confident count from the fire cadence, else one.
    /// </summary>
    private (double N, string Source) WaveCount(string name, DateTime now)
    {
        if (_mission is { Count: > 0 } plan)
        {
            var order = Enumerable.Range(_missionWave, Math.Max(0, plan.Count - _missionWave)).Concat(Enumerable.Range(0, Math.Min(_missionWave, plan.Count)));
            foreach (var i in order)
                if (plan[i].Counts?.FirstOrDefault(kv => TriggerIs(kv.Key, name)) is { Key: not null, Value: > 0 } hit)
                    return (hit.Value, "plan");
        }
        if (EnemyCountOf(name, now) is { Confident: true } c) return (c.Count, "cadence");
        return (1, "one");
    }

    /// <summary>Kill order: the most damage to you per second of killing it, tackle and ewar first (Smith's rule).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(string Name, double Score, string Reason)> KillOrder(DateTime now)
    {
        var mix = Ship?.DamageMix ?? [0.25, 0.25, 0.25, 0.25];
        var tackling = TacklesOn(now).ToLookup(t => t.Source, t => t.Kind, StringComparer.Ordinal);
        var list = new List<(string, double, string)>();
        foreach (var a in Attackers(now).Where(a => !a.Player))
        {
            var info = Npcs?.Invoke(a.Name);
            // One name can be several NPCs: Smith's rule ranks each one (its share of the damage, its own HP)
            var count = CountOrOne(a.Name, now);
            var observed = _in.Where(e => e.Who == a.Name && now - e.Time < TimeSpan.FromSeconds(15)).Sum(e => e.Amount) / 15.0 / count;
            var dps = observed > 0 ? observed : (info?.Dps ?? 0) * 0.5;
            var ehp = info?.Ehp(mix) ?? 1000;
            var score = dps / Math.Max(1, ehp) * 1000;
            var reason = count > 1
                ? $"about {dps:0} damage per second on you from each of ~{count} (estimated from their fire cadence), {ehp:0} effective HP each"
                : $"about {dps:0} damage per second on you, {ehp:0} effective HP";
            var effects = tackling[a.Name];
            var scram = effects.Contains("scram");
            var point = effects.Contains("point");
            var web = info is { Web: true } || effects.Contains("web");
            var neut = info is { Neut: true } || effects.Contains("neut");
            var jam = info is { Jam: true };
            score += scram || point ? 1000 : web ? 300 : neut ? 200 : jam ? 150 : 0;
            var ewar = new List<string>();
            if (scram) ewar.Add("scrams you");
            if (point) ewar.Add("points you");
            if (web) ewar.Add("webs");
            if (neut) ewar.Add("neuts");
            if (jam) ewar.Add("jams");
            if (ewar.Count > 0) reason = $"it {string.Join(" and ", ewar)}";
            list.Add((a.Name, score, reason));
        }
        return list.OrderByDescending(x => x.Item2).ToList();
    }

    /// <summary>Who you are shooting: the last name your hits landed on.</summary>
    public string? CurrentTarget
    {
        [MethodImpl(MethodImplOptions.Synchronized)] // read by the web page while the log loop adds hits
        get => _out.Count == 0 ? null : _out[^1].Who;
    }

    // Capacitor replay, advanced second by second as the fight goes on (not replayed from the start each time)
    private ShipProfile? _capShip;
    private DateTime _capStart;
    private int _capSecond;
    private double _capValue;
    private (int Second, double Neuted, (double Pct, double? SecondsLeft) Result)? _capLast;

    /// <summary>Simulated capacitor seconds so far (tests: the replay is incremental).</summary>
    internal long CapSteps { get; private set; }

    /// <summary>Capacitor estimate: started full, everything running, neuts subtracted as logged.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (double Pct, double? SecondsLeft)? Cap(DateTime now)
    {
        if (Ship is not { CapCapacity: > 0, CapRechargeSeconds: > 0 } s || Started is not { } start) return null;
        double Regen(double c) => 10 * s.CapCapacity / s.CapRechargeSeconds * (Math.Sqrt(Math.Clamp(c, 0, 1)) - Math.Clamp(c, 0, 1));
        var elapsed = (int)Math.Max(0, (now - start).TotalSeconds);
        // A new fight, a new fit, or a question about an earlier moment: replay from the start
        if (!ReferenceEquals(_capShip, s) || _capStart != start || elapsed < _capSecond)
        {
            (_capShip, _capStart, _capSecond, _capValue, _capLast) = (s, start, 0, s.CapCapacity, null);
        }
        for (; _capSecond < elapsed; _capSecond++, CapSteps++)
            _capValue = Math.Clamp(_capValue + Regen(_capValue / s.CapCapacity) - s.CapUsagePerSecond, 0, s.CapCapacity);
        // The same second and the same neuts: the same answer (the advice and the web snapshot both ask)
        if (_capLast is { } last && last.Second == elapsed && last.Neuted == _neutedGj) return last.Result;
        var cap = Math.Max(0, _capValue - _neutedGj);
        // Run forward to see when it hits zero (at most 10 minutes)
        double? left = null;
        var c2 = cap;
        for (var t = 0; t < 600; t++)
        {
            c2 += Regen(c2 / s.CapCapacity) - s.CapUsagePerSecond - (_neutedGj > 0 ? _neutedGj / Math.Max(10, elapsed) : 0);
            if (c2 <= 0) { left = t; break; }
        }
        var result = (Math.Round(cap / s.CapCapacity * 100), left);
        _capLast = (elapsed, _neutedGj, result);
        return result;
    }

    /// <summary>Advice that is not the stay/leave call: kill order, hit quality, capacitor. Each said once, or on change.</summary>
    private List<Call> Advice(DateTime now)
    {
        var calls = new List<Call>();
        // Kill order: only when the best target is clearly not what you are shooting
        var order = KillOrder(now);
        if (order.Count >= 2 && CurrentTarget is { } target && order[0].Name != target && now - _lastPrimaryAt > TimeSpan.FromSeconds(30)
            && order[0].Name != _lastPrimary && (order.FirstOrDefault(o => o.Name == target).Score is var cur && cur < 0.6 * order[0].Score))
        {
            _lastPrimary = order[0].Name;
            _lastPrimaryAt = now;
            calls.Add(new Call(1, $"Primary: {order[0].Name} ({order[0].Reason}).", $"Primary {Short(order[0].Name)}. {order[0].Reason}.",
                "Kill order: the target doing the most damage to you per second it takes to kill comes first; scramblers, webs and neuts before that.") { Rule = "fight.kill_order" });
        }
        // Hit quality: mostly weak hits mean a low hit chance (range, usually); many misses with ordinary hits, tracking
        if (HitQuality() is { } q && ShotMix() is { Shots: >= GrazingMinShots } mix)
        {
            var est = RangeEstimate(now);
            // Also when the range estimate (hit words through the turret formula) is sure they sit in falloff
            var falloff = est is { Confident: true, Regime: "falloff", HitChance: < 0.75 };
            var tracking = est is { Confident: true, Regime: "tracking" };
            var grazing = mix.Grazing;
            if (!_saidGrazing && !tracking && (grazing || falloff))
            {
                _saidGrazing = true;
                var (rangeText, rangeSpeech) = RangeWords(now);
                var lead = grazing ? $"{mix.WeakOfHits:P0} of your hits are grazing: they are probably in falloff." : "Your hits and misses look like falloff.";
                calls.Add(new Call(1, $"{lead}{rangeText} Longer-range ammo, or Sharpshooter mode.",
                    "Hits are grazing. Check range." + rangeSpeech,
                    $"Of your last {mix.Hits} hits {mix.Weak} were weak (grazes, glances). Under the hit roll a hit's quality only depends on your hit chance: "
                    + "about a quarter of hits are weak when every shot could hit, most of them once the chance is under a half, which is about one falloff out "
                    + "(or a target too fast for your tracking)."
                    + (rangeText.Length > 0 && est is { } r ? " " + r.Why : "")) { Rule = "fight.range" });
            }
            // Many misses while enough hits are not mostly weak: tracking (with mostly weak hits it is range, said
            // above; with only a few hits the roll cannot tell the two apart)
            if (!_saidMissing && (tracking || (q.Miss >= 0.3 && mix.Hits >= GrazingMinHits && !grazing && !falloff)))
            {
                _saidMissing = true;
                calls.Add(new Call(1, $"{q.Miss:P0} of your shots miss: tracking. Slow down, change orbit, or let them come to you.",
                    "Missing a lot. Tracking.", "Many outright misses mean your turrets cannot follow the target's angular speed."
                    + (tracking && est is { } r ? " " + r.Why : "")) { Rule = "fight.tracking" });
            }
        }
        // Crystal: once per family, when the targets' resists make it matter
        if (CrystalCall(now) is { } crystal) calls.Add(crystal);
        // Capacitor: once at 45 and at 20 seconds left
        if (Cap(now) is { SecondsLeft: { } secs } cap)
            foreach (var mark in new[] { 45, 20 })
                if (secs <= mark && _capSaid.Add(mark))
                    calls.Add(new Call(mark == 20 ? 2 : 1, $"Capacitor about {cap.Pct:0}%: empty in about {secs:0} seconds at this rate{(_neutedGj > 0 ? $" ({_neutedGj:0} GJ neutralized so far)" : "")}. Pulse the repairer.",
                        $"Cap {secs:0} seconds. Pulse the rep.", "Capacitor replayed from your fit with everything running, minus the neuts in the log.") { Rule = "fight.capacitor" });
        return calls;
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
        var elapsed = Math.Max(0, (now - (_repStateSince ?? anchor)).TotalSeconds);
        var on = _repairHistory.On + (_repRunning == true ? elapsed : 0);
        var unknown = _repairHistory.Unknown + (_repRunning is null ? elapsed : 0);
        // Each edge includes known repairs, plus none, half or all of the uncertain ones.
        var repLow = on * s.ArmorRepPerSecond;
        var repMid = (on + unknown / 2) * s.ArmorRepPerSecond;
        var repHigh = (on + unknown) * s.ArmorRepPerSecond;
        var shieldRep = (on + unknown) * s.ShieldRepPerSecond;

        (double, double, double) Drain(double armorRep, double shieldBoost)
        {
            double sh = _anchorShield, ar = _anchorArmor, hu = _anchorHull;
            double dmg = _damageSinceAnchor - _remoteRepsSinceAnchor;
            // Repairs land on their own layer up to its maximum; damage peels layers in order
            var take = Math.Min(sh + shieldBoost, Math.Max(0, dmg));
            sh = Math.Clamp(sh + shieldBoost - take, 0, s.Shield); dmg -= take;
            take = Math.Min(ar + armorRep, Math.Max(0, dmg));
            ar = Math.Clamp(ar + armorRep - take, 0, s.Armor); dmg -= take;
            hu = Math.Clamp(hu - Math.Max(0, dmg), 0, s.Hull);
            return (sh, ar, hu);
        }
        var low = Drain(repLow, 0);
        var mid = Drain(repMid, shieldRep / 2);
        var high = Drain(repHigh, shieldRep);
        return new HpEstimate(low.Item1, low.Item2, low.Item3, mid.Item1, mid.Item2, mid.Item3, high.Item1, high.Item2, high.Item3, _anchorSource);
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

        /// <summary>Whether the hits say "low hit chance" (see <see cref="GrazingShare"/>).</summary>
        public bool Grazing => Hits >= GrazingMinHits && WeakOfHits >= GrazingShare;
    }

    /// <summary>
    /// The grazing call fires when at least this share of your recent hits are weak. Derived from the hit
    /// roll (design doc section 7, <see cref="RangeInverter"/>): a shot hits with chance c, a hit rolls X
    /// uniformly below c and the weak words (grazes, glances, lightly hits) are X from 0.01 to 0.26. So a
    /// shot is weak with chance min(c, 0.26) − 0.01, never more than 25% of all shots: the old trigger
    /// (35% of all shots) could only fire by luck. As a share of the hits it is (min(c, 0.26) − 0.01) ÷ c:
    /// 25% when every shot could hit (optimal, tracking fine), about 50% at one falloff out (c = 0.5), 60%
    /// at c ≈ 0.42 (about 1.1 falloffs) and 95% at 1.5 falloffs. Simulated 60-shot fights under that roll
    /// fire at 1.5 falloffs about nine times in ten and at optimal under one in a hundred. The word bands are
    /// the community's tables, not CCP's: #28 (real combat logs) should confirm the threshold.
    /// </summary>
    public const double GrazingShare = 0.6;

    /// <summary>Hits needed in the window before their mix says anything.</summary>
    public const int GrazingMinHits = 6;

    /// <summary>Shots needed (hits and misses) before the hit-quality calls, and the window they look at.</summary>
    public const int GrazingMinShots = 15, GrazingWindow = 30;

    /// <summary>Your last <see cref="GrazingWindow"/> shots (null before the first).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public HitMix? ShotMix()
    {
        if (_shots.Count == 0) return null;
        var last = _shots.TakeLast(GrazingWindow).ToList();
        var misses = last.Count(s => s.Miss);
        return new HitMix(last.Count, last.Count - misses, last.Count(s => s.Weak), misses);
    }

    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public List<Tackle> TacklesOn(DateTime now)
        => _tackle.Where(t => now - t.Value < TackleHold).Select(t => new Tackle(t.Key.Kind, t.Key.Source, t.Value)).ToList();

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
        var reps = _repRunning == false ? 0 : s.ArmorRepPerSecond + s.ShieldRepPerSecond;
        var net = IncomingDps(now) - reps;
        if (net <= 1) return null;
        return Estimate(now).TankLow / net;
    }

    /// <summary>Align + reaction + a margin: how long getting out actually takes.</summary>
    public double ExitSeconds => (Ship?.AlignSeconds ?? 10) + ReactionSeconds + 2;

    // ---- decisions ----

    private static bool TankFading(double? ttl) => ttl is < 30;
    private bool NeedsImmediateExit(double? ttl) => ttl < 1.5 * ExitSeconds;

    private Call? Decide(DateTime now)
    {
        var want = Classify(now, out var why);
        LastWhy = why; // "why" always explains the latest numbers
        if (want != _pending) { _pending = want; _pendingSince = now; }
        // A change must hold for 3 seconds (no flapping); tackle, leave and unknown act at once.
        var urgent = want is Verdict.Leave or Verdict.Tackled or Verdict.Unknown;
        var previous = _verdict;
        if (urgent || now - _pendingSince >= TimeSpan.FromSeconds(3))
            _verdict = want;

        // Scrambled with the tank running out: the one thing left to say is what to do about it
        if (want == Verdict.Tackled && !_tackledLosingSaid && TankFading(TimeToHull(now))
            && TacklesOn(now).FirstOrDefault(t => t.Kind is "scram" or "point") is { } tackler)
        {
            _tackledLosingSaid = true;
            return new Call(2, $"Tank fading after a tackle attempt from {tackler.Source}. Focus {tackler.Source} or overheat.",
                $"Tank fading. Focus {Short(tackler.Source)} or overheat.", why) { Rule = "fight.tackled_fading" };
        }
        var warpAvailable = previous == Verdict.Tackled && _verdict == Verdict.Leave;
        if (!warpAvailable && Rank(_verdict) <= Rank(previous)) return null;
        return want switch
        {
            Verdict.Thinning => new Call(2, "Losing the tank race: plan your exit.", "Losing. Plan exit.", why) { Rule = "fight.losing" },
            Verdict.Leave => new Call(2, "Leave now: your tank will not hold long enough to warp later.", "Warp out now.", why) { Rule = "fight.leave" },
            _ => null // tackle has its own call
        };
    }

    private static int Rank(Verdict v) => v switch { Verdict.Holding => 1, Verdict.Thinning => 2, Verdict.Leave => 3, Verdict.Tackled => 4, _ => 0 };

    private Verdict Classify(DateTime now, out string why)
    {
        var tackled = TacklesOn(now).Any(t => t.Kind == "scram" || t.Kind == "point");
        var ttl = TimeToHull(now);
        var exit = ExitSeconds;
        var dps = IncomingDps(now);
        var tankKnown = Ship is not null && _anchorTime is not null;
        why = !tankKnown ? "Tank unknown." : ttl is not null ? "Tank pressure rising." : "Tank holding.";
        if (tackled)
        {
            why = "Tackle attempt logged. " + why;
            return Verdict.Tackled;
        }
        if (!tankKnown) return Verdict.Unknown;
        if (dps < 1) return Verdict.Idle;
        if (ttl is null) return Verdict.Holding;
        if (NeedsImmediateExit(ttl)) return Verdict.Leave;
        if (ttl < 3 * exit) return Verdict.Thinning;
        return Verdict.Holding;
    }

    public Verdict Current => _verdict;

    /// <summary>Answer-first status for "status" mid-fight.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // read by the log loop, voice and the web page
    public string Spoken(DateTime now)
    {
        if (!Active(now)) return "No fight.";
        var verdict = _verdict switch
        {
            Verdict.Leave => "Leave now", Verdict.Thinning => "Losing", Verdict.Tackled => "Tackle attempt",
            Verdict.Unknown => "Tank unknown", _ => "Holding"
        };
        // Names on you, each counted as its confident cadence count (one when unsure)
        var counts = Attackers(now).Select(a => a.Player ? 1 : CountOrOne(a.Name, now)).ToList();
        var on = counts.Sum();
        return $"{verdict}. {(counts.Any(c => c > 1) ? "About " : "")}{on} on you.";
    }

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
            repairer = _repRunning switch { true => "on", false => "off", _ => "unknown" },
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
            crystal = CrystalChoice(now) is { } cr ? new { family = cr.Family, gain = cr.Gain, text = cr.Text, why = cr.Why } : null,
            ammo = AmmoChoice(now) is { } am ? new { family = am.Family, current = am.Current, suggested = am.Suggested, gain = am.Gain, text = am.Text, why = am.Why } : null,
            shield_gone_at = ShieldGoneAt,
            hit_quality = HitQuality() is { } q
                ? new { weak_pct = Math.Round(q.Weak * 100), miss_pct = Math.Round(q.Miss * 100), weak_of_hits_pct = ShotMix() is { Hits: > 0 } hm ? Math.Round(hm.WeakOfHits * 100) : (double?)null }
                : null,
            kills = _kills.Count == 0 ? null : _kills.Select(k => new { name = k.Key, count = k.Value }).ToList(),
            kill_order = KillOrder(now).Take(4).Select(o => new { name = o.Name, reason = o.Reason }).ToList(),
            target = CurrentTarget,
            mission = MissionTitle is null ? null : new { title = MissionTitle, next_wave = _mission is { } m && _missionWave < m.Count ? m[_missionWave].Title : null },
            capacitor = Cap(now) is { } c ? new { pct = c.Pct, empty_in_s = c.SecondsLeft, neutralized_gj = Math.Round(_neutedGj) } : null,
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

    private static string Short(string name) => name.Length > 24 ? name[..24] : name;

    [GeneratedRegex(@"^\[\s*(\d{4}\.\d{2}\.\d{2} \d{2}:\d{2}:\d{2})\s*\]\s*\((\w+)\)\s*(.*)$")]
    private static partial Regex Stamp();

    // "52 to Guristas Despoiler - Light Missile - Hits" / "34 from Pilot[TICK](Comet) - Light Ion Blaster II - Smashes"
    [GeneratedRegex(@"^(\d+)\s+(to|from)\s+(.+?)(?:\s+-\s+(.*))?$")]
    private static partial Regex Hit();

    // "Pithum Nullifier misses you completely - Scourge Heavy Missile"
    [GeneratedRegex(@"^(.+?)\s+misses you completely(?:\s+-\s+(.+))?", RegexOptions.IgnoreCase)]
    private static partial Regex MissesYou();

    // "Your Small Focused Pulse Laser II misses Pithum Nullifier completely"
    [GeneratedRegex(@"^Your (.+?) misses (.+?) completely", RegexOptions.IgnoreCase)]
    private static partial Regex YouMiss();

    // "42 GJ energy neutralized Corpii Herald - Small Energy Neutralizer II"
    [GeneratedRegex(@"^(\d+)\s*GJ energy neutralized\s+(.+?)(?:\s+-\s+.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Neut();

    // "120 remote armor repaired by Pilot[TICK](Guardian) - Large Remote Armor Repairer II"
    [GeneratedRegex(@"^(\d+)\s+remote (?:armor|shield|hull|structure) (?:repaired|boosted) by\s+", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteRep();

    // "Name[TICK](Ship)" or "Name [TICK] (Ship)"
    [GeneratedRegex(@"^(.+?)\s*\[([^\]]+)\]\s*\(([^)]+)\)")]
    private static partial Regex PlayerName();
}
