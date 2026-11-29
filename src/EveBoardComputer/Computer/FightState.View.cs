using System.Runtime.CompilerServices;

namespace EveBoardComputer.Computer;

/// <summary>
/// The fight for readers on other threads (voice commands, the web page, modules): one immutable
/// <see cref="View"/> taken under the fight's lock, so every number in it belongs to the same moment.
/// The log loop is the only writer; readers never touch the live lists.
/// </summary>
public sealed partial class FightState
{
    /// <summary>The fight at one moment, copied out (lists included).</summary>
    public sealed record View(
        DateTime At, bool Active, DateTime? Started, Verdict Verdict, string? Why, ShipProfile? Ship,
        double IncomingDps, double OutgoingDps, HpEstimate Hp, double? TimeToHull, double ExitSeconds,
        IReadOnlyList<Attacker> Attackers, IReadOnlyList<Tackle> Tackles, string? Target, string? MissionTitle, string Spoken)
    {
        /// <summary>A layer's middle estimate as a share of its maximum (null without a ship profile).</summary>
        public static double? Part(double value, double? max) => max is > 0 ? Math.Clamp(value / max.Value, 0, 1) : null;
    }

    /// <summary>Everything a reader needs, at <paramref name="now"/>, in one consistent copy.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // the same lock as Feed, Tick and the board computer's lock (this)
    public View Read(DateTime now)
        => new(now, Active(now), Started, Current, LastWhy, Ship, IncomingDps(now), OutgoingDps(now), Estimate(now), TimeToHull(now),
            ExitSeconds, Attackers(now), TacklesOn(now), CurrentTarget, MissionTitle, Spoken(now));
}
