namespace EveBoardComputer.Dogma;

internal readonly record struct WeaponSpool(double PerCycle, double Maximum)
{
    // Zero previous cycles is the first volley. A target change starts a new spool.
    public double Multiplier(int previousCycles) => 1 + Math.Min(Math.Max(0, Maximum),
        Math.Max(0, PerCycle) * Math.Max(0, previousCycles));

    public static WeaponSpool Read(Func<int, double> attr) => new(attr(2733), attr(2734));
}
