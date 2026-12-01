using EveBoardComputer.Dogma;

namespace EveBoardComputer.Services;

/// <summary>Models applied damage by range and compares sampled fits with combat-log evidence.</summary>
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
        => TurretDamageForChance(TurretHitChance(w, rangeM, angular, targetSig));

    internal static double TurretHitChance(WeaponApplication w, double rangeM, double angular, double targetSig)
    {
        var track = w.Tracking > 0 && targetSig > 0 ? angular * (w.OptimalSigRadiusM > 0 ? w.OptimalSigRadiusM : 40_000) / (w.Tracking * targetSig) : 0;
        var fall = w.FalloffM > 0 ? Math.Max(0, rangeM - w.OptimalM) / w.FalloffM : rangeM > w.OptimalM ? 99 : 0;
        return Math.Pow(0.5, track * track + fall * fall);
    }

    internal static double TurretDamageForChance(double cth)
    {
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

    /// <summary>Their skills below all V: damage and repairs scale fully, tank and speed by half.</summary>
    public static Ship Skilled(Ship s, double m) => m >= 1 ? s : s with
    {
        Guns = s.Guns.Select(g => g with { Dps = g.Dps * m }).ToList(), DroneDps = s.DroneDps * m, FlatDps = s.FlatDps * m,
        Reps = s.Reps * m, Ehp = s.Ehp * (1 + m) / 2, Speed = s.Speed * (1 + m) / 2, SpeedNoProp = s.SpeedNoProp * (1 + m) / 2
    };

    /// <summary>Skill multiplier from character age: under a year 0.85, under three 0.95, else 1.0 (null: unknown).</summary>
    public static double? SkillFromAge(int? ageDays) => ageDays switch { null => null, < 365 => 0.85, < 3 * 365 => 0.95, _ => 1.0 };

    // ---- range report ----

    /// <summary>Damage application at both sides’ modeled preferred ranges.</summary>
    public sealed record RangePlan(bool YouControl, double RangeKm, double YouApplyPct, double TheyApplyPct,
        double YourBestKm, double TheirBestKm, double YourDpsApplied, double TheirDpsApplied,
        double YourDpsAtYourBest, double TheirDpsAtYourBest, double YourDpsAtTheirBest, double TheirDpsAtTheirBest);

    public static RangePlan PlanRange(Ship me, Ship them)
    {
        var mineBest = PreferredRange(me, them);
        var theirBest = PreferredRange(them, me);
        var youControl = me.Speed >= them.Speed;
        var range = youControl ? mineBest : theirBest;
        var (mine, theirs) = Applied(me, them, range);
        double Pct(double applied, Ship s) => s.PaperDps <= 0 ? 0 : Math.Round(100 * applied / s.PaperDps);
        var (mineAtMine, theirsAtMine) = Applied(me, them, mineBest);
        var (mineAtTheirs, theirsAtTheirs) = Applied(me, them, theirBest);
        return new RangePlan(youControl, range / 1000, Pct(mine, me), Pct(theirs, them),
            mineBest / 1000, theirBest / 1000, mine, theirs, mineAtMine, theirsAtMine, mineAtTheirs, theirsAtTheirs);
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
