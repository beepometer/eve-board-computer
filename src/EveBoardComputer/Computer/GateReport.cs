using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

internal sealed record GateReport(string System, string Gate, int Jumps, string Side, string Kind,
    DateTime? At, DateTime? Observed, string Source, string Evidence,
    string? Elsewhere = null, DateTime? ElsewhereAt = null)
{
    internal const int KillWindowMinutes = 60;
    internal int Crossing => Jumps + (Side == "departure" ? 1 : 0);
    internal bool IndicatesCamp => Kind is "likely_camp" or "possible_camp" or "intel_report";
    internal int? Kills { get; init; }
    internal int? SpanMinutes { get; init; }
    public Services.CynoAttribution? Attribution { get; init; }

    internal static GateReport FromCamp(ThreatField.Camp camp, RouteWatch.Leg leg, SdeLite sde)
        => new(sde.Systems[leg.System].Name, sde.GateName(camp.GateId)!, leg.Jumps,
            leg.Side(sde, camp.GateId)!, CampKind(camp),
            camp.LastKill, camp.Received, CampSource(camp), camp.Reasons,
            camp.Elsewhere is { } id ? sde.Systems.GetValueOrDefault(id)?.Name : null, camp.ElsewhereAt)
            { Kills = camp.ObservedKills, SpanMinutes = !camp.CynoOnly && camp.ObservedKills > 1 ? camp.SpanMinutes : null,
                Attribution = camp.Cyno };

    internal static string CampSource(ThreatField.Camp camp) => camp.CynoOnly ? "EVE-CYNO"
        : camp.Cyno is not null ? "Killmails + EVE-CYNO" : "Killmails";

    internal static string CampKind(ThreatField.Camp camp) => camp.Probability >= 0.7 ? "likely_camp" :
        camp.Probability >= 0.5 ? "possible_camp" : "gate_kill";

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
