using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

internal sealed record RouteCamp(ThreatField.Camp Evidence, int Rank, DateTime Until)
{
    internal bool IsCamp => Rank >= 2;
    internal bool Actionable => Rank == 3;
    internal string Kind => Rank switch { 3 => "likely_camp", 2 => "possible_camp", _ => "gate_kill" };

    internal static readonly TimeSpan CynoLifetime = TimeSpan.FromMinutes(20);

    internal static RouteCamp Assess(ThreatField.Camp camp, DateTime now)
    {
        // The scorer can demote earlier as kills age out or hunters move. This is the outer limit.
        var until = camp.LastKill + (camp.CynoOnly ? CynoLifetime : ThreatField.RouteCampLifetime);
        var rank = camp.LastKill <= now && now < until ? ConfidenceRank(camp) : 1;
        if (camp.Elsewhere is not null) rank = Math.Min(rank, 2);
        return new(camp, rank, until);
    }

    internal static int ConfidenceRank(ThreatField.Camp camp) => camp.Probability >= 0.7 ? 3 : camp.Probability >= 0.5 ? 2 : 1;
}

internal sealed record GateReport(string System, string Gate, int Jumps, string Side, string Kind,
    DateTime? At, DateTime? Observed, string Source, string Evidence,
    string? Elsewhere = null, DateTime? ElsewhereAt = null)
{
    internal const int KillWindowMinutes = 60;
    internal int Crossing => Jumps + (Side == "departure" ? 1 : 0);
    internal bool ActionableCamp => IsActionable(Kind);
    internal bool IndicatesCamp => ActionableCamp || Kind is "possible_camp" or "intel_report";
    internal int? Kills { get; init; }
    internal int? SpanMinutes { get; init; }
    internal string? KillDetail { get; init; }
    public Services.CynoAttribution? Attribution { get; init; }

    internal static GateReport FromCamp(RouteCamp verdict, RouteWatch.Leg leg, SdeLite sde)
    {
        var camp = verdict.Evidence;
        return new(sde.Systems[leg.System].Name, sde.GateName(camp.GateId)!, leg.Jumps,
            leg.Side(sde, camp.GateId)!, verdict.Kind,
            camp.LastKill, camp.Received, CampSource(camp), camp.Reasons,
            camp.Elsewhere is { } id ? sde.Systems.GetValueOrDefault(id)?.Name : null, camp.ElsewhereAt)
        {
            Kills = camp.ObservedKills,
            SpanMinutes = !camp.CynoOnly && camp.ObservedKills > 1 ? camp.SpanMinutes : null,
            KillDetail = verdict.IsCamp && camp.ObservedKills == 1 && camp.Smartbombs
                ? (camp.Pods == 1 ? "Smartbombed pod" : "Smartbomb kill") : null,
            Attribution = camp.Cyno
        };
    }

    internal static string CampSource(ThreatField.Camp camp) => camp.CynoOnly ? "EVE-CYNO"
        : camp.Cyno is not null ? "Killmails + EVE-CYNO" : "Killmails";

    internal static bool IsActionable(string? kind) => kind == "likely_camp";

    internal static long? GateId(SdeLite sde, LiveKill kill)
    {
        if (kill.Zkb?.LocationId is > 0 and var id)
            return sde.GateDestinations.ContainsKey(id) ? id : null;
        if (kill.Esi is not { Victim.Position: { } position } esi
            || !sde.GatePositions.TryGetValue(esi.SolarSystemId, out var gates)) return null;

        // Attribute position-only mail when the victim was within 100 km of a stargate.
        const double gateRange = 100_000;
        long? closest = null;
        var nearest = gateRange * gateRange;
        foreach (var gate in gates)
        {
            var dx = gate.X - position.X;
            var dy = gate.Y - position.Y;
            var dz = gate.Z - position.Z;
            var squared = dx * dx + dy * dy + dz * dz;
            if (squared >= nearest || !double.IsFinite(squared)) continue;
            nearest = squared;
            closest = gate.Id;
        }
        return closest;
    }

    internal static ThreatField.Kill Sighting(SdeLite sde, long id, DateTime time, long system, long? gate,
        LiveVictim? victim, List<ThreatField.Attacker> attackers, ZkillMeta? meta, DateTime? received)
    {
        var hull = Type(sde, victim?.ShipTypeId);
        return new(time, system, gate, hull?.GroupId ?? 0, hull?.Name ?? "ship",
            hull?.GroupId == ThreatField.CapsuleGroup, attackers, received)
        {
            KillmailId = id, VictimId = victim?.CharacterId, VictimType = victim?.ShipTypeId,
            VictimCorp = victim?.CorporationId, VictimAlliance = victim?.AllianceId,
            HighSec = sde.Systems.ContainsKey(system) ? Galaxy.IsHighSec(sde, system) : null,
            Ganked = meta?.Ganked == true
        };
    }

    internal static List<ThreatField.Attacker> Attackers(SdeLite sde, List<ZkillAttacker> attackers)
        => attackers.Where(a => a.Player).Select(a => Attacker(sde, a.CharacterId, a.CorporationId,
            a.AllianceId, a.ShipTypeId, a.WeaponTypeId)).ToList();

    internal static ThreatField.Attacker Attacker(SdeLite sde, long? id, long? corp, long? alliance, long? ship, long? weapon)
        => new(id, corp, alliance, Type(sde, ship)?.GroupId, Type(sde, ship)?.Name, Type(sde, weapon)?.GroupId == 72);

    internal static SdeType? Type(SdeLite sde, long? id) => id is { } type ? sde.Types.GetValueOrDefault(type) : null;
}
