using System.Globalization;
using System.Text.RegularExpressions;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>
/// How many NPCs of one name are shooting you, from the fire cadence in the combat log (flight
/// assistant phase C). Every NPC of a type fires on the same fixed cycle (static data), so one name's
/// stream of hits and misses is a sum of pulse trains with that period. Two estimates of the number of
/// trains are compared:
/// <list type="bullet">
/// <item>Separation (a lower bound): two shots of one NPC are at least ⌊cycle⌋ log-seconds apart, so
/// shots closer together than that come from different NPCs. The most shots in such a window is a
/// lower bound on the count.</item>
/// <item>Rate: (shots − 1) × cycle ÷ the time they span: the count when every one of them keeps
/// shooting you.</item>
/// </list>
/// When both agree over several cycles the count is confident; NPCs that switch to your drones, or
/// that the server fires late, lower the rate and the confidence with it. Pure.
/// </summary>
public static class EnemyCounter
{
    /// <summary>A count with its confidence (0–1); only a <see cref="Confident"/> one is shown or spoken as a number.</summary>
    public sealed record EnemyCount(string Name, int Count, double Confidence, int LowerBound, double RateEstimate, double Cycle, int Shots)
    {
        public const double ConfidentAt = 0.6;
        public bool Confident => Confidence >= ConfidentAt;
        public string Label => Confident && Count > 1 ? $"~{Count} {Name}" : Name;
    }

    /// <summary>
    /// One weapon stream (one name, one weapon) of log times (whole seconds) with its cycle in seconds.
    /// Null when it is not shooting now (nothing in the last two cycles) or there is too little to count.
    /// </summary>
    public static EnemyCount? Count(string name, IReadOnlyList<DateTime> times, double cycle, DateTime now)
    {
        if (cycle <= 0 || times.Count == 0) return null;
        var window = Math.Max(20, 4 * cycle);
        var recent = times.Where(t => (now - t).TotalSeconds <= window).Order().ToList();
        if (recent.Count == 0 || (now - recent[^1]).TotalSeconds > 2 * cycle + 1) return null;
        var secs = recent.Select(t => (t - recent[0]).TotalSeconds).ToList();
        var span = secs[^1];

        // Separation: shots of one NPC are ⌊cycle⌋ seconds apart or more (log times are whole seconds)
        var width = Math.Max(0, Math.Floor(cycle) - 1);
        int lower = 0;
        for (int i = 0, j = 0; j < secs.Count; j++)
        {
            while (secs[j] - secs[i] > width) i++;
            lower = Math.Max(lower, j - i + 1);
        }

        // Rate: shots per cycle over the span they cover
        var cycles = span / cycle;
        var rate = span >= cycle ? (recent.Count - 1) * cycle / span : lower;
        var count = Math.Max(lower, (int)Math.Round(rate, MidpointRounding.AwayFromZero));
        if (count <= 0) return null;

        var seen = Math.Clamp((cycles - 1) / 3, 0, 1);                   // about four cycles for a full say
        var agree = Math.Abs((int)Math.Round(rate, MidpointRounding.AwayFromZero) - lower) switch { 0 => 1.0, 1 => 0.6, _ => 0.3 };
        var whole = 1 - Math.Abs(rate - Math.Round(rate)) * (rate >= lower ? 1 : 0.5); // 0.5 … 1: how near a whole number
        var confidence = Math.Round(seen * agree * whole, 2);
        return new EnemyCount(name, count, confidence, lower, Math.Round(rate, 2), cycle, recent.Count);
    }

    /// <summary>One name's count over its weapon streams (an NPC with turrets and missiles fires both): the best-supported one.</summary>
    public static EnemyCount? Combine(IEnumerable<EnemyCount?> streams)
        => streams.Where(s => s is not null).Select(s => s!)
            .OrderByDescending(s => s.Confidence).ThenByDescending(s => s.Count).FirstOrDefault();
}

/// <summary>
/// The "shield gone" anchor (flight assistant phase C). The log shows damage after your resists, so
/// against an NPC with a known damage profile the size of its hits depends on the layer they land on.
/// When armor resists differ from shield resists, the ratio of later hits to the hits taken while the
/// shield was surely up jumps to armor ÷ shield resonance (for that NPC's damage types) when the shield
/// breaks. Fires only on a clear change over several hits. Pure.
/// </summary>
public static class LayerFingerprint
{
    public sealed record Result(double Observed, double Expected, int Baseline, int Recent);

    /// <summary>Hits needed before and after.</summary>
    public const int MinHits = 4;

    /// <summary>The layers must differ at least this much for the hit sizes to tell them apart.</summary>
    public const double MinContrast = 0.25;

    /// <summary>Resonance of a layer against a damage mix (weights need not sum to one).</summary>
    public static double Resonance(double[] mix, double[] layer)
    {
        var sum = mix.Sum();
        return sum <= 0 ? 1 : Enumerable.Range(0, 4).Sum(i => mix[i] * layer[i]) / sum;
    }

    /// <summary>
    /// Whether the recent hits look like armor hits: the ratio of medians is near armor ÷ shield and far
    /// from one, and most recent hits on their own sit past the midpoint. Null when it does not.
    /// </summary>
    public static Result? ShieldGone(IReadOnlyList<double> shieldHits, IReadOnlyList<double> recentHits, double[] npcMix, double[] shieldReso, double[] armorReso)
    {
        if (shieldHits.Count < MinHits || recentHits.Count < MinHits) return null;
        var rs = Resonance(npcMix, shieldReso);
        var ra = Resonance(npcMix, armorReso);
        if (rs <= 0) return null;
        var expected = ra / rs;
        var contrast = Math.Abs(expected - 1);
        if (contrast < MinContrast) return null;
        var baseline = Median(shieldHits);
        if (baseline <= 0) return null;
        var observed = Median(recentHits) / baseline;
        if (Math.Abs(observed - expected) > 0.35 * contrast || Math.Abs(observed - 1) < 0.65 * contrast) return null;
        // Several hits each past the halfway mark, not one lucky median
        var mid = (1 + expected) / 2;
        var past = recentHits.Count(h => expected < 1 ? h / baseline < mid : h / baseline > mid);
        if (past < Math.Ceiling(0.75 * recentHits.Count)) return null;
        return new Result(Math.Round(observed, 2), Math.Round(expected, 2), shieldHits.Count, recentHits.Count);
    }

    internal static double Median(IReadOnlyList<double> v)
    {
        var s = v.Order().ToList();
        return s.Count == 0 ? 0 : s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }
}

/// <summary>Your turrets as the turret formula needs them (metres, radians per second).</summary>
public sealed partial record TurretGeometry(string Weapon, double Optimal, double Falloff, double Tracking, double SignatureResolution)
{
    /// <summary>
    /// The first turret of a fit. From the engine's application numbers (<see cref="WeaponReport.Application"/>:
    /// optimal, falloff, tracking and the turret's own signature resolution, all from the static data) when
    /// the report has them; otherwise from the weapon line ("12.4 km + 5 km falloff, tracking 0.3") with the
    /// signature resolution guessed (see <see cref="SignatureResolutionFor"/>). Null without turrets.
    /// </summary>
    public static TurretGeometry? From(IEnumerable<WeaponReport> weapons)
    {
        foreach (var w in weapons)
        {
            if (w.Application is { Missile: false, FalloffM: > 0, Tracking: > 0 } a)
                return new TurretGeometry(w.Weapon, a.OptimalM, a.FalloffM, a.Tracking,
                    a.OptimalSigRadiusM > 0 ? a.OptimalSigRadiusM : SignatureResolutionFor(w.Weapon, a.Tracking));
            if (w.Application is { Missile: true }) continue;
            if (TurretRange().Match(w.Range) is { Success: true } m)
            {
                double D(int g) => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
                return new TurretGeometry(w.Weapon, D(1) * 1000, D(2) * 1000, D(3), SignatureResolutionFor(w.Weapon, D(3)));
            }
        }
        return null;
    }

    /// <summary>
    /// The signature resolution that goes with a tracking number when the static data's own value is
    /// missing (a fallback). Today's static data rates every turret's tracking at a 40,000 m signature
    /// resolution (tracking numbers in the hundreds); the older scale (tracking under ten radians per
    /// second) went with the turret size, read from its name.
    /// </summary>
    public static double SignatureResolutionFor(string weapon, double tracking)
        => tracking > 10 ? 40_000 : SignatureResolutionOf(weapon);

    /// <summary>Turret size from its name: the size words of lasers, hybrids and projectiles (the old 40/125/400/1000 m scale).</summary>
    public static double SignatureResolutionOf(string weapon)
    {
        var n = weapon;
        if (Regex.IsMatch(n, @"\b(Giga|Quad|Ultratidal|Exa|Hexa)\b|XL\b|Capital", RegexOptions.IgnoreCase)) return 1000;
        if (Regex.IsMatch(n, @"\b(Mega|Tachyon|Dual Heavy|Blaster Cannon|Dual 250mm|350mm|425mm Railgun|Dual 425mm|Dual 650mm|800mm|1200mm|1400mm)\b|Mega Pulse|Large", RegexOptions.IgnoreCase)) return 400;
        if (Regex.IsMatch(n, @"\b(Medium|Heavy|Focused Medium|Dual 150mm|200mm Railgun|250mm Railgun|Dual 180mm|220mm|425mm AutoCannon|650mm|720mm)\b", RegexOptions.IgnoreCase)) return 125;
        return 40;
    }

    [GeneratedRegex(@"^([\d.]+) km \+ ([\d.]+) km falloff, tracking ([\d.]+)", RegexOptions.CultureInvariant)]
    private static partial Regex TurretRange();
}

/// <summary>
/// Range from your hit quality (flight assistant phase C): the turret formula run backwards. Each shot
/// hits with chance c = 0.5^((ω·sigRes/(tracking·sig))² + (max(0, d − optimal)/falloff)²); a hit rolls
/// X uniformly below c and does X + 0.49 of the damage (under 0.01: a wrecking hit). The log's hit words
/// are bands of that multiplier, so misses and hit words together give c by maximum likelihood, and c
/// with your optimal, falloff and tracking and the target's orbit speed and signature gives the
/// distance. An estimate: the word bands are approximate (section 7, verify), the target is assumed to
/// orbit at its cruise speed and your own movement is ignored. Pure.
/// </summary>
public static class RangeInverter
{
    public sealed record RangeEstimate(double? Km, double? LowKm, double? HighKm, string Regime, double HitChance, int Shots, bool Confident, string Why);

    /// <summary>Shots needed before an estimate.</summary>
    public const int MinShots = 10;

    /// <summary>
    /// The roll range X ∈ [lo, hi) of each hit word (damage multiplier − 0.49). Approximate: the client's
    /// thresholds are not published; these follow the community's tables.
    /// </summary>
    private static readonly Dictionary<string, (double Lo, double Hi)> Bands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Wrecks"] = (0, 0.01),
        ["Smashes"] = (0.76, 1.0),
        ["Penetrates"] = (0.51, 0.76),
        ["Hits"] = (0.26, 0.51),
        ["Lightly Hits"] = (0.135, 0.26),
        ["Glances Off"] = (0.135, 0.26),
        ["Grazes"] = (0.01, 0.135),
        ["Barely Scratches"] = (0.01, 0.135),
    };

    /// <summary>Hit chance by maximum likelihood with its interval (log-likelihood within 1 of the best).</summary>
    public static (double Best, double Low, double High)? HitChance(IReadOnlyList<string?> shots)
    {
        if (shots.Count == 0) return null;
        var grid = Enumerable.Range(1, 200).Select(i => i / 200.0).ToArray();
        var ll = grid.Select(c => shots.Sum(q => Math.Log(Math.Max(1e-9, Likelihood(q, c))))).ToArray();
        var best = Array.IndexOf(ll, ll.Max());
        var inside = grid.Where((_, i) => ll[i] >= ll[best] - 1).ToArray();
        return (grid[best], inside.Min(), inside.Max());
    }

    /// <summary>Chance of one log line given hit chance c (null = a miss).</summary>
    private static double Likelihood(string? quality, double c)
    {
        if (quality is null) return 1 - c;
        if (!Bands.TryGetValue(quality.Trim(), out var band)) return c; // an unknown word: some hit
        return Math.Max(0, Math.Min(c, band.Hi) - band.Lo);
    }

    /// <summary>The estimate from your last shots at one target (null = a miss; else the hit word).</summary>
    public static RangeEstimate? Estimate(IReadOnlyList<string?> shots, TurretGeometry turret, NpcInfo? target)
    {
        if (shots.Count < MinShots || turret.Falloff <= 0 || HitChance(shots) is not { } c) return null;
        var speed = target is null ? 0 : target.CruiseSpeed > 0 ? target.CruiseSpeed : target.Speed;
        var a = target is { Signature: > 0 } && turret.Tracking > 0 ? speed * turret.SignatureResolution / (turret.Tracking * target.Signature) : 0;
        var orbit = target?.Orbit ?? 0;
        var opt = turret.Optimal / 1000;
        var fall = turret.Falloff / 1000;
        // Almost nothing hits: far out of range or not tracking at all; misses alone give no distance
        if (shots.Count(s => s is not null) < 3)
            return new RangeEstimate(null, null, null, "unknown", c.Best, shots.Count, false,
                $"Only {shots.Count(s => s is not null)} of your last {shots.Count} shots hit: far out of range or not tracking; too few hits to estimate a distance.");
        if (c.Best >= 0.97)
            return new RangeEstimate(null, null, opt, "optimal", c.Best, shots.Count, shots.Count >= 12,
                $"From your last {shots.Count} shots almost every one could hit (turret formula, an estimate): the target is inside your optimal ({opt:0.#} km) and your guns track it.");

        var branch = PickBranch(Roots(c.Best, turret, a), orbit, out var ambiguous);
        if (branch is not { } d)
            return new RangeEstimate(null, null, null, "tracking", c.Best, shots.Count, false,
                $"Your hit chance is about {c.Best:P0} (an estimate) and its speed beats your tracking at any range: change your angle or slow it down.");
        var far = d.Far;
        double? Same(double chance) => Roots(chance, turret, a).Where(r => r.Far == far).Select(r => (double?)r.D).FirstOrDefault();
        // A higher hit chance means nearer in falloff, farther in the tracking branch
        var lo = far ? Same(Math.Min(0.99, c.High)) : Same(Math.Max(0.005, c.Low));
        var hi = far ? Same(Math.Max(0.005, c.Low)) : Same(Math.Min(0.99, c.High));
        var km = d.D / 1000;
        var rangeTerm = Math.Pow(Math.Max(0, d.D - turret.Optimal) / turret.Falloff, 2);
        var trackTerm = a > 0 ? Math.Pow(a / d.D, 2) : 0;
        var regime = rangeTerm >= trackTerm ? (d.D > turret.Optimal ? "falloff" : "optimal") : "tracking";
        var band = lo is { } l && hi is { } h ? (Low: Math.Min(l, h) / 1000, High: Math.Max(l, h) / 1000) : (Low: double.NaN, High: double.NaN);
        var confident = shots.Count >= 12 && !ambiguous && !double.IsNaN(band.Low) && band.High - band.Low <= Math.Max(4, 0.5 * km);
        var where = regime switch
        {
            "falloff" => $"in your falloff ({opt:0.#} km optimal + {fall:0.#} km falloff)",
            "tracking" => "close in, where your tracking is the problem",
            _ => "inside your optimal"
        };
        var why = $"From your last {shots.Count} shots about {c.Best:P0} would hit (misses and hit words through the turret formula, run backwards): "
                  + $"that puts the target about {km:0} km away{(double.IsNaN(band.Low) ? "" : $" ({band.Low:0}–{band.High:0} km)")}, {where}. "
                  + "An estimate: it assumes the target orbits at its usual speed and ignores your own movement"
                  + (ambiguous ? "; the hits fit both a near and a far distance." : ".");
        return new RangeEstimate(Math.Round(km, 1), double.IsNaN(band.Low) ? null : Math.Round(band.Low, 1), double.IsNaN(band.High) ? null : Math.Round(band.High, 1),
            regime, c.Best, shots.Count, confident, why);
    }

    /// <summary>Distances (m) where the formula gives this chance: the near (tracking) and far (falloff) side.</summary>
    private static List<(double D, bool Far)> Roots(double chance, TurretGeometry t, double a)
    {
        var target = -Math.Log2(Math.Clamp(chance, 1e-6, 0.999999));
        double G(double d) => (a > 0 ? Math.Pow(a / d, 2) : 0) + Math.Pow(Math.Max(0, d - t.Optimal) / t.Falloff, 2);
        var roots = new List<(double, bool)>();
        var max = t.Optimal + 8 * t.Falloff;
        double prev = 100, gp = G(prev) - target;
        for (var d = 150.0; d <= max; d += 50)
        {
            var g = G(d) - target;
            if (Math.Sign(g) != Math.Sign(gp) && gp != 0)
                roots.Add((prev + (d - prev) * gp / (gp - g), g > gp));
            (prev, gp) = (d, g);
        }
        return roots;
    }

    private static (double D, bool Far)? PickBranch(List<(double D, bool Far)> roots, double orbit, out bool ambiguous)
    {
        ambiguous = false;
        if (roots.Count == 0) return null;
        var far = roots.Where(r => r.Far).Cast<(double, bool)?>().FirstOrDefault();
        var near = roots.Where(r => !r.Far).Cast<(double, bool)?>().LastOrDefault();
        if (far is null || near is null) return far ?? near;
        if (orbit <= 0) { ambiguous = true; return far; }
        var dn = Math.Abs(near.Value.Item1 - orbit);
        var df = Math.Abs(far.Value.Item1 - orbit);
        ambiguous = Math.Min(dn, df) > 0.5 * Math.Max(dn, df);
        return dn < df ? near : far;
    }
}

/// <summary>
/// Which laser crystal family suits the targets' resists (flight assistant phase C). Laser crystals
/// differ in range and also in how much of their damage is EM versus thermal: EM-heavy (Scorch about
/// 80% EM; Radio and Infrared) or balanced (Multifrequency about 60%, Conflagration and Gleam 50%). The
/// targets' static-data resists say which kind they take more of; advised only when switching kills
/// them clearly faster. Pure.
/// </summary>
public static class CrystalAdvisor
{
    public sealed record Advice(string Family, double Gain, string Text, string Speech, string Why);

    /// <summary>Kills must get at least this much faster before a crystal is worth naming.</summary>
    public const double MinGain = 0.12;

    private static readonly (string Family, double EmShare, string Crystals, string Hole)[] Families =
    [
        ("em", 0.8, "Scorch, or Radio or Infrared", "EM"),
        ("balanced", 0.55, "Multifrequency, or Conflagration", "thermal"),
    ];

    /// <summary>Whether a damage mix is all EM and thermal (lasers).</summary>
    public static bool IsLaser(double[]? mix) => mix is { Length: 4 } m && m[0] + m[1] > 0.98 && m[0] > 0;

    public static Advice? Advise(double[]? mix, IReadOnlyCollection<(NpcInfo Info, int Count)> targets)
    {
        if (!IsLaser(mix) || targets.Count == 0) return null;
        var em = mix![0] / (mix[0] + mix[1]);
        double Work(double share) => targets.Sum(t => t.Count * t.Info.Ehp([share, 1 - share, 0, 0]));
        var now = Work(em);
        if (now <= 0) return null;
        var best = Families.Select(f => (f, Gain: now / Work(f.EmShare) - 1)).Where(x => Math.Abs(x.f.EmShare - em) >= 0.15)
            .OrderByDescending(x => x.Gain).FirstOrDefault();
        if (best.f.Family is null || best.Gain < MinGain) return null;
        var names = string.Join(", ", targets.Select(t => t.Info.Name).Distinct().Take(3));
        return new Advice(best.f.Family, Math.Round(best.Gain, 2),
            $"Their {best.f.Hole} resists are lower: {best.f.Crystals} would kill {names} about {best.Gain:P0} faster per point of damage (if its range still reaches).",
            $"{(best.f.Hole == "EM" ? "EM" : "Thermal")} hole. {best.f.Crystals.Replace(", or", " or")}.",
            $"The targets' resists from CCP's static data against your laser damage ({em:P0} EM now): an estimate that ignores the crystals' different range and damage.");
    }
}

/// <summary>
/// Which ammunition damage type suits the targets' resists, for projectile and hybrid turrets and missile
/// launchers (lasers: <see cref="CrystalAdvisor"/>). The same principle as the crystals: the loaded charge's
/// damage split against the targets' static-data resists, per point of damage, advised only when another
/// charge kills them at least <see cref="CrystalAdvisor.MinGain"/> faster. Charges of one range class share
/// range, tracking and raw damage (EMP, Phased Plasma and Fusion; Proton, Nuclear and Carbonized Lead;
/// Mjolnir, Inferno, Scourge and Nova of one missile), so there the comparison is the whole story; a charge of
/// another range class is named with its range, and the estimate ignores that difference. Hybrid charges
/// are all thermal and kinetic in similar shares, so a hybrid swap rarely clears the bar. Pure.
/// </summary>
public static partial class AmmoAdvisor
{
    /// <summary>
    /// One charge (CCP's static data, the small version: the other sizes scale every damage type alike):
    /// damage EM, thermal, kinetic, explosive; range multiplier; the turret it needs when it is Tech II.
    /// </summary>
    public sealed record Charge(string Name, string Kind, double[] Damage, double Range, string? Needs = null)
    {
        public double[] Shares => Damage.Select(d => d / Damage.Sum()).ToArray();
        public int Main => Array.IndexOf(Damage, Damage.Max());
    }

    public sealed record Advice(string Family, string Kind, string Current, string Suggested, double Gain, string Text, string Speech, string Why);

    internal static readonly Charge[] Charges =
    [
        // Projectiles: three range classes with equal raw damage inside each
        new("EMP", "projectile", [9, 0, 1, 2], 0.5), new("Phased Plasma", "projectile", [0, 10, 2, 0], 0.5), new("Fusion", "projectile", [0, 0, 2, 10], 0.5),
        new("Titanium Sabot", "projectile", [0, 0, 6, 2], 1.0), new("Depleted Uranium", "projectile", [0, 3, 2, 3], 1.0),
        new("Proton", "projectile", [3, 0, 2, 0], 1.6), new("Nuclear", "projectile", [0, 0, 1, 4], 1.6), new("Carbonized Lead", "projectile", [0, 0, 4, 1], 1.6),
        new("Hail", "projectile", [0, 0, 3.8, 13.9], 0.5, "AutoCannon"), new("Barrage", "projectile", [0, 0, 5, 6], 1.0, "AutoCannon"),
        new("Quake", "projectile", [0, 0, 5, 9], 0.25, "Artillery"), new("Tremor", "projectile", [0, 0, 3, 5], 1.8, "Artillery"),
        // Hybrids: thermal and kinetic only
        new("Antimatter", "hybrid", [0, 5, 7, 0], 0.5), new("Plutonium", "hybrid", [0, 5, 6, 0], 0.625), new("Uranium", "hybrid", [0, 4, 6, 0], 0.75),
        new("Thorium", "hybrid", [0, 4, 5, 0], 0.875), new("Lead", "hybrid", [0, 3, 5, 0], 1.0), new("Iridium", "hybrid", [0, 3, 4, 0], 1.2),
        new("Tungsten", "hybrid", [0, 2, 4, 0], 1.4), new("Iron", "hybrid", [0, 2, 3, 0], 1.6),
        new("Void", "hybrid", [0, 8.9, 8.9, 0], 0.75, "Blaster"), new("Null", "hybrid", [0, 6, 5, 0], 1.4, "Blaster"),
        new("Javelin", "hybrid", [0, 8, 6, 0], 0.25, "Railgun"), new("Spike", "hybrid", [0, 4, 4, 0], 1.8, "Railgun"),
    ];

    /// <summary>Missile damage words: one damage type each, the rest of the name (Fury, Precision, size) the same.</summary>
    internal static readonly (string Word, int Type)[] MissileTypes = [("Mjolnir", 0), ("Inferno", 1), ("Scourge", 2), ("Nova", 3)];

    private static readonly string[] TypeNames = ["EM", "thermal", "kinetic", "explosive"];

    /// <summary>
    /// The charge a loaded name is ("Republic Fleet EMP S", "Caldari Navy Antimatter Charge M", "Scourge Fury
    /// Heavy Missile"), null when it is not a projectile, hybrid or missile charge it knows.
    /// </summary>
    public static Charge? Identify(string? charge)
    {
        if (charge is not { Length: > 0 }) return null;
        if (Launched().IsMatch(charge))
            return MissileTypes.FirstOrDefault(m => Regex.IsMatch(charge, $@"\b{m.Word}\b", RegexOptions.IgnoreCase)) is { Word: not null } t
                ? new Charge(charge, "missile", Enumerable.Range(0, 4).Select(i => i == t.Type ? 1.0 : 0).ToArray(), 1)
                : null;
        // Longest names first: "Depleted Uranium" before "Uranium", "Carbonized Lead" before "Lead"
        return Charges.OrderByDescending(c => c.Name.Length).FirstOrDefault(c => Regex.IsMatch(charge, $@"\b{c.Name}\b", RegexOptions.IgnoreCase));
    }

    /// <summary>Whether a Tech II charge fits this turret (Tech II guns of its kind only).</summary>
    private static bool Fits(Charge c, string? weapon)
        => c.Needs is null || weapon is { } w && w.Contains(c.Needs, StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(w, @"\bII$");

    /// <summary>Advice for the loaded charge against these targets (null: lasers, an unknown charge, or no charge clearly better).</summary>
    public static Advice? Advise(string? charge, string? weapon, IReadOnlyCollection<(NpcInfo Info, int Count)> targets)
    {
        if (Identify(charge) is not { } now || targets.Count == 0) return null;
        double Work(double[] shares) => targets.Sum(t => t.Count * t.Info.Ehp(shares));
        var current = Work(now.Shares);
        if (current <= 0) return null;
        IEnumerable<Charge> options = now.Kind == "missile"
            ? MissileTypes.Where(m => m.Type != now.Main).Select(m => new Charge(SwapMissile(charge!, m.Word), "missile", Enumerable.Range(0, 4).Select(i => i == m.Type ? 1.0 : 0).ToArray(), 1))
            // Tech I against Tech I, Tech II against Tech II of the same turret: their raw damage differs too much across
            : Charges.Where(c => c.Kind == now.Kind && c.Name != now.Name && (c.Needs is null) == (now.Needs is null) && (c.Needs is null || c.Needs == now.Needs) && Fits(c, weapon));
        // The best per point of damage; among near-equals (within 5 points) the one closest in range
        var scored = options.Select(c => (Charge: c, Gain: current / Work(c.Shares) - 1)).Where(x => x.Gain >= CrystalAdvisor.MinGain).ToList();
        if (scored.Count == 0) return null;
        var top = scored.Max(x => x.Gain);
        var best = scored.Where(x => x.Gain >= top - 0.05).OrderBy(x => Math.Abs(Math.Log(x.Charge.Range / now.Range))).ThenByDescending(x => x.Gain).First();
        var type = TypeNames[best.Charge.Main];
        var names = string.Join(", ", targets.Select(t => t.Info.Name).Distinct().Take(3));
        var sameRange = Math.Abs(best.Charge.Range / now.Range - 1) < 0.05;
        var range = sameRange ? "same range" : $"{(best.Charge.Range > now.Range ? "longer" : "shorter")} range: {best.Charge.Range / now.Range:0.##}× the optimal of {now.Name}";
        return new Advice($"{now.Kind}:{type}", now.Kind, now.Name, best.Charge.Name, Math.Round(best.Gain, 2),
            $"Their {type} resists are lower: {best.Charge.Name} would kill {names} about {best.Gain:P0} faster per point of damage ({range}).",
            $"{char.ToUpperInvariant(type[0])}{type[1..]} hole. {best.Charge.Name}.",
            $"The targets' resists from CCP's static data against the damage split of {now.Name} and of {best.Charge.Name}: an estimate"
            + (sameRange && best.Charge.Needs == now.Needs ? " (the two have the same range and raw damage)." : " that ignores the charges' different range, tracking and raw damage."));
    }

    /// <summary>"Scourge Fury Heavy Missile" with Nova → "Nova Fury Heavy Missile" (faction prefixes kept).</summary>
    private static string SwapMissile(string charge, string word)
        => Regex.Replace(charge, @"\b(Mjolnir|Inferno|Scourge|Nova)\b", word, RegexOptions.IgnoreCase);

    [GeneratedRegex(@"\b(Missile|Rocket|Torpedo)s?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Launched();
}

/// <summary>The flight-assistant profile bits the fight estimators need, read from the engine's fit report.</summary>
public static class FightProfiles
{
    /// <summary>Shield, armor, hull resonance (1 − resist) by EM, thermal, kinetic, explosive.</summary>
    public static double[][] Resonance(TankReport tank)
        => new[] { "shield", "armor", "hull" }.Select(l => tank.Layer(l).ResistsPct)
            .Select(r => new[] { 1 - r.Em / 100, 1 - r.Thermal / 100, 1 - r.Kinetic / 100, 1 - r.Explosive / 100 }).ToArray();
}
