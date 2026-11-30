using System.Numerics;

namespace EveBoardComputer.Services.Abyss;

internal static class AbyssMovement
{
    internal const double ModeCooldown = 10;
    internal const double GateActivationRange = 2500;

    internal static Vector2 Direction(Vector2 offset) => offset.LengthSquared() > 1 ? Vector2.Normalize(offset) : Vector2.Zero;
    internal static Vector2 Tangent(Vector2 radial) => new(-radial.Y, radial.X);

    internal static Vector2 Pilot(Vector2 offset, double speed, double desired, bool leaving, bool evade)
    {
        var heading = Direction(offset);
        if (leaving) return heading * (float)speed;
        var radial = (float)Math.Clamp((offset.Length() - desired) / Math.Max(2000, desired * .24), -1, 1);
        if (evade && radial > 0) radial *= .82f;
        return (heading * radial + Tangent(heading) * ((evade ? .92f : .35f) * MathF.Sqrt(1 - radial * radial))) * (float)speed;
    }

    internal static Vector2 Npc(Vector2 offset, AbyssNpc npc, int direction)
    {
        var heading = Direction(offset);
        var orbit = Math.Max(500, npc.Orbit);
        var distance = offset.Length();
        if (distance > orbit * 1.12) return heading * (float)Math.Max(npc.Chase, npc.Cruise);
        var correction = (float)Math.Clamp((distance - orbit) / Math.Max(500, orbit * .25), -1, 1);
        return (heading * correction + Tangent(heading) * (direction * (1 - Math.Abs(correction)))) * (float)npc.Cruise;
    }

    internal static double Angular(Vector2 offset, Vector2 relativeVelocity) =>
        Math.Abs(offset.X * relativeVelocity.Y - offset.Y * relativeVelocity.X) / Math.Max(250_000, offset.LengthSquared());

    // Disperse the initial group and stagger its response. The roster alone provides no room timing.
    internal static Vector2 Spawn(double entry, int index, bool adverse) =>
        new((float)(entry + (index % 4) * (adverse ? 550 : 1100)), (index % 2 == 0 ? 1 : -1) * (index / 2) * 650);

    internal static double AggroDelay(int index, bool adverse) => Math.Min(12, index * (adverse ? .25 : .9));
}
