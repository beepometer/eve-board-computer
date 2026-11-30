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
    /// <param name="EnemyCounts">How many NPCs each name is, from the fire cadence (see <see cref="EnemyCounter"/>).</param>
    /// <param name="Range">Where your target likely sits, from your hit words through the turret formula.</param>
    /// <param name="Crystal">The crystal worth switching to, if any.</param>
    /// <param name="ShieldGoneAt">When the incoming hits showed the shield gone (the HP estimate was re-anchored then).</param>
    public sealed record View(
        DateTime At, bool Active, DateTime? Started, Verdict Verdict, string? Why, ShipProfile? Ship,
        double IncomingDps, double OutgoingDps, HpEstimate Hp, double? TimeToHull, double ExitSeconds,
        IReadOnlyList<Attacker> Attackers, IReadOnlyList<Tackle> Tackles, string? Target, string? MissionTitle, string Spoken,
        IReadOnlyList<EnemyCounter.EnemyCount>? EnemyCounts = null, RangeInverter.RangeEstimate? Range = null,
        CrystalAdvisor.Advice? Crystal = null, DateTime? ShieldGoneAt = null)
    {
        /// <summary>A layer's middle estimate as a share of its maximum (null without a ship profile).</summary>
        public static double? Part(double value, double? max) => max is > 0 ? Math.Clamp(value / max.Value, 0, 1) : null;

        /// <summary>"~3 Corpii Herald" when the count is confident, else the name (players: the name).</summary>
        public string Label(Attacker a) => !a.Player && EnemyCounts?.FirstOrDefault(c => c.Name == a.Name) is { } c ? c.Label : a.Name;

        /// <summary>How many are on you, each name counted as its confident count (one when unsure).</summary>
        public int OnYou => Attackers.Sum(a => !a.Player && EnemyCounts?.FirstOrDefault(c => c.Name == a.Name) is { Confident: true } c ? c.Count : 1);
    }

    /// <summary>Everything a reader needs, at <paramref name="now"/>, in one consistent copy.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)] // the same lock as Feed, Tick and the board computer's lock (this)
    public View Read(DateTime now)
        => new(now, Active(now), Started, Current, LastWhy, Ship, IncomingDps(now), OutgoingDps(now), Estimate(now), TimeToHull(now),
            ExitSeconds, Attackers(now), TacklesOn(now), CurrentTarget, MissionTitle, Spoken(now),
            EnemyCounts(now), RangeEstimate(now), CrystalChoice(now), ShieldGoneAt);

    internal sealed record PlayerPressure(string Kind, string Attacker, string? Hull, int? HullSeconds, bool Webbed, bool Neuted);

    [MethodImpl(MethodImplOptions.Synchronized)]
    internal PlayerPressure? ReadPlayerPressure(PilotFix fix, DateTime now)
    {
        if (fix.Who is null || !Active(now) || Recording.Site is not { } site
            || fix.Who.CharacterId != site.Who?.CharacterId || fix.SystemId != site.SystemId)
            return null;

        var effects = TacklesOn(now).Where(effect => effect.LastSeen <= now
            && _attackers.GetValueOrDefault(effect.Source)?.Player == true).ToLookup(effect => effect.Kind);
        var tackle = effects["scram"].MaxBy(effect => effect.LastSeen) ?? effects["point"].MaxBy(effect => effect.LastSeen);
        var from = now.AddSeconds(-DamageWindowSeconds);
        var attacker = tackle is not null ? _attackers[tackle.Source]
            : _in.Where(hit => hit.Amount > 0 && hit.Time > from && hit.Time <= now)
                .OrderByDescending(hit => hit.Time).Select(hit => _attackers[hit.Who]).FirstOrDefault(a => a.Player);
        if (attacker is null) return null;

        var ttl = TimeToHull(now);
        var fading = tackle is not null ? TankFading(ttl) : Current == Verdict.Leave && NeedsImmediateExit(ttl);
        var seconds = fading && ttl is >= 0 and <= int.MaxValue ? (int?)Math.Ceiling(ttl.Value) : null;
        return new(tackle?.Kind ?? "fire", attacker.Name, attacker.Ship, seconds, effects["web"].Any(), effects["neut"].Any());
    }
}
