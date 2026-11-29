using EveBoardComputer.Dogma;

namespace EveBoardComputer.Services;

/// <summary>
/// The duel's arithmetic (flight assistant phase D), free of I/O so it can be tested: how much of a
/// ship's damage lands at a range, which range the faster ship picks, the Monte Carlo win chance
/// over candidate fits, heat, skills and hit quality, the bait penalty, and how an observed hit
/// re-weights the candidate fits.
/// </summary>
public static class DuelModel
{
    /// <summary>One weapon group as the range model sees it.</summary>
    public sealed record Gun(double Dps, WeaponApplication Application);

    /// <summary>A ship in the fight: tank against the other's mix, guns, drones, speed, signature, tackle.</summary>
    public sealed record Ship(double Ehp, double Reps, List<Gun> Guns, double DroneDps,
        double Speed, double SpeedNoProp, double Sig, double SigNoProp, bool Mwd, bool Scram, bool Web)
    {
        /// <summary>Damage the model does not know how to apply (guns without application data).</summary>
        public double FlatDps { get; init; }

        public double PaperDps => Guns.Sum(g => g.Dps) + DroneDps + FlatDps;
    }

    public static Ship ShipOf(FitReport stats, bool scram, bool web)
    {
        var guns = stats.Damage.Weapons.Where(w => w.Application is not null).Select(w => new Gun(w.Dps, w.Application!)).ToList();
        var flat = stats.Damage.Weapons.Where(w => w.Application is null).Sum(w => w.Dps);
        var nav = stats.Navigation;
        var mwd = nav.PropModule?.Contains("Microwarpdrive", StringComparison.OrdinalIgnoreCase) == true;
        return new Ship(stats.Tank.Ehp, stats.Tank.ActiveRepEhpPerSecond, guns, stats.Damage.DroneDps ?? 0,
            nav.Speed(), nav.MaxVelocity, nav.SignatureWithPropM ?? nav.SignatureM, nav.SignatureM, mwd, scram, web) { FlatDps = flat };
    }

    // ---- application ----

    public const double ScramRangeM = 9_000, WebRangeM = 10_000, DroneRangeM = 60_000;

    /// <summary>Drones chase and mostly apply; a flat share stands in for their tracking.</summary>
    public const double DroneApplication = 0.8;

    /// <summary>Turret damage factor (Pyfa): chance to hit from tracking and range, wrecking hits included.</summary>
    public static double Turret(WeaponApplication w, double rangeM, double angular, double targetSig)
    {
        var track = w.Tracking > 0 && targetSig > 0 ? angular * (w.OptimalSigRadiusM > 0 ? w.OptimalSigRadiusM : 40_000) / (w.Tracking * targetSig) : 0;
        var fall = w.FalloffM > 0 ? Math.Max(0, rangeM - w.OptimalM) / w.FalloffM : rangeM > w.OptimalM ? 99 : 0;
        var cth = Math.Pow(0.5, track * track + fall * fall);
        var wrecking = Math.Min(cth, 0.01);
        var normal = cth - wrecking;
        return wrecking * 3 + (normal > 0 ? normal * ((0.01 + cth) / 2 + 0.49) : 0);
    }

    /// <summary>Missile damage factor: nothing beyond flight range, else signature and speed against the explosion.</summary>
    public static double Missile(WeaponApplication w, double rangeM, double targetSig, double targetSpeed)
    {
        if (rangeM > w.FlightRangeM) return 0;
        if (w.ExplosionRadiusM <= 0) return 1;
        var sigFactor = targetSig / w.ExplosionRadiusM;
        var speedFactor = targetSpeed <= 0 || w.ExplosionVelocity <= 0 ? 1 : Math.Pow(sigFactor * w.ExplosionVelocity / targetSpeed, w.Drf > 0 ? w.Drf : 1);
        return Math.Clamp(Math.Min(sigFactor, speedFactor), 0, 1);
    }

    /// <summary>
    /// Both ships at one range: scrams switch the other's microwarpdrive off, webs slow the other by
    /// 60 %, the faster ship orbits (transversal 80 % of its speed). Applied DPS each way.
    /// </summary>
    public static (double MeOnThem, double ThemOnMe) Applied(Ship me, Ship them, double rangeM)
    {
        var (meSpeed, meSig) = Movement(me, them, rangeM);
        var (themSpeed, themSig) = Movement(them, me, rangeM);
        var angular = 0.8 * Math.Max(meSpeed, themSpeed) / Math.Max(rangeM, 500);
        return (Dps(me, rangeM, angular, themSig, themSpeed), Dps(them, rangeM, angular, meSig, meSpeed));
    }

    private static (double Speed, double Sig) Movement(Ship self, Ship other, double rangeM)
    {
        var scrammed = other.Scram && rangeM <= ScramRangeM && self.Mwd;
        var speed = scrammed ? self.SpeedNoProp : self.Speed;
        var sig = scrammed ? self.SigNoProp : self.Sig;
        if (other.Web && rangeM <= WebRangeM) speed *= 0.4;
        return (speed, sig);
    }

    private static double Dps(Ship s, double rangeM, double angular, double targetSig, double targetSpeed)
        => s.Guns.Sum(g => g.Dps * (g.Application.Missile ? Missile(g.Application, rangeM, targetSig, targetSpeed) : Turret(g.Application, rangeM, angular, targetSig)))
           + (rangeM <= DroneRangeM ? s.DroneDps * DroneApplication : 0) + s.FlatDps;

    /// <summary>Ranges the faster ship can choose from (metres).</summary>
    public static readonly double[] Ranges = [1_000, 2_000, 3_500, 5_000, 7_500, 10_000, 12_500, 15_000, 20_000, 25_000, 30_000, 40_000, 50_000, 60_000, 75_000];

    /// <summary>The range where <paramref name="chooser"/> out-kills <paramref name="other"/> by the most (kill rate minus being-killed rate).</summary>
    public static double PreferredRange(Ship chooser, Ship other)
    {
        double best = Ranges[0], bestScore = double.NegativeInfinity;
        foreach (var r in Ranges)
        {
            var (mine, theirs) = Applied(chooser, other, r);
            var score = Math.Max(0, mine - other.Reps) / Math.Max(other.Ehp, 1) - Math.Max(0, theirs - chooser.Reps) / Math.Max(chooser.Ehp, 1);
            if (score > bestScore + 1e-12) (best, bestScore) = (r, score);
        }
        return best;
    }

    /// <summary>The chance that <paramref name="me"/> decides the range: the faster ship does, near-equal speeds are a toss-up.</summary>
    public static double RangeControl(Ship me, Ship them)
        => them.Speed <= 0 ? 0.95 : Math.Clamp(0.5 + (me.Speed / them.Speed - 1) * 2.5, 0.05, 0.95);

    // ---- Monte Carlo ----

    /// <summary>A candidate fit for them with its prior weight (recency and source).</summary>
    public sealed record Prior(Ship Them, Ship Me, double Weight);

    public sealed record Odds(double PWin, double Low, double High, List<double> PerCandidate);

    /// <summary>Heat: guns +10 % DPS, prop +15 % speed, repairers +15 %.</summary>
    public static Ship Heated(Ship s) => s with
    {
        Guns = s.Guns.Select(g => g with { Dps = g.Dps * 1.10 }).ToList(),
        Speed = s.Speed * 1.15, Reps = s.Reps * 1.15, FlatDps = s.FlatDps * 1.10
    };

    /// <summary>Their skills below all V: damage and repairs scale fully, tank and speed by half.</summary>
    public static Ship Skilled(Ship s, double m) => m >= 1 ? s : s with
    {
        Guns = s.Guns.Select(g => g with { Dps = g.Dps * m }).ToList(), DroneDps = s.DroneDps * m, FlatDps = s.FlatDps * m,
        Reps = s.Reps * m, Ehp = s.Ehp * (1 + m) / 2, Speed = s.Speed * (1 + m) / 2, SpeedNoProp = s.SpeedNoProp * (1 + m) / 2
    };

    /// <summary>Skill multiplier from character age: under a year 0.85, under three 0.95, else 1.0 (null: unknown).</summary>
    public static double? SkillFromAge(int? ageDays) => ageDays switch { null => null, < 365 => 0.85, < 3 * 365 => 0.95, _ => 1.0 };

    /// <summary>
    /// Win chance by simulation: each draw picks a candidate fit by weight, heat on or off for each
    /// side, their skill multiplier (from age, else 0.85/0.95/1.0), who controls range (speed), and a
    /// hit-quality jitter per side (normal, 12 %). A draw is won when you kill them first; neither
    /// dying counts half. Low and high are the 10th and 90th percentiles of the win chance across
    /// fit and heat scenarios. Seeded, so the same inputs give the same answer.
    /// </summary>
    public static Odds Simulate(IReadOnlyList<Prior> priors, double? theirSkill, int draws = 4000, int seed = 31)
    {
        if (priors.Count == 0) return new Odds(0.5, 0.5, 0.5, []);
        var rng = new Random(seed);
        var total = priors.Sum(p => Math.Max(p.Weight, 1e-6));
        var cells = new Dictionary<(int, bool, bool), (double Wins, int N)>();
        double wins = 0;
        for (var i = 0; i < draws; i++)
        {
            var pick = rng.NextDouble() * total;
            var c = 0;
            while (c < priors.Count - 1 && (pick -= Math.Max(priors[c].Weight, 1e-6)) > 0) c++;
            bool heatMe = rng.NextDouble() < 0.5, heatThem = rng.NextDouble() < 0.5;
            var skill = theirSkill ?? rng.Next(3) switch { 0 => 0.85, 1 => 0.95, _ => 1.0 };
            var me = heatMe ? Heated(priors[c].Me) : priors[c].Me;
            var them = Skilled(heatThem ? Heated(priors[c].Them) : priors[c].Them, skill);
            var range = rng.NextDouble() < RangeControl(me, them) ? PreferredRange(me, them) : PreferredRange(them, me);
            var (mine, theirs) = Applied(me, them, range);
            mine *= Jitter(rng);
            theirs *= Jitter(rng);
            var iKill = DuelService.Ttk(them.Ehp, mine, them.Reps);
            var theyKill = DuelService.Ttk(me.Ehp, theirs, me.Reps);
            var w = double.IsInfinity(iKill) && double.IsInfinity(theyKill) ? 0.5 : iKill < theyKill ? 1 : iKill == theyKill ? 0.5 : 0;
            wins += w;
            var key = (c, heatMe, heatThem);
            var cell = cells.GetValueOrDefault(key);
            cells[key] = (cell.Wins + w, cell.N + 1);
        }
        var perCandidate = Enumerable.Range(0, priors.Count).Select(c =>
        {
            var n = cells.Where(kv => kv.Key.Item1 == c).Sum(kv => kv.Value.N);
            return n == 0 ? 0.5 : cells.Where(kv => kv.Key.Item1 == c).Sum(kv => kv.Value.Wins) / n;
        }).ToList();
        var scenarios = cells.Values.Select(v => (P: v.Wins / v.N, v.N)).OrderBy(v => v.P).ToList();
        return new Odds(wins / draws, Percentile(scenarios, 0.1), Percentile(scenarios, 0.9), perCandidate);
    }

    private static double Jitter(Random rng)
    {
        // Box-Muller
        var n = Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
        return Math.Clamp(1 + 0.12 * n, 0.6, 1.4);
    }

    private static double Percentile(List<(double P, int N)> sorted, double q)
    {
        var total = sorted.Sum(s => s.N);
        var at = q * total;
        foreach (var s in sorted)
            if ((at -= s.N) <= 0) return s.P;
        return sorted[^1].P;
    }

    /// <summary>"you win" above 0.65, "you lose" below 0.35, else "coin flip".</summary>
    public static string VerdictOf(double pWin) => pWin > 0.65 ? "you win" : pWin < 0.35 ? "you lose" : "coin flip";

    // ---- range report ----

    /// <summary>The range the fight likely happens at and what each side lands there.</summary>
    public sealed record RangePlan(bool YouControl, double RangeKm, double YouApplyPct, double TheyApplyPct,
        double YourBestKm, double TheirBestKm, double YourDpsApplied, double TheirDpsApplied, List<string> Notes);

    public static RangePlan PlanRange(Ship me, Ship them)
    {
        var mineBest = PreferredRange(me, them);
        var theirBest = PreferredRange(them, me);
        var youControl = RangeControl(me, them) >= 0.5;
        var range = youControl ? mineBest : theirBest;
        var (mine, theirs) = Applied(me, them, range);
        double Pct(double applied, Ship s) => s.PaperDps <= 0 ? 0 : Math.Round(100 * applied / s.PaperDps);
        var notes = new List<string>();
        // At the other side's preferred range: can this side still land anything?
        var (mineAtTheirs, _) = Applied(me, them, theirBest);
        var (_, theirsAtMine) = Applied(me, them, mineBest);
        if (me.PaperDps > 0 && mineAtTheirs < 0.25 * me.PaperDps)
            notes.Add($"you cannot apply damage at their range ({theirBest / 1000:0.#} km: {Pct(mineAtTheirs, me):0}% lands)");
        if (them.PaperDps > 0 && theirsAtMine < 0.25 * them.PaperDps)
            notes.Add($"they cannot apply damage at your range ({mineBest / 1000:0.#} km: {Pct(theirsAtMine, them):0}% lands)");
        notes.Add(youControl ? $"you are faster: you pick the range ({range / 1000:0.#} km)" : $"they are faster: they pick the range ({range / 1000:0.#} km)");
        return new RangePlan(youControl, range / 1000, Pct(mine, me), Pct(theirs, them), mineBest / 1000, theirBest / 1000, mine, theirs, notes);
    }

    // ---- bait ----

    public sealed record Bait(int? MedianGang, int KillsSampled, int OthersInFight, int CorpMatesInLocal, double Penalty, bool Likely, string? Why);

    /// <summary>
    /// Their corp's usual gang (median attackers on its recent kills), other players already shooting
    /// you, and their corp or alliance mates in Local, as a multiplier on the win chance.
    /// </summary>
    public static Bait JudgeBait(IReadOnlyList<int> gangSizes, int othersInFight, int corpMatesInLocal)
    {
        int? median = gangSizes.Count == 0 ? null : gangSizes.Order().ElementAt(gangSizes.Count / 2);
        var penalty = 1.0;
        var why = new List<string>();
        if (median >= 5) { penalty *= 0.6; why.Add($"their corp usually kills in gangs of {median}"); }
        else if (median >= 3) { penalty *= 0.8; why.Add($"their corp usually kills in gangs of {median}"); }
        if (othersInFight >= 1) { penalty *= 0.7; why.Add($"{othersInFight} more player{(othersInFight == 1 ? "" : "s")} already on you"); }
        if (corpMatesInLocal >= 2) { penalty *= 0.7; why.Add($"{corpMatesInLocal} corp mates in Local"); }
        else if (corpMatesInLocal == 1) { penalty *= 0.85; why.Add("a corp mate in Local"); }
        penalty = Math.Max(penalty, 0.3);
        return new Bait(median, gangSizes.Count, othersInFight, corpMatesInLocal, Math.Round(penalty, 2), penalty <= 0.75,
            why.Count == 0 ? null : string.Join(", ", why));
    }

    // ---- what they shot you with ----

    /// <summary>
    /// What the fight showed of their guns: the weapon named in the combat log and the biggest single
    /// hit you took (after your resists). Re-weights the candidate fits.
    /// </summary>
    public sealed record Observed(string? Weapon, double? TopHit);

    /// <summary>
    /// How well a candidate fit explains what you saw: a fit carrying the named weapon ×3, one
    /// without it ×0.3; a top hit bigger than the fit can deal (its biggest weapon volley through
    /// your resists, ×3 for a turret's wrecking shot) ×0.2.
    /// </summary>
    public static double Likelihood(FitReport theirs, string eft, double myResistFactor, Observed? seen)
    {
        if (seen is null) return 1;
        var l = 1.0;
        if (!string.IsNullOrWhiteSpace(seen.Weapon))
            l *= eft.Contains(seen.Weapon.Trim(), StringComparison.OrdinalIgnoreCase) ? 3 : 0.3;
        if (seen.TopHit is > 0 and var hit)
        {
            var max = theirs.Damage.Weapons.Select(w => w.Volley * myResistFactor * (w.Application?.Missile == true ? 1 : 3)).DefaultIfEmpty(0).Max();
            if (max > 0 && hit > 1.15 * max) l *= 0.2;
        }
        return l;
    }

    /// <summary>Prior weight of a candidate: their own losses count double, older ones fade (half after 90 days).</summary>
    public static double PriorWeight(bool ownLoss, DateTime when, DateTime now)
        => (ownLoss ? 2 : 1) * Math.Pow(0.5, Math.Max(0, (now - when).TotalDays) / 90);
}
