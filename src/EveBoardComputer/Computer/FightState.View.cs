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
        DateTime At, bool Active, DateTime? Started, Verdict Verdict, ShipProfile? Ship,
        double IncomingDps, double OutgoingDps, HpEstimate Hp, double? TimeToHull, double ExitSeconds,
        IReadOnlyList<Attacker> Attackers, IReadOnlyList<Tackle> Tackles, string? Target, string? MissionTitle)
    {
        /// <summary>A layer's middle estimate as a share of its maximum (null without a ship profile).</summary>
        public static double? Part(double value, double? max) => max is > 0 ? Math.Clamp(value / max.Value, 0, 1) : null;

        internal IReadOnlyList<EnemyCounter.EnemyCount>? EnemyCounts { get; init; }
        internal RangeInverter.RangeEstimate? Range { get; init; }
        internal HitMix? Shots { get; init; }
        internal CapEstimate? Capacitor { get; init; }
        internal double NeutralizedGj { get; init; }
        internal string? NpcDamage { get; init; }
    }

    /// <summary>Everything a reader needs, at <paramref name="now"/>, in one consistent copy.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public View Read(DateTime now, bool review = false)
        => new(now, Active(now), Started, Current, Ship, IncomingDps(now), OutgoingDps(now), Estimate(now), TimeToHull(now),
            ExitSeconds, Attackers(now), TacklesOn(now), CurrentTarget, MissionTitle)
        {
            EnemyCounts = review ? EnemyCounts(now) : null,
            Range = review ? RangeEstimate(now) : null,
            Shots = review ? ShotMix() : null,
            Capacitor = review ? Cap(now) : null,
            NeutralizedGj = review ? _capEvents.Where(e => e.At <= now).Sum(e => Math.Max(0, -e.Transfer)) : 0,
            NpcDamage = review ? FightCoach.IncomingFaction(_attackers.Values, Recording.Site?.Sde) : null
        };
}
