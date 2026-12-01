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
        return (heading * radial + Tangent(heading) * ((evade ? .98f : .72f) * MathF.Sqrt(1 - radial * radial))) * (float)speed;
    }

    internal static Vector2 HoldSeparation(Vector2 offset, Vector2 contactVelocity, Vector2 currentVelocity, double speed, double range, double seconds)
    {
        var heading = Direction(offset);
        var radial = (float)Math.Clamp(Vector2.Dot(contactVelocity, heading) + (offset.Length() - range) / seconds, -speed, speed);
        var tangent = Tangent(heading);
        var tangential = (float)Math.Sqrt(Math.Max(0, speed * speed - radial * radial));
        return heading * radial + tangent * MathF.CopySign(tangential, Vector2.Dot(currentVelocity, tangent));
    }

    internal static Vector2 KeepInReach(Vector2 velocity, Vector2 offset, Vector2 contactVelocity, double speed, double reach, double seconds)
    {
        if (reach <= 0) return velocity;
        var heading = Direction(offset);
        var radial = (float)Math.Clamp(Vector2.Dot(contactVelocity, heading) + (offset.Length() - reach) / seconds, -speed, speed);
        if (Vector2.Dot(velocity, heading) >= radial) return velocity;
        var tangential = (float)Math.Sqrt(Math.Max(0, speed * speed - radial * radial));
        var tangent = Tangent(heading);
        return heading * radial + tangent * MathF.CopySign(tangential, Vector2.Dot(velocity, tangent));
    }

    internal static Vector2 Npc(Vector2 offset, AbyssNpc npc, int direction)
    {
        var heading = Direction(offset);
        var orbit = Math.Max(500, npc.Orbit);
        var distance = offset.Length();
        var width = Math.Max(500, orbit * .25);
        var correction = (float)Math.Clamp((distance - orbit) / width, -1, 1);
        var chase = Math.Max(npc.Chase, npc.Cruise);
        var speed = npc.Cruise + Math.Max(0, correction) * (chase - npc.Cruise);
        return heading * (correction * (float)speed) +
            Tangent(heading) * (direction * MathF.Sqrt(1 - correction * correction) * (float)npc.Cruise);
    }

    internal static Vector2 Accelerate(Vector2 velocity, Vector2 desired, double seconds, double timeConstant) =>
        Vector2.Lerp(velocity, desired, (float)(1 - Math.Exp(-seconds / Math.Max(.25, timeConstant))));

    internal static Vector2 DroneOrbit(Vector2 offset, Vector2 targetVelocity, double speed, double radius, double seconds)
    {
        var radial = Direction(offset);
        var tangent = Tangent(radial);
        // Match radial motion first to hold the orbit. Tangential motion uses the remaining speed budget.
        var along = Math.Clamp(Vector2.Dot(targetVelocity, radial) + (offset.Length() - radius) / seconds, -speed, speed);
        var limit = Math.Sqrt(Math.Max(0, speed * speed - along * along));
        var across = Math.Clamp(Vector2.Dot(targetVelocity, tangent) + speed, -limit, limit);
        return radial * (float)along + tangent * (float)across;
    }

    internal static double Angular(Vector2 offset, Vector2 relativeVelocity) =>
        Math.Abs(offset.X * relativeVelocity.Y - offset.Y * relativeVelocity.X) / Math.Max(250_000, offset.LengthSquared());

    // Disperse the initial group and stagger its response. The roster alone provides no room timing.
    internal static Vector2 Spawn(double entry, int index, bool adverse) =>
        new((float)(entry + (index % 4) * (adverse ? 550 : 1100)), (index % 2 == 0 ? 1 : -1) * (index / 2) * 650);

    internal static double AggroDelay(int index, bool adverse) => Math.Min(12, index * (adverse ? .25 : .9));
}
