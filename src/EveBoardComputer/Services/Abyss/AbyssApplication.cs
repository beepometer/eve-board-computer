using System.Numerics;

namespace EveBoardComputer.Services.Abyss;

internal static class AbyssApplication
{
    internal static double Stacked(IEnumerable<double> effects) =>
        effects.OrderByDescending(Math.Abs).Select((amount, i) =>
            Math.Max(.01, 1 + amount * Math.Exp(-Math.Pow(i / 2.67, 2)))).Aggregate(1.0, (a, b) => a * b);

    internal static double Falloff(double distance, double optimal, double falloff)
    {
        if (distance <= optimal) return 1;
        if (falloff <= 0 || distance >= optimal + 3 * falloff) return 0;
        return Math.Pow(.5, Math.Pow((distance - optimal) / falloff, 2));
    }

    // Solve the constant-velocity interception. The snapshot does not predict later turns.
    internal static double? Intercept(Vector2 displacement, Vector2 targetVelocity, double speed, double range)
    {
        if (speed <= 0 || range <= 0) return null;
        var distance = displacement.Length();
        if (distance < 1) return 0;
        var a = (double)targetVelocity.LengthSquared() - speed * speed;
        var b = 2.0 * Vector2.Dot(displacement, targetVelocity);
        var c = (double)displacement.LengthSquared();
        var discriminant = b * b - 4 * a * c;
        if (discriminant < 0) return null;
        // This form avoids cancellation for the earliest positive root.
        var denominator = Math.Sqrt(discriminant) - b;
        return denominator > 0 && 2 * c / denominator is var seconds && seconds <= range / speed ? seconds : null;
    }
}
